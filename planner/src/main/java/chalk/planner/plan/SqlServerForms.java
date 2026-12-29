package chalk.planner.plan;

import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.function.Predicate;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.sql.SqlBasicCall;
import org.apache.calcite.sql.SqlBasicTypeNameSpec;
import org.apache.calcite.sql.SqlBinaryOperator;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlCharStringLiteral;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlJdbcDataTypeName;
import org.apache.calcite.sql.SqlJdbcFunctionCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlNumericLiteral;
import org.apache.calcite.sql.SqlOrderBy;
import org.apache.calcite.sql.SqlPivot;
import org.apache.calcite.sql.SqlUnpivot;
import org.apache.calcite.sql.SqlUnresolvedFunction;
import org.apache.calcite.sql.SqlUtil;
import org.apache.calcite.sql.SqlWindow;
import org.apache.calcite.sql.fun.SqlCase;
import org.apache.calcite.sql.fun.SqlCastFunction;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlMonotonicBinaryOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.parser.impl.Token;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.SqlValidatorScope;
import org.apache.calcite.util.Litmus;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * SQL Server's own functions, each written as the expression of ChalkQL's that it stands for, on the
 * parse tree and before anything else reads it. So a policy, the redactor and the pushdown rules meet
 * nothing they have not met before. The executors need one thing of their own: a pattern that a parameter
 * brings is not known here, so they refuse one with a set in it ({@link SqlServerPatterns}).
 *
 * <p>What ChalkQL also has and answers otherwise is given SQL Server's meaning here too: a set in a
 * pattern, a number made whole ({@link SqlServerConversions}), and where NULL goes in an order.
 *
 * <p>The functions here are those Excel was recorded sending ({@code corpus/excel-sqlserver}), with the
 * other names SQL Server gives the same date parts, and those a program written for SQL Server uses most. A function that is not here is refused by name,
 * by the validator or by this class: never read as something near it.
 */
final class SqlServerForms extends SqlShuttle {
  /** SQL Server's names for a part of a date. Those that turn on a session's first day of the week are left out. */
  private static final Map<String, TimeUnit> PARTS =
      Map.ofEntries(
          Map.entry("year", TimeUnit.YEAR),
          Map.entry("yyyy", TimeUnit.YEAR),
          Map.entry("yy", TimeUnit.YEAR),
          Map.entry("quarter", TimeUnit.QUARTER),
          Map.entry("qq", TimeUnit.QUARTER),
          Map.entry("q", TimeUnit.QUARTER),
          Map.entry("month", TimeUnit.MONTH),
          Map.entry("mm", TimeUnit.MONTH),
          Map.entry("m", TimeUnit.MONTH),
          Map.entry("dayofyear", TimeUnit.DOY),
          Map.entry("dy", TimeUnit.DOY),
          Map.entry("y", TimeUnit.DOY),
          Map.entry("day", TimeUnit.DAY),
          Map.entry("dd", TimeUnit.DAY),
          Map.entry("d", TimeUnit.DAY),
          Map.entry("hour", TimeUnit.HOUR),
          Map.entry("hh", TimeUnit.HOUR),
          Map.entry("minute", TimeUnit.MINUTE),
          Map.entry("mi", TimeUnit.MINUTE),
          Map.entry("n", TimeUnit.MINUTE),
          Map.entry("second", TimeUnit.SECOND),
          Map.entry("ss", TimeUnit.SECOND),
          Map.entry("s", TimeUnit.SECOND));

