package chalk.planner.plan;

import java.math.BigDecimal;
import java.time.DateTimeException;
import java.time.LocalDate;
import java.time.LocalDateTime;
import java.time.LocalTime;
import java.time.format.DateTimeFormatter;
import java.time.format.DateTimeFormatterBuilder;
import java.time.temporal.ChronoField;
import org.apache.calcite.avatica.util.TimeUnitRange;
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
import org.apache.calcite.util.DateString;
import org.apache.calcite.util.TimeString;
import org.apache.calcite.util.TimestampString;
import org.apache.calcite.util.Util;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Interval arithmetic over constants, folded to the digit the executor gives over a column.
 *
 * <p>Calcite evaluates a timestamp and a day-time interval as whole milliseconds. {@code TIMESTAMP
 * '2026-01-31 23:59:59.123456' + INTERVAL '1' DAY} folded to a value ending in .123, and {@code
 * TIMESTAMPADD(MICROSECOND, 5, ts)}, which is written with five milliseconds divided by a thousand,
 * added nothing. A time of day is the same: {@code CAST(TIMESTAMP '… 23:59:59.123456' AS TIME(6))} gave
 * 23:59:59.123. A constant timestamp or time with an interval beside it is folded here, and so is the time
 * of day of a constant timestamp. What is left that could lose a digit is left for the executor.
 *
 * <p>So is a day of the week. Calcite counts from 1 for a Sunday in {@code EXTRACT(DOW FROM d)}, where the
 * executor, PostgreSQL and DuckDB count from 0.
 */
final class ChalkDatetimes {
  private ChalkDatetimes() {}

  private static final DateTimeFormatter FORMAT =
      new DateTimeFormatterBuilder()
          .appendPattern("uuuu-MM-dd HH:mm:ss")
          .appendFraction(ChronoField.NANO_OF_SECOND, 0, 9, true)
          .toFormatter(java.util.Locale.ROOT);

  private static final DateTimeFormatter TIME_FORMAT =
      new DateTimeFormatterBuilder()
          .appendPattern("HH:mm:ss")
          .appendFraction(ChronoField.NANO_OF_SECOND, 0, 9, true)
          .toFormatter(java.util.Locale.ROOT);

  /** Whether {@code value} is a time or a timestamp with a digit past the milliseconds. */
  static boolean isFine(@Nullable Object value) {
    return (value instanceof TimeString || value instanceof TimestampString) && digits(value) > 3;
  }

  /** How many digits of a second a time or a timestamp has. */
  static int digits(Object value) {
    String written = value.toString(); // It has no trailing zeros.
    int point = written.indexOf('.');
    return point < 0 ? 0 : written.length() - point - 1;
  }

  /**
   * {@code expression} with each constant timestamp or time moved by the constant intervals beside it, and
   * each constant timestamp cast to a time of day as one.
   */
  static RexNode fold(RexBuilder rexBuilder, RexNode expression) {
    return expression.accept(new Folder(rexBuilder));
  }

