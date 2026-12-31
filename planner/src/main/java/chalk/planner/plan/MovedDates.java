package chalk.planner.plan;

import java.util.function.Function;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIntervalLiteral;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The type of a date or a time moved by an interval, where that is not the type it moved from, which is
 * the one Calcite always gives.
 *
 * <p>A {@code DATE} moved by hours, minutes or seconds is a {@code TIMESTAMP}, as it is in PostgreSQL,
 * MySQL and DuckDB: as a {@code DATE} it lost them. Moved by days, months or years it is still a {@code
 * DATE}. And a value with fewer digits of a second than the interval is written with takes the
 * interval's: {@code TIMESTAMP '2026-01-03 10:00:00' + INTERVAL '0.5' SECOND} keeps its half second.
 */
public final class MovedDates {
  private MovedDates() {}

  /** The most digits of a second an interval has. */
  private static final int INTERVAL_DIGITS = 6;

  /**
   * The type of {@code node}, or null where it is no such sum or its type is right already.
   *
   * @param derived the type Calcite gives it
   */
  static @Nullable RelDataType typeOf(
      SqlNode node, RelDataType derived, Function<SqlNode, RelDataType> types, RelDataTypeFactory factory) {
    if (node.getKind() == SqlKind.TIMESTAMP_ADD) {
      RelDataType type = typeOfAdded((SqlCall) node, derived, factory);
      return type == null ? null : factory.createTypeWithNullability(type, derived.isNullable());
    }
    if (node.getKind() != SqlKind.PLUS && node.getKind() != SqlKind.MINUS
        || !(node instanceof SqlCall sum)
        || sum.operandCount() != 2
        || !SqlTypeUtil.isDatetime(derived)) {
      return null;
    }
    SqlNode interval = sum.operand(1);
    SqlNode from = sum.operand(0);
    if (SqlTypeUtil.isInterval(types.apply(from))) {
      interval = from;
      from = sum.operand(1);
    }
    RelDataType type = typeOf(types.apply(from), types.apply(interval), interval, factory);
    return type == null ? null : factory.createTypeWithNullability(type, derived.isNullable());
  }

  /**
   * {@code TIMESTAMPADD(MILLISECOND, n, d)} and {@code MICROSECOND}, over a {@code DATE}. Calcite makes a
   * {@code TIMESTAMP} of one moved by any greater unit of a time itself.
   */
  public static @Nullable RelDataType typeOfAdded(SqlCall call, RelDataType made, RelDataTypeFactory factory) {
    if (made.getSqlTypeName() != SqlTypeName.DATE
        || !(call.operand(0) instanceof SqlIntervalQualifier unit)
        || unit.timeFrameName != null) {
      return null;
    }
    return switch (unit.getUnit()) {
      case MILLISECOND -> factory.createSqlType(SqlTypeName.TIMESTAMP, 3);
      case MICROSECOND -> factory.createSqlType(SqlTypeName.TIMESTAMP, 6);
      case NANOSECOND -> factory.createSqlType(SqlTypeName.TIMESTAMP, 9);
      default -> null;
    };
  }

  /** The same, of a value of type {@code from} moved by {@code interval}, of type {@code by}. */
  public static @Nullable RelDataType typeOf(
      RelDataType from, RelDataType by, SqlNode interval, RelDataTypeFactory factory) {
    if (!SqlTypeName.DAY_INTERVAL_TYPES.contains(by.getSqlTypeName())) {
      return null;
    }
    return switch (from.getSqlTypeName()) {
      case DATE ->
          by.getSqlTypeName() == SqlTypeName.INTERVAL_DAY
              ? null
              : factory.createSqlType(SqlTypeName.TIMESTAMP, digits(by, interval));
      case TIME, TIMESTAMP, TIMESTAMP_WITH_LOCAL_TIME_ZONE -> {
        int digits = written(interval);
        yield digits > from.getPrecision() ? factory.createSqlType(from.getSqlTypeName(), digits) : null;
      }
      default -> null;
    };
  }

  /** The digits of a second {@code interval} may have: a column's or a parameter's, all of them. */
  private static int digits(RelDataType by, SqlNode interval) {
    return switch (by.getSqlTypeName()) {
      case INTERVAL_SECOND, INTERVAL_MINUTE_SECOND, INTERVAL_HOUR_SECOND, INTERVAL_DAY_SECOND ->
          interval instanceof SqlIntervalLiteral ? written(interval) : INTERVAL_DIGITS;
      default -> 0;
    };
  }

  /** The most digits of a second written in any interval of {@code node}, without the zeros at their end. */
  private static int written(SqlNode node) {
    int[] most = {0};
    node.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlLiteral literal) {
            if (literal instanceof SqlIntervalLiteral
                && literal.getValue() instanceof SqlIntervalLiteral.IntervalValue value) {
              String text = value.getIntervalLiteral();
              int point = text.indexOf('.');
              if (point >= 0) {
                int digits = text.substring(point + 1).replaceAll("0+$", "").length();
                most[0] = Math.max(most[0], Math.min(digits, INTERVAL_DIGITS));
              }
            }
            return null;
          }
        });
    return most[0];
  }
}
