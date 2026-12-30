package chalk.planner.ir;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.plan.ChalkOperatorTable;
import chalk.planner.plan.MovedDates;
import chalk.planner.plan.OracleMonths;
import chalk.planner.plan.TextCut;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import org.apache.calcite.avatica.util.ByteString;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.avatica.util.TimeUnitRange;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql2rel.SqlRexContext;
import org.apache.calcite.sql2rel.SqlRexConvertlet;
import org.apache.calcite.sql2rel.StandardConvertletTable;
import org.apache.calcite.util.DateString;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Ordinary functions written as the expressions they stand for (D415), as {@code LEFT} and {@code
 * LEAST} are, so a policy, the pushdown gate and the executors meet nothing they do not already know.
 */
final class WrittenOutConvertlets {
  private WrittenOutConvertlets() {}

  /** A Monday, which {@code DATE_TRUNC('week', …)} counts its weeks from. */
  private static final DateString MONDAY = new DateString(1970, 1, 5);

  private static final Set<TimeUnitRange> WITHIN_A_DAY =
      Set.of(TimeUnitRange.DAY, TimeUnitRange.HOUR, TimeUnitRange.MINUTE, TimeUnitRange.SECOND);

  private static final BigDecimal DAY_MILLIS = BigDecimal.valueOf(86_400_000L);

  /** What writes this call out, or null where it is one the standard convertlets write. */
  static @Nullable SqlRexConvertlet get(SqlCall call) {
    SqlOperator operator = call.getOperator();
    if (operator == SqlLibraryOperators.POW) {
      return WrittenOutConvertlets::power;
    }
    if (operator == ChalkOperatorTable.DATE_TRUNC) {
      return WrittenOutConvertlets::dateTrunc;
    }
    if (operator == SqlStdOperatorTable.LAST_DAY) {
      return WrittenOutConvertlets::lastDay;
    }
    if (operator == OracleMonths.ADD_MONTHS) {
      return (cx, months) ->
          OracleMonths.make(
              cx.getRexBuilder(),
              typeOf(cx, months),
              cx.convertExpression(months.operand(0)),
              cx.convertExpression(months.operand(1)));
    }
    if (operator == SqlLibraryOperators.DATE_ADD_SPARK || operator == SqlLibraryOperators.DATE_SUB_SPARK) {
      return (cx, days) -> counted(cx, days, "days", "DAY");
    }
    if (operator == SqlLibraryOperators.ADD_MONTHS) {
      return (cx, months) -> counted(cx, months, "months", "MONTH");
    }
    if (operator == SqlStdOperatorTable.OVERLAY) {
      return WrittenOutConvertlets::overlay;
    }
    if (operator == ChalkOperatorTable.LENGTH) {
      return WrittenOutConvertlets::length;
    }
    if (operator == ChalkOperatorTable.OCTET_LENGTH) {
      return WrittenOutConvertlets::octetLength;
    }
    if (operator == SqlStdOperatorTable.PLUS
        || operator == SqlStdOperatorTable.MINUS
        || operator.getKind() == SqlKind.TIMESTAMP_ADD) {
      return WrittenOutConvertlets::moved;
    }
    if ((operator.getKind() == SqlKind.LAG || operator.getKind() == SqlKind.LEAD) && call.operandCount() == 3) {
      return WrittenOutConvertlets::withDefault;
    }
    return operator == ChalkOperatorTable.TRUNC
            || operator == SqlStdOperatorTable.ROUND
            || operator == SqlStdOperatorTable.TRUNCATE
            || operator.getKind() == SqlKind.FLOOR
            || operator.getKind() == SqlKind.CEIL
        ? WrittenOutConvertlets::rounded
        : null;
  }

  /**
   * Spark's and Hive's {@code DATE_ADD}, {@code DATE_SUB} and {@code ADD_MONTHS}, whose second argument
   * is a whole number, as theirs is. Calcite takes anything, and multiplied an interval by a day:
   * {@code DATE_ADD(d, INTERVAL '2' MONTH)} was two days on.
   */
  private static RexNode counted(SqlRexContext cx, SqlCall call, String units, String unit) {
    RelDataType by = cx.getValidator().getValidatedNodeType(call.operand(1));
    boolean fraction = SqlTypeUtil.isApproximateNumeric(by) || SqlTypeUtil.isDecimal(by) && by.getScale() > 0;
    if (fraction || SqlTypeUtil.isInterval(by)) {
      String name = call.getOperator().getName();
      throw new UnsupportedFeatureException(
          ErrorCode.UNSUPPORTED_FUNCTION,
          name + " by " + (fraction ? "part of a number" : "an INTERVAL"),
          "It counts whole " + units + ", as in " + name + "(d, 2). An interval is added with + or -, as in "
              + "d + INTERVAL '2' " + unit + ".");
    }
    return StandardConvertletTable.INSTANCE.get(call).convertCall(cx, call);
  }