  /**
   * SQL Server's {@code +}, which joins two texts and adds anything else. Which it is depends on types
   * a parser does not have, so the validator settles it: the first time it asks for the call's type,
   * the call becomes {@code ||} or the {@code +} it always was, and no one after it sees this operator.
   * Left as {@code +}, two texts would be read as two numbers.
   */
  private static final SqlBinaryOperator JOINS_OR_ADDS =
      new SqlMonotonicBinaryOperator(
          "+",
          SqlKind.PLUS,
          40,
          true,
          SqlStdOperatorTable.PLUS.getReturnTypeInference(),
          SqlStdOperatorTable.PLUS.getOperandTypeInference(),
          SqlStdOperatorTable.PLUS.getOperandTypeChecker()) {
        @Override
        public RelDataType deriveType(SqlValidator validator, SqlValidatorScope scope, SqlCall call) {
          RelDataType left = validator.deriveType(scope, call.operand(0));
          RelDataType right = validator.deriveType(scope, call.operand(1));
          boolean joins =
              SqlTypeUtil.inCharFamily(left)
                  ? SqlTypeUtil.inCharFamily(right) || untyped(right)
                  : untyped(left) && SqlTypeUtil.inCharFamily(right);
          SqlBinaryOperator settled = joins ? SqlStdOperatorTable.CONCAT : SqlStdOperatorTable.PLUS;
          ((SqlBasicCall) call).setOperator(settled);
          return settled.deriveType(validator, scope, call);
        }
      };

  /** Whether the {@code CONVERT} that begins somewhere was written {@code TRY_CONVERT}. */
  private final Predicate<SqlServerParser.At> tries;

  /** The type written somewhere, where the grammar has none by its name. */
  private final Function<SqlServerParser.At, @Nullable SqlDataTypeSpec> types;

  /** The operator on bits that a {@code +} stands for, by where the value after it begins. */
  private final Function<SqlServerParser.At, @Nullable Token> between;

  /** The {@code ~} that a {@code +} before a value stands for, by where it is. */
  private final Function<SqlServerParser.At, @Nullable Token> before;

  SqlServerForms(
      Predicate<SqlServerParser.At> tries,
      Function<SqlServerParser.At, @Nullable SqlDataTypeSpec> types,
      Function<SqlServerParser.At, @Nullable Token> between,
      Function<SqlServerParser.At, @Nullable Token> before) {
    this.tries = tries;
    this.types = types;
    this.between = between;
    this.before = before;
  }

  @Override
  public SqlNode visit(SqlDataTypeSpec type) {
    SqlDataTypeSpec written = types.apply(SqlServerParser.At.of(type.getParserPosition()));
    return written == null ? type : written;
  }

  private static boolean untyped(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.NULL || type.getSqlTypeName() == SqlTypeName.UNKNOWN;
  }

  @Override
  public @Nullable SqlNode visit(SqlCall call) {
    if (call instanceof SqlPivot || call instanceof SqlUnpivot) {
      return pivoted(call, this);
    }

    if (!(super.visit(call) instanceof SqlCall visited)) {
      return null;
    }

    if (visited.getOperator() == SqlStdOperatorTable.PLUS) {
      Token written = between.apply(SqlServerParser.At.of(call.operand(1).getParserPosition()));
      return (written == null ? JOINS_OR_ADDS : SqlServerBits.of(written.image))
          .createCall(visited.getParserPosition(), visited.getOperandList());
    }

    if (visited.getOperator() == SqlStdOperatorTable.UNARY_PLUS
        && before.apply(SqlServerParser.At.of(call.getParserPosition())) != null) {
      return SqlServerBits.NOT.createCall(visited.getParserPosition(), visited.getOperandList());
    }

    if (AGGREGATED.contains(visited.getKind()) && isInt(visited.operand(0))) {
      // What is made an int is the count over the window, not the count that is told its window.
      List<SqlNode> operands = new ArrayList<>(visited.getOperandList());
      operands.set(0, ((SqlCall) visited.operand(0)).operand(0));
      return SqlServerConversions.asInt(
          nullsLowest(visited.getOperator().createCall(visited.getParserPosition(), operands)));
    }

    if (visited.getOperator() == SqlLibraryOperators.MSSQL_CONVERT) {
      return SqlServerConversions.read(visited, tries.test(SqlServerParser.At.of(call.getParserPosition())));
    }

    if (visited.getOperator() instanceof SqlCastFunction) {
      return SqlServerConversions.read(visited, false);
    }

    if (visited.getOperator() instanceof SqlJdbcFunctionCall
        && visited.getOperator().getName().equalsIgnoreCase("{fn CONVERT}")) {
      return SqlServerConversions.read(escaped(visited), false);
    }

    if (SqlServerPatterns.isLike(visited)) {
      return SqlServerPatterns.read(visited, call.operand(1));
    }

    if (visited.getOperator() == SqlLibraryOperators.STRING_AGG && visited.operandCount() == 2) {
      return SqlStdOperatorTable.LISTAGG.createCall(
          visited.getFunctionQuantifier(), visited.getParserPosition(), visited.getOperandList());
    }

    return visited.getOperator() instanceof SqlUnresolvedFunction ? function(visited) : nullsLowest(visited);
  }

