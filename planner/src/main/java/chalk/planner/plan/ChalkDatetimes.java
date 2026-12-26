package chalk.planner.plan;

import java.math.BigDecimal;
import java.time.DateTimeException;
import java.time.LocalDateTime;
import java.time.format.DateTimeFormatter;
import java.time.format.DateTimeFormatterBuilder;
import java.time.temporal.ChronoField;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.util.TimestampString;
import org.apache.calcite.util.Util;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Interval arithmetic over constants, folded to the digit the executor gives over a column.
 *
 * <p>Calcite evaluates a timestamp and a day-time interval as whole milliseconds. {@code TIMESTAMP
 * '2026-01-31 23:59:59.123456' + INTERVAL '1' DAY} folded to a value ending in .123, and {@code
 * TIMESTAMPADD(MICROSECOND, 5, ts)}, which is written with five milliseconds divided by a thousand,
 * added nothing. A constant timestamp with an interval beside it is folded here, and what is left that
 * could lose a digit is left for the executor.
 */
final class ChalkDatetimes {
  private ChalkDatetimes() {}

  private static final DateTimeFormatter FORMAT =
      new DateTimeFormatterBuilder()
          .appendPattern("uuuu-MM-dd HH:mm:ss")
          .appendFraction(ChronoField.NANO_OF_SECOND, 0, 9, true)
          .toFormatter(java.util.Locale.ROOT);

  /** {@code expression} with each constant timestamp moved by the constant intervals beside it. */
  static RexNode fold(RexBuilder rexBuilder, RexNode expression) {
    return expression.accept(new Folder(rexBuilder));
  }

  /** Whether {@code expression} still does arithmetic that whole milliseconds may be too coarse for. */
  static boolean losesDigits(RexNode expression) {
    try {
      expression.accept(
          new RexVisitorImpl<Void>(true) {
            @Override
            public Void visitCall(RexCall call) {
              if (movesATimestamp(call) && call.getType().getPrecision() > 3
                  || isScaled(call)) {
                throw Util.FoundOne.NULL;
              }
              return super.visitCall(call);
            }
          });
      return false;
    } catch (Util.FoundOne found) {
      return true;
    }
  }

  private static boolean movesATimestamp(RexCall call) {
    return (call.getKind() == SqlKind.PLUS || call.getKind() == SqlKind.MINUS)
        && call.getOperands().size() == 2
        && isTimestamp(call.getType())
        && call.getOperands().stream().anyMatch(o -> SqlTypeUtil.isInterval(o.getType()));
  }

  private static boolean isScaled(RexCall call) {
    return (call.getKind() == SqlKind.TIMES || call.getKind() == SqlKind.DIVIDE)
        && call.getOperands().size() == 2
        && isDayTime(call.getType());
  }

  private static boolean isTimestamp(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.TIMESTAMP
        || type.getSqlTypeName() == SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE;
  }

  private static boolean isDayTime(RelDataType type) {
    return SqlTypeName.DAY_INTERVAL_TYPES.contains(type.getSqlTypeName());
  }

  private static final class Folder extends RexShuttle {
    private final RexBuilder rexBuilder;

    Folder(RexBuilder rexBuilder) {
      this.rexBuilder = rexBuilder;
    }

    @Override
    public RexNode visitCall(RexCall call) {
      RexNode visited = super.visitCall(call);
      if (!(visited instanceof RexCall known)) {
        return visited;
      }
      RexNode folded = movesATimestamp(known) ? moved(known) : isScaled(known) ? scaled(known) : null;
      return folded == null ? visited : folded;
    }

    /** An interval times or divided by a number, where that is a whole number of milliseconds. */
    private @Nullable RexNode scaled(RexCall call) {
      boolean intervalFirst = isDayTime(call.getOperands().get(0).getType());
      if (!(call.getOperands().get(intervalFirst ? 0 : 1) instanceof RexLiteral interval)
          || !(call.getOperands().get(intervalFirst ? 1 : 0) instanceof RexLiteral number)
          || !SqlTypeUtil.isExactNumeric(number.getType())) {
        return null;
      }

      BigDecimal length = interval.getValueAs(BigDecimal.class);
      BigDecimal by = number.getValueAs(BigDecimal.class);
      if (length == null || by == null || call.getKind() == SqlKind.DIVIDE && by.signum() == 0) {
        return null;
      }

      BigDecimal[] whole =
          call.getKind() == SqlKind.DIVIDE
              ? length.divideAndRemainder(by)
              : length.multiply(by).divideAndRemainder(BigDecimal.ONE);
      RexNode literal = rexBuilder.makeIntervalLiteral(whole[0], call.getType().getIntervalQualifier());
      return whole[1].signum() == 0 && literal.getType().equals(call.getType()) ? literal : null;
    }

    private @Nullable RexNode moved(RexCall sum) {
      boolean intervalFirst = SqlTypeUtil.isInterval(sum.getOperands().get(0).getType());
      if (!(sum.getOperands().get(intervalFirst ? 1 : 0) instanceof RexLiteral from)
          || !(sum.getOperands().get(intervalFirst ? 0 : 1) instanceof RexLiteral by)
          || !isTimestamp(from.getType())) {
        return null;
      }

      TimestampString start = from.getValueAs(TimestampString.class);
      BigDecimal count = by.getValueAs(BigDecimal.class);
      if (start == null || count == null) {
        return null;
      }

      try {
        BigDecimal amount = sum.getKind() == SqlKind.MINUS ? count.negate() : count;
        LocalDateTime at = LocalDateTime.parse(start.toString(), FORMAT);
        LocalDateTime to =
            isDayTime(by.getType())
                ? at.plusNanos(amount.movePointRight(6).longValueExact())
                : at.plusMonths(amount.longValueExact());
        // A year a literal cannot be written with is the executor's to answer for.
        return to.getYear() < 1 || to.getYear() > 9999 ? null : literal(to, sum.getType());
      } catch (ArithmeticException | DateTimeException tooFar) {
        return null;
      }
    }

    private RexNode literal(LocalDateTime at, RelDataType type) {
      TimestampString value = new TimestampString(at.format(FORMAT)).round(type.getPrecision());
      RexNode literal =
          type.getSqlTypeName() == SqlTypeName.TIMESTAMP
              ? rexBuilder.makeTimestampLiteral(value, type.getPrecision())
              : rexBuilder.makeTimestampWithLocalTimeZoneLiteral(value, type.getPrecision());
      return literal.getType().equals(type) ? literal : rexBuilder.makeAbstractCast(type, literal, false);
    }
  }
}