  /**
   * Whether {@code expression} still does arithmetic that whole milliseconds may be too coarse for, or reads
   * a day of the week.
   */
  static boolean losesDigits(RexNode expression) {
    try {
      expression.accept(
          new RexVisitorImpl<Void>(true) {
            @Override
            public Void visitCall(RexCall call) {
              if (movesATimestamp(call)
                  || isScaled(call)
                  || isDayOfWeek(call)
                  || readsFineDigits(call)) {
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

  /** Whether {@code call} is of a constant finer than a millisecond and its value depends on those digits. */
  private static boolean readsFineDigits(RexCall call) {
    if (call.getOperands().stream().noneMatch(ChalkDatetimes::isFineLiteral)) {
      return false;
    }
    return switch (call.getKind()) {
      case PLUS, MINUS, CEIL -> true;
      case CAST -> call.getType().getSqlTypeName() == SqlTypeName.TIME || SqlTypeUtil.isCharacter(call.getType());
      case EXTRACT, FLOOR -> call.getOperands().stream().anyMatch(ChalkDatetimes::isFineUnit);
      default -> false;
    };
  }

  private static boolean isFineLiteral(RexNode node) {
    // Not getValue, which gives a calendar, in whole milliseconds.
    return node instanceof RexLiteral literal && isFine(literal.getValueAs(Comparable.class));
  }

  private static boolean isFineUnit(RexNode node) {
    return node instanceof RexLiteral unit
        && (unit.getValue() == TimeUnitRange.MICROSECOND || unit.getValue() == TimeUnitRange.NANOSECOND);
  }

  private static boolean isDayOfWeek(RexCall call) {
    return call.getKind() == SqlKind.EXTRACT
        && call.getOperands().get(0) instanceof RexLiteral unit
        && unit.getValue() == TimeUnitRange.DOW;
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
      RexNode folded =
          movesATimestamp(known)
              ? moved(known)
              : isScaled(known)
                  ? scaled(known)
                  : isDayOfWeek(known) ? dayOfWeek(known) : readsFineDigits(known) ? timeOfDay(known) : null;
      return folded == null ? visited : folded;
    }

    /** The day of the week of a constant, 0 for a Sunday. An instant's is read in UTC, by the executor. */
    private @Nullable RexNode dayOfWeek(RexCall call) {
      if (!(call.getOperands().get(1) instanceof RexLiteral of)) {
        return null;
      }
      Object day =
          switch (of.getType().getSqlTypeName()) {
            case DATE -> of.getValueAs(DateString.class);
            case TIMESTAMP -> of.getValueAs(TimestampString.class);
            default -> null;
          };
      return day == null
          ? null
          : rexBuilder.makeLiteral(
              BigDecimal.valueOf(LocalDate.parse(day.toString().substring(0, 10)).getDayOfWeek().getValue() % 7),
              call.getType());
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

    /** A constant time plus or minus a constant interval, round midnight, or the time of a constant timestamp. */
    private @Nullable RexNode timeOfDay(RexCall call) {
      if (call.getType().getSqlTypeName() != SqlTypeName.TIME) {
        return null;
      }
      if (call.getKind() == SqlKind.CAST) {
        // An instant's is read in UTC, which is the executor's to do.
        TimestampString at =
            call.getOperands().get(0).getType().getSqlTypeName() == SqlTypeName.TIMESTAMP
                ? ((RexLiteral) call.getOperands().get(0)).getValueAs(TimestampString.class)
                : null;
        return at == null ? null : literal(LocalDateTime.parse(at.toString(), FORMAT).toLocalTime(), call.getType());
      }

      int interval = SqlTypeUtil.isInterval(call.getOperands().get(0).getType()) ? 0 : 1;
      if (!isDayTime(call.getOperands().get(interval).getType())
          || !(call.getOperands().get(interval) instanceof RexLiteral by)
          || !(call.getOperands().get(1 - interval) instanceof RexLiteral from)) {
        return null;
      }
      TimeString start = from.getValueAs(TimeString.class);
      BigDecimal count = by.getValueAs(BigDecimal.class);
      if (start == null || count == null) {
        return null;
      }
      try {
        BigDecimal amount = call.getKind() == SqlKind.MINUS ? count.negate() : count;
        LocalTime to =
            LocalTime.parse(start.toString(), TIME_FORMAT).plusNanos(amount.movePointRight(6).longValueExact());
        return literal(to, call.getType());
      } catch (ArithmeticException tooFar) {
        return null;
      }
    }

    private RexNode literal(LocalTime at, RelDataType type) {
      RexNode literal =
          rexBuilder.makeTimeLiteral(
              new TimeString(at.format(TIME_FORMAT)).round(type.getPrecision()), type.getPrecision());
      return literal.getType().equals(type) ? literal : rexBuilder.makeAbstractCast(type, literal, false);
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
        // A year a literal cannot be written with is the executor's to answer for, and so is part of a
        // second that the sum's type has no digits for, which the executor keeps.
        return to.getYear() < 1
                || to.getYear() > 9999
                || digits(new TimestampString(to.format(FORMAT))) > sum.getType().getPrecision()
            ? null
            : literal(to, sum.getType());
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