  /**
   * A date or a time moved by an interval, of the type {@link MovedDates} gives it. A {@code DATE} that
   * becomes a {@code TIMESTAMP} is cast to one first, so that nothing after this counts days as hours.
   * Any other sum is as Calcite writes it.
   */
  private static RexNode moved(SqlRexContext cx, SqlCall call) {
    RexNode made = StandardConvertletTable.INSTANCE.get(call).convertCall(cx, call);
    if (!(made instanceof RexCall sum)
        || sum.getOperands().size() != 2
        || !SqlTypeUtil.isDatetime(sum.getOperands().get(0).getType())
        || !SqlTypeUtil.isInterval(sum.getOperands().get(1).getType())) {
      return made;
    }
    RexBuilder rex = cx.getRexBuilder();
    RelDataTypeFactory types = rex.getTypeFactory();
    RexNode from = sum.getOperands().get(0);
    RexNode by = sum.getOperands().get(1);
    RelDataType type;
    if (call.getOperator().getKind() == SqlKind.TIMESTAMP_ADD) {
      type = MovedDates.typeOfAdded(call, sum.getType(), types);
    } else {
      RelDataType first = cx.getValidator().getValidatedNodeTypeIfKnown(call.operand(0));
      SqlNode interval = call.operand(first != null && SqlTypeUtil.isInterval(first) ? 0 : 1);
      type = MovedDates.typeOf(from.getType(), by.getType(), interval, types);
    }
    type = type == null ? sum.getType() : type;
    if (from.getType().getSqlTypeName() == SqlTypeName.DATE && type.getSqlTypeName() == SqlTypeName.TIMESTAMP) {
      from = rex.makeCast(types.createTypeWithNullability(type, from.getType().isNullable()), from);
    }
    type = types.createTypeWithNullability(type, sum.getType().isNullable());
    return from == sum.getOperands().get(0) && type.equals(sum.getType())
        ? sum
        : rex.makeCall(type, sum.getOperator(), List.of(from, by));
  }

  /**
   * {@code LAG(x, 1, 0)} and {@code LEAD}, over {@code x} in the type it shares with the default, which is
   * the type of the answer. The executor copies {@code x} as it is.
   */
  private static RexNode withDefault(SqlRexContext cx, SqlCall call) {
    RexNode made = StandardConvertletTable.INSTANCE.get(call).convertCall(cx, call);
    RelDataType of = made instanceof RexCall read ? read.getOperands().get(0).getType() : made.getType();
    if (SqlTypeUtil.isCharacter(of) || SqlTypeUtil.equalSansNullability(cx.getTypeFactory(), of, made.getType())) {
      return made;
    }
    List<RexNode> operands = new java.util.ArrayList<>(((RexCall) made).getOperands());
    RexBuilder rex = cx.getRexBuilder();
    operands.set(
        0,
        rex.makeCast(rex.getTypeFactory().createTypeWithNullability(made.getType(), of.isNullable()), operands.get(0)));
    return rex.makeCall(made.getType(), ((RexCall) made).getOperator(), operands);
  }

  private static RexNode power(SqlRexContext cx, SqlCall call) {
    return cx.getRexBuilder().makeCall(typeOf(cx, call), SqlStdOperatorTable.POWER, operands(cx, call));
  }

  /**
   * {@code FLOOR}, {@code CEIL}, {@code ROUND} and {@code TRUNCATE}, and {@code TRUNC}, which is the
   * last by the name most databases give it.
   *
   * <p>A whole number is already rounded, so over an integer each is the number itself. Only a digit
   * count below zero changes one, {@code ROUND(1250, -2)}, and that is worked out as a decimal. The
   * result is of the integer's own type, and a number rounded past its range fails as any does.
   */
  private static RexNode rounded(SqlRexContext cx, SqlCall call) {
    SqlOperator operator =
        call.getOperator() == ChalkOperatorTable.TRUNC ? SqlStdOperatorTable.TRUNCATE : call.getOperator();
    RelDataType of = cx.getValidator().getValidatedNodeType(call.operand(0));
    if (!SqlTypeName.INT_TYPES.contains(of.getSqlTypeName())) {
      return operator == call.getOperator()
          ? StandardConvertletTable.INSTANCE.get(call).convertCall(cx, call)
          : cx.getRexBuilder().makeCall(typeOf(cx, call), operator, operands(cx, call));
    }

    RexBuilder rex = cx.getRexBuilder();
    List<RexNode> operands = operands(cx, call);
    RelDataType type = typeOf(cx, call);
    RexNode number = operands.get(0);
    if (operands.size() == 1) {
      return rex.ensureType(type, number, false);
    }
    BigDecimal digits = number(operands.get(1));
    if (digits != null && digits.signum() >= 0) {
      return rex.ensureType(type, number, false);
    }
    RelDataTypeFactory types = rex.getTypeFactory();
    // Every BIGINT, and the 10^19 one can round up to.
    RelDataType wide =
        types.createTypeWithNullability(
            types.createSqlType(SqlTypeName.DECIMAL, 20, 0), number.getType().isNullable());
    return rex.makeCast(
        type, rex.makeCall(operator, rex.makeCast(wide, number), operands.get(1)));
  }