  /** <code>{fn CONVERT(value, SQL_INTEGER)}</code>, as a driver's escapes write it, as the {@code CAST} it is. */
  private static SqlCall escaped(SqlCall convert) {
    SqlJdbcDataTypeName type = ((SqlLiteral) convert.operand(1)).getValueAs(SqlJdbcDataTypeName.class);
    return SqlStdOperatorTable.CAST.createCall(
        convert.getParserPosition(),
        convert.operand(0),
        type.createDataType(convert.operand(1).getParserPosition()));
  }

  /** {@code call} with NULL before every value in each order it writes, where SQL Server has it. */
  private static SqlNode nullsLowest(SqlCall call) {
    if (call instanceof SqlOrderBy ordered) {
      return new SqlOrderBy(
          ordered.getParserPosition(), ordered.query, nullsLowest(ordered.orderList), ordered.offset, ordered.fetch);
    }

    if (call instanceof SqlWindow window) {
      window.setOrderList(nullsLowest(window.getOrderList()));
    }

    if (call.getKind() == SqlKind.WITHIN_GROUP
        && call.operand(0) instanceof SqlCall aggregate
        && aggregate.getOperator() == SqlStdOperatorTable.LISTAGG) {
      return call.getOperator().createCall(call.getParserPosition(), aggregate, nullsLowest((SqlNodeList) call.operand(1)));
    }
    return call;
  }

  /** NULL is the lowest value to SQL Server: first in an ascending order, and last in a descending one. */
  private static SqlNodeList nullsLowest(SqlNodeList order) {
    List<SqlNode> keys = new ArrayList<>();
    for (SqlNode key : order) {
      SqlParserPos at = key.getParserPosition();
      keys.add(
          switch (key.getKind()) {
            case NULLS_FIRST, NULLS_LAST -> key;
            case DESCENDING -> SqlStdOperatorTable.NULLS_LAST.createCall(at, key);
            default -> SqlStdOperatorTable.NULLS_FIRST.createCall(at, key);
          });
    }
    return new SqlNodeList(keys, order.getParserPosition());
  }

  /** {@code node} again in nodes of its own, for an expression that stands in two places. */
  static SqlNode copy(SqlNode node) {
    SqlNode copy =
        node.accept(
            new SqlShuttle() {
              @Override
              public SqlNode visit(SqlIdentifier name) {
                return name.clone(name.getParserPosition());
              }

              @Override
              public SqlNode visit(SqlLiteral literal) {
                return literal.clone(literal.getParserPosition());
              }

              @Override
              public SqlNode visit(SqlDynamicParam parameter) {
                return parameter.clone(parameter.getParserPosition());
              }

              @Override
              public SqlNode visit(SqlDataTypeSpec type) {
                return type.clone(type.getParserPosition());
              }

              @Override
              public @Nullable SqlNode visit(SqlCall call) {
                if (call instanceof SqlPivot || call instanceof SqlUnpivot) {
                  return pivoted(call, this);
                }
                CallCopyingArgHandler copied = new CallCopyingArgHandler(call, true);
                call.getOperator().acceptCall(this, call, false, copied);
                return copied.result();
              }
            });
    return copy == null ? node : copy;
  }

