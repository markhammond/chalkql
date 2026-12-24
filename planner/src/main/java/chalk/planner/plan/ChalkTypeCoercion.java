package chalk.planner.plan;

import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.sql.type.SqlTypeFamily;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.implicit.TypeCoercionImpl;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Calcite's implicit casts, without those between bytes and text. Calcite reads bytes as the text of
 * their hexadecimal digits, so {@code CHAR_LENGTH(X'ABCDEF')} was 6 and {@code X'616263' = '616263'}
 * was true. No database measured reads them so, and no two agree on another text: a source sent the
 * cast answered 3, 8 or 12 for the length of the same three bytes. A statement that mixes the two is
 * refused, naming both types.
 */
final class ChalkTypeCoercion extends TypeCoercionImpl {
  ChalkTypeCoercion(RelDataTypeFactory types, SqlValidator validator) {
    super(types, validator);
  }

  private static boolean mixes(@Nullable RelDataType a, @Nullable RelDataType b) {
    return a != null
        && b != null
        && (SqlTypeUtil.isBinary(a) && SqlTypeUtil.isCharacter(b)
            || SqlTypeUtil.isCharacter(a) && SqlTypeUtil.isBinary(b));
  }

  @Override
  public @Nullable RelDataType implicitCast(RelDataType in, SqlTypeFamily expected) {
    RelDataType cast = super.implicitCast(in, expected);
    return mixes(in, cast) ? null : cast;
  }

  @Override
  public @Nullable RelDataType commonTypeForBinaryComparison(
      @Nullable RelDataType type1, @Nullable RelDataType type2) {
    return mixes(type1, type2) ? null : super.commonTypeForBinaryComparison(type1, type2);
  }

  @Override
  public @Nullable RelDataType getWiderTypeForTwo(
      @Nullable RelDataType type1, @Nullable RelDataType type2, boolean stringPromotion) {
    return mixes(type1, type2) ? null : super.getWiderTypeForTwo(type1, type2, stringPromotion);
  }
}