  /**
   * {@code DATE_TRUNC('month', x)}, PostgreSQL's and DuckDB's, as {@code FLOOR(x TO MONTH)}. A week
   * starts on a Monday, as theirs do, and is the {@code TIME_BUCKET} of seven days that begins on one.
   * The result is of {@code x}'s own type, as {@code FLOOR}'s is.
   */
  private static RexNode dateTrunc(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    RexNode written = cx.convertExpression(call.operand(0));
    RexNode value = cx.convertExpression(call.operand(1));
    String unit = written instanceof RexLiteral literal ? literal.getValueAs(String.class) : null;
    if (unit == null) {
      throw new UnsupportedFeatureException(
          ErrorCode.NON_CONSTANT_ARGUMENT,
          "DATE_TRUNC with a unit that is not written out",
          "Write the unit as a text, such as DATE_TRUNC('month', " + call.operand(1) + ").");
    }
    RelDataType type = typeOf(cx, call);
    if (RexLiteral.isNullLiteral(value)) {
      return rex.makeNullLiteral(type);
    }
    TimeUnitRange range =
        switch (unit.strip().toLowerCase(Locale.ROOT)) {
          case "year" -> TimeUnitRange.YEAR;
          case "quarter" -> TimeUnitRange.QUARTER;
          case "month" -> TimeUnitRange.MONTH;
          case "week" -> TimeUnitRange.WEEK;
          case "day" -> TimeUnitRange.DAY;
          case "hour" -> TimeUnitRange.HOUR;
          case "minute" -> TimeUnitRange.MINUTE;
          case "second" -> TimeUnitRange.SECOND;
          default ->
              throw new UnsupportedFeatureException(
                  ErrorCode.UNSUPPORTED_FUNCTION,
                  "DATE_TRUNC to '" + unit + "'",
                  "The units are 'year', 'quarter', 'month', 'week', 'day', 'hour', 'minute' and"
                      + " 'second'.");
        };
    boolean date = value.getType().getSqlTypeName() == SqlTypeName.DATE;
    if (range == TimeUnitRange.WEEK) {
      RexNode monday =
          rex.makeCast(
              rex.getTypeFactory().createTypeWithNullability(value.getType(), false),
              rex.makeDateLiteral(MONDAY));
      return rex.makeCall(type, ChalkOperatorTable.TIME_BUCKET, List.of(days(rex, 7), value, monday));
    }
    // A date is a whole day, with nothing smaller to cut.
    if (date && WITHIN_A_DAY.contains(range)) {
      return rex.ensureType(type, value, false);
    }
    return rex.makeCall(type, SqlStdOperatorTable.FLOOR, List.of(value, rex.makeFlag(range)));
  }

  /**
   * {@code LAST_DAY(x)}, from the 30th day after the first of the month. That is the 31st of a month
   * that has one, and in the next month otherwise, whose first is then the day after the last. No
   * month needs a day past its own but those the calendar follows: December 9999 has 31.
   */
  private static RexNode lastDay(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    RelDataType type = typeOf(cx, call);
    RexNode day = rex.ensureType(type, cx.convertExpression(call.operand(0)), false);
    if (RexLiteral.isNullLiteral(day)) {
      return rex.makeNullLiteral(type);
    }
    RexNode thirtieth =
        rex.makeCall(type, SqlStdOperatorTable.DATETIME_PLUS, List.of(monthOf(rex, type, day), days(rex, 30)));
    return rex.makeCall(
        type,
        SqlStdOperatorTable.CASE,
        List.of(
            rex.makeCall(
                SqlStdOperatorTable.EQUALS,
                rex.makeCall(
                    SqlStdOperatorTable.EXTRACT, rex.makeFlag(TimeUnitRange.DAY), thirtieth),
                rex.makeExactLiteral(BigDecimal.valueOf(31))),
            thirtieth,
            rex.makeCall(
                type,
                SqlStdOperatorTable.DATETIME_PLUS,
                List.of(monthOf(rex, type, thirtieth), days(rex, -1)))));
  }

  private static RexNode monthOf(RexBuilder rex, RelDataType type, RexNode day) {
    return rex.makeCall(type, SqlStdOperatorTable.FLOOR, List.of(day, rex.makeFlag(TimeUnitRange.MONTH)));
  }