  /** What an aggregate stands in when it is told which rows, or in what order. */
  private static final Set<SqlKind> AGGREGATED = Set.of(SqlKind.OVER, SqlKind.FILTER, SqlKind.WITHIN_GROUP);

  /** Whether {@code node} is a count this class made an int of. One a client makes an int of is not settled yet. */
  private static boolean isInt(SqlNode node) {
    return node instanceof SqlCall cast
        && cast.getOperator() == SqlStdOperatorTable.CAST
        && cast.operand(0) instanceof SqlCall count
        && count.getOperator().getName().equalsIgnoreCase("COUNT");
  }

  private static SqlNode function(SqlCall call) {
    SqlParserPos at = call.getParserPosition();
    List<SqlNode> given = call.getOperandList();
    return switch (call.getOperator().getName().toLowerCase(Locale.ROOT) + "/" + given.size()) {
      case "left/2" -> substring(at, given.get(0), number(1, at), given.get(1));
      case "right/2" -> {
        // The last n characters start n before the end, or at the first when there are not n of them.
        SqlNode before =
            SqlStdOperatorTable.MINUS.createCall(at, length(at, given.get(0)), given.get(1));
        SqlNode start = SqlStdOperatorTable.PLUS.createCall(at, before, number(1, at));
        yield substring(
            at,
            given.get(0),
            ChalkOperatorTable.GREATEST.createCall(at, start, number(1, at)),
            given.get(1));
      }
      // LEN counts no space at the end.
      case "len/1" -> length(at, SqlLibraryOperators.RTRIM.createCall(at, given.get(0)));
      // ChalkQL counts in BIGINT, as COUNT_BIG does. COUNT is an int, and fails where there are more.
      case "count/1" ->
          SqlServerConversions.asInt(SqlStdOperatorTable.COUNT.createCall(call.getFunctionQuantifier(), at, given));
      case "count_big/1" -> SqlStdOperatorTable.COUNT.createCall(call.getFunctionQuantifier(), at, given);
      case "round/3" -> round(call);
      case "datepart/2" -> datePart(call);
      case "dateadd/3" ->
          SqlStdOperatorTable.TIMESTAMP_ADD.createCall(at, step(call, given.get(0)), given.get(1), given.get(2));
      case "datediff/3" -> dateDiff(call);
      case "datefromparts/3" -> dateFromParts(call);
      case "year/1" -> extract(at, TimeUnit.YEAR, given.get(0));
      case "month/1" -> extract(at, TimeUnit.MONTH, given.get(0));
      case "day/1" -> extract(at, TimeUnit.DAY, given.get(0));
      // ChalkQL has no time zone of its own, and its clock is UTC's: a SQL Server set to UTC.
      case "getdate/0", "getutcdate/0" -> SqlStdOperatorTable.LOCALTIMESTAMP.createCall(at, number(3, at));
      case "sysdatetime/0", "sysutcdatetime/0" -> SqlStdOperatorTable.LOCALTIMESTAMP.createCall(at, number(7, at));
      case "isnull/2" -> isNull(call);
      case "iif/3" ->
          new SqlCase(at, null, SqlNodeList.of(given.get(0)), SqlNodeList.of(given.get(1)), given.get(2));
      case "charindex/2" -> charIndex(at, given.get(0), given.get(1));
      case "charindex/3" -> charIndex(at, given.get(0), given.get(1), given.get(2));
      default -> isConcat(call) ? joined(call) : call;
    };
  }

  /**
   * {@code ISNULL}, whose answer has the type of its first argument, where {@code COALESCE}'s has one that
   * holds both: {@code ISNULL(Lots, 2.5)} is 2.
   */
  private static SqlNode isNull(SqlCall call) {
    SqlParserPos at = call.getParserPosition();
    SqlNode value = call.operand(0);
    SqlNode otherwise = call.operand(1);
    return SqlStdOperatorTable.COALESCE.createCall(
        at,
        value,
        value instanceof SqlDynamicParam || SqlUtil.isNullLiteral(value, false)
            ? otherwise
            : SqlServerConversions.likewise(otherwise, copy(value)));
  }

