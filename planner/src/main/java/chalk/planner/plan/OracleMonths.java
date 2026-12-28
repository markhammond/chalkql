package chalk.planner.plan;

import java.math.BigDecimal;
import java.time.DateTimeException;
import java.time.LocalDate;
import java.time.LocalDateTime;
import java.time.YearMonth;
import java.time.format.DateTimeFormatter;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.avatica.util.TimeUnitRange;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexExecutor;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlCallBinding;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlFunctionCategory;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeFamily;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.util.DateString;
import org.apache.calcite.util.TimestampString;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Months in Oracle, which has two rules of its own (F509).
 *
 * <p><b>{@code d + INTERVAL '1' MONTH}</b> is ORA-01839 in Oracle where the month has no such day, and
 * one such row fails the statement. ChalkQL, PostgreSQL and DuckDB give the month's last day. So Oracle
 * is sent {@code ADD_MONTHS}, less the days it goes past the one it started from:
 *
 * <pre>{@code
 * ADD_MONTHS(d, n) - GREATEST(EXTRACT(DAY FROM ADD_MONTHS(d, n)) - EXTRACT(DAY FROM d), 0)
 * }</pre>
 *
 * <p>{@code ADD_MONTHS} gives a {@code DATE}, without the parts of a second, so a timestamp is moved by
 * the days between the two dates instead. A timestamp with a time zone is not sent at all ({@link
 * UtcTimestamps}).
 *
 * <p><b>{@link #ADD_MONTHS}</b>, with Oracle's library named, is Oracle's function: the last day of a
 * month stays the last day, so 28 February and a month is 31 March. Calcite plans it as {@code d + n
 * months}. Spark's of the same name, whose documentation keeps the day since 3.0, is that, and is left.
 */
public final class OracleMonths {
  private OracleMonths() {}

  /**
   * {@code ADD_MONTHS(d, n)}. Of a {@code DATE} it is a {@code DATE}. Oracle's {@code DATE} has a time of
   * day to the second, so of a timestamp it is a {@code TIMESTAMP(0)}, the parts of a second cut; one with
   * a time zone is read in UTC.
   */
  public static final SqlFunction ADD_MONTHS =
      new SqlFunction(
          "ADD_MONTHS",
          SqlKind.OTHER_FUNCTION,
          binding -> {
            RelDataTypeFactory types = binding.getTypeFactory();
            RelDataType moved = binding.getOperandType(0);
            RelDataType type =
                types.createSqlType(
                    moved.getSqlTypeName() == SqlTypeName.DATE ? SqlTypeName.DATE : SqlTypeName.TIMESTAMP);
            return withNulls(types, type, moved.isNullable() || binding.getOperandType(1).isNullable());
          },
          (binding, returned, operands) -> {
            RelDataTypeFactory types = binding.getTypeFactory();
            operands[1] = withNulls(types, types.createSqlType(SqlTypeName.INTEGER), true);
          },
          OperandTypes.family(SqlTypeFamily.DATETIME, SqlTypeFamily.NUMERIC),
          SqlFunctionCategory.TIMEDATE) {
        @Override
        public boolean checkOperandTypes(SqlCallBinding binding, boolean throwOnFailure) {
          if (!super.checkOperandTypes(binding, throwOnFailure)) {
            return false;
          }
          RelDataType moved = binding.getOperandType(0);
          if (isDateOrWallClock(moved.getSqlTypeName())
              || UtcTimestamps.isInstant(moved)
              || moved.getSqlTypeName() == SqlTypeName.NULL) {
            return true;
          }
          if (throwOnFailure) {
            throw binding.newValidationSignatureError();
          }
          return false;
        }
      };

  /** A {@code DATE} moved by a count of months, as Oracle is sent it. */
  private static final SqlFunction MOVED_DATE =
      new Moved("$chalk$oracle_date_plus_months") {
        @Override
        void write(SqlWriter writer, SqlCall call) {
          writeAdded(writer, call, false);
          writer.print("- ");
          writePast(writer, call, false);
        }
      };

  /** A {@code TIMESTAMP} moved by the days between its date and that date moved. */
  private static final SqlFunction MOVED_TIMESTAMP =
      new Moved("$chalk$oracle_timestamp_plus_months") {
        @Override
        void write(SqlWriter writer, SqlCall call) {
          call.operand(0).unparse(writer, 0, 0);
          writer.print("+ ");
          SqlWriter.Frame days = writer.startFunCall("NUMTODSINTERVAL");
          writeAdded(writer, call, true);
          writer.print("- ");
          writePast(writer, call, true);
          writer.print("- ");
          writeDate(writer, call, true);
          writer.sep(",", true);
          writer.literal("'DAY'");
          writer.endFunCall(days);
        }
      };

  private abstract static class Moved extends SqlFunction {
    Moved(String name) {
      super(
          name,
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0_NULLABLE,
          null,
          OperandTypes.VARIADIC,
          SqlFunctionCategory.TIMEDATE);
    }

    abstract void write(SqlWriter writer, SqlCall call);

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      SqlWriter.Frame whole = writer.startList("(", ")");
      write(writer, call);
      writer.endList(whole);
    }

    /** {@code ADD_MONTHS(d, n)}, of a timestamp's date. */
    static void writeAdded(SqlWriter writer, SqlCall call, boolean ofTimestamp) {
      SqlWriter.Frame added = writer.startFunCall("ADD_MONTHS");
      writeDate(writer, call, ofTimestamp);
      writer.sep(",", true);
      call.operand(1).unparse(writer, 0, 0);
      writer.endFunCall(added);
    }

    /** The days {@code ADD_MONTHS} goes past the day it started from: none, unless that was a month's last. */
    static void writePast(SqlWriter writer, SqlCall call, boolean ofTimestamp) {
      SqlWriter.Frame past = writer.startFunCall("GREATEST");
      writer.print("EXTRACT(DAY FROM ");
      writeAdded(writer, call, ofTimestamp);
      writer.print(") - EXTRACT(DAY FROM ");
      call.operand(0).unparse(writer, 0, 0);
      writer.print(")");
      writer.sep(",", true);
      writer.print("0");
      writer.endFunCall(past);
    }

    static void writeDate(SqlWriter writer, SqlCall call, boolean ofTimestamp) {
      if (!ofTimestamp) {
        call.operand(0).unparse(writer, 0, 0);
        return;
      }
      SqlWriter.Frame date = writer.startFunCall("TRUNC");
      call.operand(0).unparse(writer, 0, 0);
      writer.endFunCall(date);
    }
  }

  // ---- a date and an interval of months ----

  /** Whether {@code node} is a date or a wall clock plus or minus an interval of months or years. */
  static boolean moves(RexNode node) {
    return node instanceof RexCall call
        && (call.getKind() == SqlKind.PLUS || call.getKind() == SqlKind.MINUS)
        && call.getOperands().size() == 2
        && isDateOrWallClock(call.getType().getSqlTypeName())
        && call.getOperands().stream().anyMatch(OracleMonths::isMonths);
  }

  /** What such a sum moves. */
  static RexNode moved(RexCall sum) {
    return sum.getOperands().get(isMonths(sum.getOperands().get(0)) ? 1 : 0);
  }

  /** The months such a sum moves it by, as a whole number, or null where the interval does not say. */
  static @Nullable RexNode months(RexBuilder rex, RexCall sum) {
    RexNode count = count(rex, sum.getOperands().get(isMonths(sum.getOperands().get(0)) ? 0 : 1));
    return count == null || sum.getKind() == SqlKind.PLUS ? count : negated(rex, count);
  }

  /**
   * How many times over what is under {@code node} is moved by months. Each writes what it moves several
   * times, so a sum of sums grows quickly, and {@link PushdownGate} sends no more than two.
   */
  static int depth(RexNode node) {
    if (!(node instanceof RexCall call)) {
      return 0;
    }
    int under = call.getOperands().stream().mapToInt(OracleMonths::depth).max().orElse(0);
    return moves(call) || is(call) ? under + 1 : under;
  }

  /**
   * Each date moved by months, in the form Oracle answers as ChalkQL does. A {@code TIMESTAMP(0)}
   * parameter is moved as the {@code DATE} it is to Oracle (F520), so the bound is one too.
   */
  public static RexShuttle shuttle(RexBuilder rex, SqlDialect dialect) {
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!moves(visited)) {
          return visited;
        }
        RexCall sum = (RexCall) visited;
        RexNode months = months(rex, sum);
        if (months == null) {
          return visited;
        }
        RexNode moved =
            moved(sum) instanceof RexDynamicParam parameter
                ? SourceDialects.movedParameter(rex, parameter, dialect)
                : moved(sum);
        return rex.makeCall(
            sum.getType(),
            moved.getType().getSqlTypeName() == SqlTypeName.DATE ? MOVED_DATE : MOVED_TIMESTAMP,
            List.of(moved, months));
      }
    };
  }

  /**
   * An interval of months as a whole number of them: a literal's, a number times one, a parameter, which
   * is bound as its count, or a sum of those.
   */
  private static @Nullable RexNode count(RexBuilder rex, RexNode interval) {
    if (interval instanceof RexLiteral literal) {
      BigDecimal months = literal.getValueAs(BigDecimal.class);
      return months == null ? null : rex.makeExactLiteral(months);
    }
    if (interval instanceof RexDynamicParam parameter) {
      // A context's value is bound by the executor, and never travels.
      return parameter instanceof chalk.planner.entitlement.BoundParam
          ? null
          : rex.makeDynamicParam(
              withNulls(
                  rex.getTypeFactory(),
                  rex.getTypeFactory().createSqlType(SqlTypeName.INTEGER),
                  parameter.getType().isNullable()),
              parameter.getIndex());
    }
    if (!(interval instanceof RexCall call)) {
      return null;
    }
    List<RexNode> operands = call.getOperands();
    switch (call.getKind()) {
      case CAST:
        return operands.get(0).getType().getSqlTypeName() == call.getType().getSqlTypeName()
            ? count(rex, operands.get(0))
            : null;
      case MINUS_PREFIX:
        RexNode negative = count(rex, operands.get(0));
        return negative == null ? null : negated(rex, negative);
      case TIMES:
        RexNode by = operands.get(isMonths(operands.get(0)) ? 1 : 0);
        RexNode each = count(rex, operands.get(isMonths(operands.get(0)) ? 0 : 1));
        if (each == null || !SqlTypeUtil.isIntType(by.getType())) {
          return null;
        }
        return BigDecimal.ONE.equals(number(each)) ? by : rex.makeCall(SqlStdOperatorTable.MULTIPLY, by, each);
      case PLUS, MINUS:
        RexNode left = count(rex, operands.get(0));
        RexNode right = count(rex, operands.get(1));
        return left == null || right == null
            ? null
            : rex.makeCall(
                call.getKind() == SqlKind.PLUS ? SqlStdOperatorTable.PLUS : SqlStdOperatorTable.MINUS, left, right);
      default:
        return null;
    }
  }

  /** {@code -n}, by a multiplication, which the count of an interval may be already. */
  private static RexNode negated(RexBuilder rex, RexNode count) {
    BigDecimal number = number(count);
    if (number != null) {
      return rex.makeExactLiteral(number.negate());
    }
    if (count instanceof RexCall product
        && product.getKind() == SqlKind.TIMES
        && number(product.getOperands().get(1)) instanceof BigDecimal each) {
      return rex.makeCall(
          SqlStdOperatorTable.MULTIPLY, product.getOperands().get(0), rex.makeExactLiteral(each.negate()));
    }
    return rex.makeCall(SqlStdOperatorTable.MULTIPLY, count, rex.makeExactLiteral(BigDecimal.ONE.negate()));
  }

  private static @Nullable BigDecimal number(RexNode node) {
    return node instanceof RexLiteral literal ? literal.getValueAs(BigDecimal.class) : null;
  }

  private static boolean isMonths(RexNode node) {
    return SqlTypeName.YEAR_INTERVAL_TYPES.contains(node.getType().getSqlTypeName());
  }

  private static boolean isDateOrWallClock(SqlTypeName type) {
    return type == SqlTypeName.DATE || type == SqlTypeName.TIMESTAMP;
  }

  private static RelDataType withNulls(RelDataTypeFactory types, RelDataType type, boolean nullable) {
    return types.createTypeWithNullability(type, nullable);
  }

  // ---- Oracle's own ADD_MONTHS ----

  /** Whether {@code node} is Oracle's {@code ADD_MONTHS}, which only Oracle is sent. */
  public static boolean is(RexNode node) {
    return node instanceof RexCall call && call.getOperator() == ADD_MONTHS;
  }

  /**
   * {@code ADD_MONTHS(d, n)} as ChalkQL and every other database work it out. A month added to the 31st
   * is a last day already. The last day of a shorter month is 31 days before the last day of the next,
   * which has 31 days: that is so of every shorter month, and moved from there by a month less, it is a
   * last day still.
   *
   * <pre>{@code
   * CASE
   *   WHEN EXTRACT(DAY FROM d) = 31 THEN d + n months
   *   WHEN EXTRACT(DAY FROM d + 1 day) = 1 THEN d + 31 days + (n - 1) months
   *   ELSE d + n months
   * END
   * }</pre>
   *
   * <p>No date on the way is later than 31 December of the year {@code d} is in, so the last day a date
   * can be, which often stands for "no end", is moved as any other is.
   */
  public static RexNode expand(RexBuilder rex, RexCall call) {
    RelDataType type = call.getType();
    RexNode day = rex.ensureType(type, call.getOperands().get(0), false);
    RexNode count = call.getOperands().get(1);
    RexNode moved = plus(rex, type, day, months(rex, count));
    BigDecimal number = number(count);
    RexNode less =
        number == null
            ? rex.makeCall(SqlStdOperatorTable.MINUS, count, rex.makeExactLiteral(BigDecimal.ONE))
            : rex.makeExactLiteral(number.subtract(BigDecimal.ONE));
    return rex.makeCall(
        type,
        SqlStdOperatorTable.CASE,
        List.of(
            isDay(rex, day, 31),
            moved,
            isDay(rex, plus(rex, type, day, days(rex, 1)), 1),
            plus(rex, type, plus(rex, type, day, days(rex, 31)), months(rex, less)),
            moved));
  }

  private static RexNode isDay(RexBuilder rex, RexNode date, int day) {
    return rex.makeCall(
        SqlStdOperatorTable.EQUALS,
        rex.makeCall(SqlStdOperatorTable.EXTRACT, rex.makeFlag(TimeUnitRange.DAY), date),
        rex.makeExactLiteral(BigDecimal.valueOf(day)));
  }

  /** So many months as an interval: a literal where the count is one, or the count times a month. */
  private static RexNode months(RexBuilder rex, RexNode count) {
    BigDecimal number = number(count);
    RexNode interval =
        rex.makeIntervalLiteral(
            number == null ? BigDecimal.ONE : number,
            new SqlIntervalQualifier(TimeUnit.MONTH, null, SqlParserPos.ZERO));
    return number != null
        ? interval
        : rex.makeCall(
            withNulls(rex.getTypeFactory(), interval.getType(), count.getType().isNullable()),
            SqlStdOperatorTable.MULTIPLY,
            List.of(count, interval));
  }

  /**
   * {@code expression} with each {@code ADD_MONTHS} of constants worked out, what it moves first by {@code
   * executor}. One whose answer no literal holds is left for the executor.
   */
  static RexNode fold(RexBuilder rex, RexNode expression, RexExecutor executor) {
    return expression.accept(
        new RexShuttle() {
          @Override
          public RexNode visitCall(RexCall call) {
            RexNode visited = super.visitCall(call);
            if (!is(visited) || !RexUtil.isConstant(visited)) {
              return visited;
            }
            List<RexNode> operands = new ArrayList<>();
            executor.reduce(rex, ((RexCall) visited).getOperands(), operands);
            return operands.get(0) instanceof RexLiteral day && operands.get(1) instanceof RexLiteral count
                ? folded(rex, (RexCall) visited, day, count)
                : visited;
          }
        });
  }

  private static RexNode folded(RexBuilder rex, RexCall call, RexLiteral day, RexLiteral count) {
    RelDataType type = call.getType();
    if (day.isNull() || count.isNull()) {
      return rex.makeNullLiteral(type);
    }
    boolean isDate = type.getSqlTypeName() == SqlTypeName.DATE;
    try {
      LocalDateTime from =
          isDate
              ? LocalDate.parse(day.getValueAs(DateString.class).toString()).atStartOfDay()
              : LocalDateTime.parse(
                  day.getValueAs(TimestampString.class).round(0).toString().replace(' ', 'T'));
      LocalDateTime to = from.plusMonths(count.getValueAs(BigDecimal.class).longValueExact());
      if (from.getDayOfMonth() == YearMonth.from(from).lengthOfMonth()) {
        to = to.withDayOfMonth(YearMonth.from(to).lengthOfMonth());
      }
      return to.getYear() < 1 || to.getYear() > 9999
          ? call
          : isDate
              ? rex.makeDateLiteral(DateString.fromDaysSinceEpoch((int) to.toLocalDate().toEpochDay()))
              : rex.makeLiteral(
                  new TimestampString(to.format(DateTimeFormatter.ofPattern("uuuu-MM-dd HH:mm:ss"))), type, false);
    } catch (DateTimeException | ArithmeticException outOfRange) {
      return call;
    }
  }

  /** Whether {@code expression} holds an {@code ADD_MONTHS} {@link #fold} left. */
  static boolean addsSomething(RexNode expression) {
    boolean[] found = new boolean[1];
    expression.accept(
        new RexVisitorImpl<Void>(true) {
          @Override
          public Void visitCall(RexCall call) {
            found[0] |= is(call);
            return super.visitCall(call);
          }
        });
    return found[0];
  }

  /** Every {@code ADD_MONTHS} under {@code node}, worked out. */
  public static RexShuttle expander(RexBuilder rex) {
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        return is(visited) ? expand(rex, (RexCall) visited) : visited;
      }
    };
  }

  private static RexNode plus(RexBuilder rex, RelDataType type, RexNode day, RexNode interval) {
    return rex.makeCall(type, SqlStdOperatorTable.DATETIME_PLUS, List.of(day, interval));
  }

  private static RexNode days(RexBuilder rex, int days) {
    return rex.makeIntervalLiteral(
        BigDecimal.valueOf(days * 86_400_000L), new SqlIntervalQualifier(TimeUnit.DAY, null, SqlParserPos.ZERO));
  }

  /** The call for a statement's {@code ADD_MONTHS}: its count a whole number, a fraction cut as Oracle cuts it. */
  public static RexNode make(RexBuilder rex, RelDataType type, RexNode day, RexNode count) {
    if (RexUtil.isNullLiteral(day, true) || RexUtil.isNullLiteral(count, true)) {
      return rex.makeNullLiteral(type);
    }
    RexNode whole =
        SqlTypeUtil.isIntType(count.getType())
            ? count
            : rex.makeCast(
                withNulls(
                    rex.getTypeFactory(),
                    rex.getTypeFactory().createSqlType(SqlTypeName.INTEGER),
                    count.getType().isNullable()),
                rex.makeCall(SqlStdOperatorTable.TRUNCATE, count, rex.makeExactLiteral(BigDecimal.ZERO)));
    // An instant's wall clock in UTC, before a database could read it in its session's zone.
    RexNode moved = UtcTimestamps.isInstant(day.getType()) ? rex.ensureType(type, day, false) : day;
    return rex.makeCall(type, ADD_MONTHS, List.of(moved, whole));
  }
}
