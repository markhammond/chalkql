package chalk.planner.plan;

import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.implicit.TypeCoercionImpl;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Calcite's implicit casts, and the one it leaves out: a {@code TIMESTAMP} compared with a {@code
 * TIMESTAMP WITH TIME ZONE} (F428).
 *
 * <p>Calcite casts a date compared with either, and the two sides of an {@code =}, and leaves {@code
 * zoned > TIMESTAMP '2026-02-01 01:00:00'} and {@code zoned BETWEEN …} with two types. ChalkQL's
 * executors compare one type, so the statement failed; a database compared them in its session's time
 * zone. The {@code TIMESTAMP} is now cast to the instant it is in UTC, as {@code =} casts it.
 */
final class ChalkTypeCoercion extends TypeCoercionImpl {
  ChalkTypeCoercion(RelDataTypeFactory types, SqlValidator validator) {
    super(types, validator);
  }

  @Override
  public @Nullable RelDataType commonTypeForBinaryComparison(
      @Nullable RelDataType left, @Nullable RelDataType right) {
    if (left == null || right == null || !isInstantAndWallClock(left, right)) {
      return super.commonTypeForBinaryComparison(left, right);
    }
    return factory.createTypeWithNullability(
        factory.createSqlType(
            SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE,
            Math.max(left.getPrecision(), right.getPrecision())),
        left.isNullable() || right.isNullable());
  }

  private static boolean isInstantAndWallClock(RelDataType left, RelDataType right) {
    return (UtcTimestamps.isInstant(left) && right.getSqlTypeName() == SqlTypeName.TIMESTAMP)
        || (left.getSqlTypeName() == SqlTypeName.TIMESTAMP && UtcTimestamps.isInstant(right));
  }
}