  /** Where {@code find} begins in {@code text}, counted from 1, or 0; and SQL Server finds no empty text. */
  private static SqlNode charIndex(SqlParserPos at, SqlNode find, SqlNode text) {
    SqlNode place = SqlStdOperatorTable.POSITION.createCall(at, find, text);
    if (find instanceof SqlCharStringLiteral written && !written.getValueAs(String.class).isEmpty()) {
      return place;
    }

    SqlNode nothing =
        SqlStdOperatorTable.AND.createCall(
            at,
            SqlStdOperatorTable.EQUALS.createCall(at, length(at, copy(find)), number(0, at)),
            SqlStdOperatorTable.IS_NOT_NULL.createCall(at, copy(text)));
    return new SqlCase(at, null, SqlNodeList.of(nothing), SqlNodeList.of(number(0, at)), place);
  }

  /** The same from the character at {@code start} on, where one before the first is the first. */
  private static SqlNode charIndex(SqlParserPos at, SqlNode find, SqlNode text, SqlNode start) {
    SqlNode from = ChalkOperatorTable.GREATEST.createCall(at, start, number(1, at));
    SqlNode place = charIndex(at, find, SqlStdOperatorTable.SUBSTRING.createCall(at, text, from));
    SqlNode counted =
        SqlStdOperatorTable.MINUS.createCall(
            at, SqlStdOperatorTable.PLUS.createCall(at, copy(place), copy(from)), number(1, at));
    return new SqlCase(
        at,
        null,
        SqlNodeList.of(SqlStdOperatorTable.EQUALS.createCall(at, place, number(0, at))),
        SqlNodeList.of(number(0, at)),
        counted);
  }

  /**
   * {@code DATEDIFF}: how many times the part changes on the way from one date to the other, which is not how
   * much time is between them. From 23:59 to midnight is a day. SQL Server fails where that is past an int.
   */
  private static SqlNode dateDiff(SqlCall call) {
    SqlParserPos at = call.getParserPosition();
    SqlIntervalQualifier part = step(call, call.operand(0));
    SqlNode count =
        SqlStdOperatorTable.TIMESTAMP_DIFF.createCall(
            at, part, begun(at, call.operand(1), part.getUnit()), begun(at, call.operand(2), part.getUnit()));
    return cast(at, count, new SqlBasicTypeNameSpec(SqlTypeName.INTEGER, at));
  }

  /** When the {@code unit} that {@code date} is in began. */
  private static SqlNode begun(SqlParserPos at, SqlNode date, TimeUnit unit) {
    boolean clock = unit == TimeUnit.HOUR || unit == TimeUnit.MINUTE || unit == TimeUnit.SECOND;
    // A text or a parameter may bring a time with its date, and a date alone is read from neither then.
    SqlNode typed =
        clock || date instanceof SqlCharStringLiteral || date instanceof SqlDynamicParam
            ? cast(at, date, new SqlBasicTypeNameSpec(SqlTypeName.TIMESTAMP, 7, at))
            : date;
    if (!clock) {
      typed = cast(at, typed, new SqlBasicTypeNameSpec(SqlTypeName.DATE, at));
    }
    return unit == TimeUnit.DAY ? typed : floor(at, typed, unit);
  }

  private static SqlNode cast(SqlParserPos at, SqlNode value, SqlBasicTypeNameSpec type) {
    return SqlStdOperatorTable.CAST.createCall(at, value, new SqlDataTypeSpec(type, at));
  }

