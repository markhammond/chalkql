package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.InvalidArgumentException;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.fun.SqlCase;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeFamily;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.implicit.TypeCoercionImpl;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Calcite's implicit casts, without those between bytes and text, and with one it leaves out: a {@code
 * TIMESTAMP} compared with a {@code TIMESTAMP WITH TIME ZONE}.
 *
 * <p>Calcite reads bytes as the text of their hexadecimal digits, so {@code CHAR_LENGTH(X'ABCDEF')} was 6
 * and {@code X'616263' = '616263'} was true. No database measured reads them so, and no two agree on
 * another text: a source sent the cast answered 3, 8 or 12 for the length of the same three bytes. A
 * statement that mixes the two is refused, naming the cast to write (D416).
 *
 * <p>Calcite casts a date compared with either kind of timestamp, and the two sides of an {@code =}, and
 * leaves {@code zoned > TIMESTAMP '2026-02-01 01:00:00'} and {@code zoned BETWEEN …} with two types (F428).
 * ChalkQL's executors compare one type, so the statement failed; a database compared them in its session's
 * time zone. The {@code TIMESTAMP} is now cast to the instant it is in UTC, as {@code =} casts it.
 */
public final class ChalkTypeCoercion extends TypeCoercionImpl {
  /** What a refusal says after naming what was mixed. */
  public static final String KEPT_APART =
      "Bytes and text are kept apart: write CAST(b AS VARCHAR) to read bytes as UTF-8 text, or"
          + " CAST(t AS VARBINARY) for a text's bytes";

  ChalkTypeCoercion(RelDataTypeFactory types, SqlValidator validator) {
    super(types, validator);
  }

  private static boolean mixes(@Nullable RelDataType a, @Nullable RelDataType b) {
    return a != null
        && b != null
        && (SqlTypeUtil.isBinary(a) && SqlTypeUtil.isCharacter(b)
            || SqlTypeUtil.isCharacter(a) && SqlTypeUtil.isBinary(b));
  }

  private static boolean isInstantAndWallClock(RelDataType left, RelDataType right) {
    return (UtcTimestamps.isInstant(left) && right.getSqlTypeName() == SqlTypeName.TIMESTAMP)
        || (left.getSqlTypeName() == SqlTypeName.TIMESTAMP && UtcTimestamps.isInstant(right));
  }

  @Override
  public @Nullable RelDataType implicitCast(RelDataType in, SqlTypeFamily expected) {
    RelDataType cast = super.implicitCast(in, expected);
    return mixes(in, cast) ? null : cast;
  }

  @Override
  public @Nullable RelDataType commonTypeForBinaryComparison(
      @Nullable RelDataType type1, @Nullable RelDataType type2) {
    if (type1 == null || type2 == null || mixes(type1, type2)) {
      return null;
    }
    if (!isInstantAndWallClock(type1, type2)) {
      return super.commonTypeForBinaryComparison(type1, type2);
    }
    return factory.createTypeWithNullability(
        factory.createSqlType(
            SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE,
            Math.max(type1.getPrecision(), type2.getPrecision())),
        type1.isNullable() || type2.isNullable());
  }

  @Override
  public @Nullable RelDataType getWiderTypeForTwo(
      @Nullable RelDataType type1, @Nullable RelDataType type2, boolean stringPromotion) {
    return mixes(type1, type2) ? null : super.getWiderTypeForTwo(type1, type2, stringPromotion);
  }

  /**
   * {@code refusal} of a {@code CASE}, as a {@code COALESCE} is written, of an {@code IN} list or of a
   * library's {@code CONCAT}, said as a mix of bytes and text where it is one: Calcite's own message names neither the types nor a
   * way across. The types are those the validator had when it refused.
   */
  static CalciteContextException explained(
      SqlValidator validator, SqlNode call, CalciteContextException refusal) {
    List<SqlNode> values = new ArrayList<>();
    String what;
    if (call instanceof SqlCase choice) {
      what = "The values of a CASE or COALESCE";
      values.addAll(choice.getThenOperands().getList());
      values.add(choice.getElseOperand());
    } else if ((call.getKind() == SqlKind.IN || call.getKind() == SqlKind.NOT_IN)
        && ((SqlCall) call).operand(1) instanceof SqlNodeList list) {
      what = "The values of an IN";
      values.add(((SqlCall) call).operand(0));
      values.addAll(list.getList());
    } else if (call instanceof SqlCall concat && concat.getOperator().getName().equals("CONCAT")) {
      what = "The arguments of CONCAT";
      values.addAll(concat.getOperandList());
    } else {
      return refusal;
    }
    if (String.valueOf(refusal.getMessage()).contains(KEPT_APART)) {
      return refusal;
    }

    RelDataType bytes = null;
    RelDataType text = null;
    for (SqlNode value : values) {
      RelDataType type = value == null ? null : validator.getValidatedNodeTypeIfKnown(value);
      if (type != null && SqlTypeUtil.isBinary(type)) {
        bytes = type;
      } else if (type != null && SqlTypeUtil.isCharacter(type)) {
        text = type;
      }
    }
    if (bytes == null || text == null) {
      return refusal;
    }
    String message = what + " are of types " + bytes + " and " + text + ". " + KEPT_APART;
    SqlParserPos at = call.getParserPosition();
    return new CalciteContextException(
        message,
        new InvalidArgumentException(ErrorCode.SQL_VALIDATION, message),
        at.getLineNum(),
        at.getColumnNum(),
        at.getEndLineNum(),
        at.getEndColumnNum());
  }
}