  private static RexNode days(RexBuilder rex, int days) {
    return rex.makeIntervalLiteral(
        DAY_MILLIS.multiply(BigDecimal.valueOf(days)),
        new SqlIntervalQualifier(TimeUnit.DAY, null, SqlParserPos.ZERO));
  }

  /**
   * {@code OVERLAY(text PLACING new FROM start [FOR n])}: the text before {@code start}, the new
   * text, and what follows the {@code n} characters it replaces. Without {@code n} it replaces as many
   * as it has. Over binary values it counts bytes.
   */
  private static RexNode overlay(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    RelDataType type = typeOf(cx, call);
    List<RexNode> operands = operands(cx, call);
    if (operands.stream().anyMatch(RexLiteral::isNullLiteral)) {
      return rex.makeNullLiteral(type);
    }
    RexNode text = operands.get(0);
    RexNode placed = operands.get(1);
    RexNode start = integer(rex, operands.get(2));
    RexNode length =
        operands.size() > 3
            ? integer(rex, operands.get(3))
            : lengthOf(rex, placed);
    RexNode one = rex.makeExactLiteral(BigDecimal.ONE);
    RexNode before =
        rex.makeCall(
            SqlStdOperatorTable.SUBSTRING, text, one, sum(rex, start, SqlStdOperatorTable.MINUS, one));
    RexNode after =
        rex.makeCall(
            SqlStdOperatorTable.SUBSTRING, text, sum(rex, start, SqlStdOperatorTable.PLUS, length));
    return rex.ensureType(
        type,
        rex.makeCall(
            SqlStdOperatorTable.CONCAT, rex.makeCall(SqlStdOperatorTable.CONCAT, before, placed), after),
        false);
  }

  private static RexNode length(SqlRexContext cx, SqlCall call) {
    RexNode value = cx.convertExpression(call.operand(0));
    return cx.getRexBuilder().makeCall(typeOf(cx, call), TextCut.lengthOf(value.getType()), List.of(value));
  }

  /** The bytes of a binary value, or of a text's UTF-8. */
  private static RexNode octetLength(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    RexNode value = cx.convertExpression(call.operand(0));
    RexNode bytes = SqlTypeUtil.isBinary(value.getType()) ? value : CastToLengthConvertlet.asBytes(rex, value, false);
    return rex.makeCall(typeOf(cx, call), SqlStdOperatorTable.OCTET_LENGTH, List.of(bytes));
  }

  /** How many characters or bytes {@code value} has, as a number where it is written out. */
  private static RexNode lengthOf(RexBuilder rex, RexNode value) {
    if (value instanceof RexLiteral literal) {
      if (SqlTypeUtil.isBinary(value.getType())) {
        return rex.makeExactLiteral(BigDecimal.valueOf(literal.getValueAs(ByteString.class).length()));
      }
      String written = literal.getValueAs(String.class);
      return rex.makeExactLiteral(BigDecimal.valueOf(written.codePointCount(0, written.length())));
    }
    return rex.makeCall(TextCut.lengthOf(value.getType()), value);
  }

  /**
   * {@code a + b} or {@code a - b}, worked out where both are written: a mask may cut a text only at
   * places that are.
   */
  private static RexNode sum(RexBuilder rex, RexNode a, SqlOperator operator, RexNode b) {
    BigDecimal left = number(a);
    BigDecimal right = number(b);
    return left == null || right == null
        ? rex.makeCall(operator, a, b)
        : rex.makeExactLiteral(
            operator == SqlStdOperatorTable.PLUS ? left.add(right) : left.subtract(right));
  }

  private static RexNode integer(RexBuilder rex, RexNode count) {
    RelDataTypeFactory types = rex.getTypeFactory();
    return rex.ensureType(
        types.createTypeWithNullability(
            types.createSqlType(SqlTypeName.INTEGER), count.getType().isNullable()),
        count,
        false);
  }

  private static RelDataType typeOf(SqlRexContext cx, SqlCall call) {
    return cx.getValidator().getValidatedNodeType(call);
  }

  private static List<RexNode> operands(SqlRexContext cx, SqlCall call) {
    List<RexNode> operands = new ArrayList<>(call.operandCount());
    call.getOperandList().forEach(operand -> operands.add(cx.convertExpression(operand)));
    return operands;
  }

  /** The number {@code count} is written as, with its sign, or null where it is not a literal. */
  static @Nullable BigDecimal number(RexNode count) {
    if (count instanceof RexLiteral literal) {
      return literal.getValueAs(BigDecimal.class);
    }
    return count.getKind() == SqlKind.MINUS_PREFIX
            && ((RexCall) count).getOperands().get(0) instanceof RexLiteral literal
            && !literal.isNull()
        ? literal.getValueAs(BigDecimal.class).negate()
        : null;
  }
}