  /** {@code DATEPART}, an int. A part of a second is counted from the second before it. */
  private static SqlNode datePart(SqlCall call) {
    SqlParserPos at = call.getParserPosition();
    String name = call.operand(0) instanceof SqlCharStringLiteral text ? text.getValueAs(String.class).toLowerCase(Locale.ROOT) : "";
    TimeUnit fraction =
        switch (name) {
          case "millisecond", "ms" -> TimeUnit.MILLISECOND;
          case "microsecond", "mcs" -> TimeUnit.MICROSECOND;
          default -> null;
        };
    if (fraction == null) {
      return extract(at, part(call, call.operand(0)).getUnit(), call.operand(1));
    }

    SqlNode second =
        SqlStdOperatorTable.FLOOR.createCall(
            at, copy(call.operand(1)), new SqlIntervalQualifier(TimeUnit.SECOND, null, at));
    return SqlServerConversions.asInt(
        SqlStdOperatorTable.TIMESTAMP_DIFF.createCall(
            at, new SqlIntervalQualifier(fraction, null, at), second, call.operand(1)));
  }

  private static SqlNode extract(SqlParserPos at, TimeUnit part, SqlNode date) {
    return SqlServerConversions.asInt(
        SqlStdOperatorTable.EXTRACT.createCall(at, new SqlIntervalQualifier(part, null, at), date));
  }

  /** {@code ROUND(x, digits, how)}, which cuts the other digits off where {@code how} is anything but 0. */
  private static SqlNode round(SqlCall call) {
    if (!(call.operand(2) instanceof SqlNumericLiteral how && how.isInteger())) {
      throw SqlServerParser.refused(
          call.operand(2).getParserPosition(), "The third argument of ROUND is read only as a whole number, written out");
    }
    return (how.bigDecimalValue().signum() == 0 ? SqlStdOperatorTable.ROUND : SqlStdOperatorTable.TRUNCATE)
        .createCall(call.getParserPosition(), call.operand(0), call.operand(1));
  }

  private static SqlNode substring(SqlParserPos at, SqlNode text, SqlNode start, SqlNode length) {
    return SqlStdOperatorTable.SUBSTRING.createCall(at, text, start, length);
  }

  private static SqlNode length(SqlParserPos at, SqlNode text) {
    return SqlStdOperatorTable.CHAR_LENGTH.createCall(at, text);
  }

  private static SqlLiteral number(int value, SqlParserPos at) {
    return SqlLiteral.createExactNumeric(Integer.toString(value), at);
  }

  /** The part of a date a call names. {@link SqlServerParser} hands its name on as text, quoted or not. */
  private static SqlIntervalQualifier part(SqlCall call, SqlNode name) {
    TimeUnit unit =
        name instanceof SqlCharStringLiteral text
            ? PARTS.get(text.getValueAs(String.class).toLowerCase(Locale.ROOT))
            : null;
    if (unit == null) {
      throw SqlServerParser.refused(
          name.getParserPosition(),
          call.getOperator().getName().toUpperCase(Locale.ROOT)
              + " is read with one of the parts year, quarter, month, dayofyear, day, hour, minute and second,"
              + (call.getOperator().getName().equalsIgnoreCase("DATEPART") ? " or millisecond and microsecond," : "")
              + " or SQL Server's short names for them");
    }
    return new SqlIntervalQualifier(unit, null, name.getParserPosition());
  }

  /** The step DATEADD takes, where a day of the year is a day. */
  private static SqlIntervalQualifier step(SqlCall call, SqlNode name) {
    SqlIntervalQualifier part = part(call, name);
    return part.getUnit() == TimeUnit.DOY ? new SqlIntervalQualifier(TimeUnit.DAY, null, part.getParserPosition()) : part;
  }

  /**
   * {@code DATEFROMPARTS} over a date's own year, which is how Excel asks for the first or the last day of
   * the month or the year a date is in, and for the first of its quarter. SQL Server fails on parts that
   * make no date, and a sum of intervals would not, so no other parts are read.
   */
  private static SqlNode dateFromParts(SqlCall call) {
    SqlParserPos at = call.getParserPosition();
    SqlNode date = extracted(call.operand(0), TimeUnit.YEAR);
    SqlNode day = date == null ? null : dayOf(at, date, call.operand(1), call.operand(2));
    if (day == null) {
      throw SqlServerParser.refused(
          at,
          "DATEFROMPARTS is read only as the first or the last day of the month or the year a date is in,"
              + " or as the first of its quarter, in the words Excel asks for each");
    }

    return SqlStdOperatorTable.CAST.createCall(
        at, day, new SqlDataTypeSpec(new SqlBasicTypeNameSpec(SqlTypeName.DATE, at), at));
  }

  /** The day {@code month} and {@code day} name in the year of {@code date}, or null where they are not read. */
  private static @Nullable SqlNode dayOf(SqlParserPos at, SqlNode date, SqlNode month, SqlNode day) {
    if (is(day, 1)) {
      TimeUnit start =
          is(month, 1) ? TimeUnit.YEAR
              : same(date, extracted(month, TimeUnit.MONTH)) ? TimeUnit.MONTH
              : same(date, extracted(quartersFirstMonth(month), TimeUnit.QUARTER)) ? TimeUnit.QUARTER
              : null;
      return start == null ? null : floor(at, date, start);
    }

    // The last day is counted on from January's, and moved to its month, where a day the month does not
    // have is its last. That never leaves the year, as a day back from the next month would in 9999.
    SqlNode januarysLast = plus(at, TimeUnit.DAY, number(30, at), floor(at, date, TimeUnit.YEAR));
    if (is(month, 12) && is(day, 31)) {
      return plus(at, TimeUnit.MONTH, number(11, at), januarysLast);
    }

    SqlNode end = extracted(day, TimeUnit.DAY);
    return same(date, extracted(month, TimeUnit.MONTH)) && end != null && same(date, argument(end, "EOMONTH"))
        ? plus(at, TimeUnit.MONTH, SqlStdOperatorTable.MINUS.createCall(at, month, number(1, at)), januarysLast)
        : null;
  }

  /** The quarter in {@code 3 * quarter - 2}, or null. */
  private static @Nullable SqlNode quartersFirstMonth(SqlNode node) {
    return node instanceof SqlCall less
            && less.getKind() == SqlKind.MINUS
            && less.operandCount() == 2
            && is(less.operand(1), 2)
            && less.operand(0) instanceof SqlCall times
            && times.getKind() == SqlKind.TIMES
            && is(times.operand(0), 3)
        ? times.operand(1)
        : null;
  }

  private static SqlNode floor(SqlParserPos at, SqlNode date, TimeUnit unit) {
    return SqlStdOperatorTable.FLOOR.createCall(at, date, new SqlIntervalQualifier(unit, null, at));
  }

  private static SqlNode plus(SqlParserPos at, TimeUnit unit, SqlNode count, SqlNode date) {
    return SqlStdOperatorTable.TIMESTAMP_ADD.createCall(at, new SqlIntervalQualifier(unit, null, at), count, date);
  }

  private static boolean is(SqlNode node, int value) {
    return node instanceof SqlLiteral literal && Integer.toString(value).equals(literal.toValue());
  }

  private static boolean same(SqlNode date, @Nullable SqlNode other) {
    return other != null && date.equalsDeep(other, Litmus.IGNORE);
  }

  /** The one argument of a call by this name, or null. */
  private static @Nullable SqlNode argument(SqlNode node, String function) {
    return node instanceof SqlCall call
            && call.operandCount() == 1
            && call.getOperator().getName().equalsIgnoreCase(function)
        ? call.operand(0)
        : null;
  }

  private static @Nullable SqlNode extracted(@Nullable SqlNode node, TimeUnit unit) {
    return node instanceof SqlCall made
            && made.getOperator() == SqlStdOperatorTable.CAST
            && made.operand(0) instanceof SqlCall call
            && call.getOperator() == SqlStdOperatorTable.EXTRACT
            && call.operand(0) instanceof SqlIntervalQualifier part
            && part.getUnit() == unit
        ? call.operand(1)
        : null;
  }

  private static boolean isConcat(SqlCall call) {
    return call.getOperator().getName().equalsIgnoreCase("CONCAT") && call.operandCount() > 1;
  }

  /**
   * SQL Server's CONCAT, where a NULL adds nothing and a value of another type is written as text.
   * ChalkQL's is {@code ||}, where a NULL makes the whole NULL. Texts written out are one text: it is
   * how Excel writes the set of characters it trims, and a set has to be a constant.
   */
  private static SqlNode joined(SqlCall call) {
    SqlParserPos at = call.getParserPosition();
    if (call.getOperandList().stream().allMatch(SqlCharStringLiteral.class::isInstance)) {
      StringBuilder text = new StringBuilder();
      for (SqlNode piece : call.getOperandList()) {
        text.append(((SqlCharStringLiteral) piece).getValueAs(String.class));
      }
      return SqlLiteral.createCharString(text.toString(), at);
    }

    SqlNode joined = null;
    for (SqlNode piece : call.getOperandList()) {
      SqlParserPos here = piece.getParserPosition();
      SqlNode text =
          SqlStdOperatorTable.COALESCE.createCall(
              here, SqlServerConversions.asText(piece), SqlLiteral.createCharString("", here));
      joined = joined == null ? text : SqlStdOperatorTable.CONCAT.createCall(at, joined, text);
    }
    return joined;
  }

  /**
   * A pivot with what is beneath it visited. A shuttle copies a changed call through its operator,
   * and these two operators make no call of their own kind, so each is rebuilt here.
   *
   * <p>SQL Server names the values a pivot makes columns of as the columns they become, {@code
   * [EUR]}; Calcite wants the value and then the name, {@code 'EUR' AS [EUR]}.
   */
  static SqlNode pivoted(SqlCall call, SqlShuttle visitor) {
    if (call instanceof SqlUnpivot unpivot) {
      return new SqlUnpivot(
          unpivot.getParserPosition(),
          visit(unpivot.query, visitor),
          unpivot.includeNulls,
          unpivot.measureList,
          unpivot.axisList,
          unpivot.inList);
    }

    SqlPivot pivot = (SqlPivot) call;
    List<SqlNode> values = new ArrayList<>();
    for (SqlNode value : pivot.inList) {
      SqlIdentifier name = nameOf(value);
      values.add(
          name == null
              ? value
              : SqlStdOperatorTable.AS.createCall(
                  value.getParserPosition(),
                  SqlNodeList.of(SqlLiteral.createCharString(name.getSimple(), value.getParserPosition())),
                  name));
    }

    SqlNodeList aggregates = new SqlNodeList(pivot.aggList.getParserPosition());
    for (SqlNode aggregate : pivot.aggList) {
      // A pivot takes an aggregate and nothing around it, so a count in one stays a bigint.
      aggregates.add(uncounted(visit(aggregate, visitor)));
    }

    return new SqlPivot(
        pivot.getParserPosition(),
        visit(pivot.query, visitor),
        aggregates,
        pivot.axisList,
        new SqlNodeList(values, pivot.inList.getParserPosition()));
  }

  private static SqlNode uncounted(SqlNode aggregate) {
    if (aggregate.getKind() == SqlKind.AS) {
      SqlCall named = (SqlCall) aggregate;
      return named.getOperator().createCall(named.getParserPosition(), uncounted(named.operand(0)), named.operand(1));
    }
    return isInt(aggregate) ? ((SqlCall) aggregate).operand(0) : aggregate;
  }

  private static SqlNode visit(SqlNode node, SqlShuttle visitor) {
    SqlNode visited = node.accept(visitor);
    return visited == null ? node : visited;
  }

  private static @Nullable SqlIdentifier nameOf(SqlNode value) {
    SqlNode only = value instanceof SqlNodeList list && list.size() == 1 ? list.get(0) : value;
    return only instanceof SqlIdentifier name && name.isSimple() ? name : null;
  }
}
