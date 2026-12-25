package chalk.planner.ir;

import chalk.planner.plan.TextCut;
import java.util.Set;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlBasicTypeNameSpec;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql2rel.SqlRexContext;
import org.apache.calcite.sql2rel.SqlRexConvertlet;
import org.apache.calcite.sql2rel.StandardConvertletTable;

/**
 * A cast to text of a stated length, {@code CAST(x AS VARCHAR(n))} or {@code CHAR(n)}, which keeps
 * the first {@code n} characters (F465): the cast without its length, and a {@link TextCut} of it.
 *
 * <p>Chalk's text has no length, so a cast's was dropped, and a column kept what a constant lost.
 * Only a length the statement writes cuts. The planner writes casts of its own to types that have
 * one, such as a parameter to the {@code VARCHAR(1)} of the {@code SUBSTRING(x, 1, 1)} it is compared
 * with, and those must not change a value: {@code 'ab'} would become {@code 'a'} and match. So the
 * cut is made here, where a written cast is converted, and not where any cast reaches the plan.
 * {@code CHAR(n)} is cut the same way and a column's is not padded. {@code VARBINARY(n)} and {@code
 * BINARY(n)} keep the first {@code n} bytes of a binary value.
 */
final class CastToLengthConvertlet implements SqlRexConvertlet {
  static final CastToLengthConvertlet INSTANCE = new CastToLengthConvertlet();

  private static final Set<String> LENGTHS = Set.of("VARCHAR", "CHAR", "VARBINARY", "BINARY");

  private CastToLengthConvertlet() {}

  /** Whether {@code call} is a cast the statement writes to a text or a binary type with a length. */
  static boolean applies(SqlCall call) {
    return (call.getKind() == SqlKind.CAST || call.getKind() == SqlKind.SAFE_CAST)
        && lengthOf(call) >= 0;
  }

  /** The length written, or -1. A cast the planner adds has no position in the statement. */
  private static int lengthOf(SqlCall call) {
    for (SqlNode operand : call.getOperandList()) {
      if (operand instanceof SqlDataTypeSpec spec) {
        return spec.getParserPosition().getLineNum() > 0
                && spec.getTypeNameSpec() instanceof SqlBasicTypeNameSpec name
                && LENGTHS.contains(name.getTypeName().getSimple())
            ? name.getPrecision()
            : -1;
      }
    }
    return -1;
  }

  @Override
  public RexNode convertCall(SqlRexContext cx, SqlCall call) {
    RexNode cast = StandardConvertletTable.INSTANCE.get(call).convertCall(cx, call);
    int length = lengthOf(call);
    RexBuilder rex = cx.getRexBuilder();

    // A constant that fits is already a literal of the type. One that doesn't is still a cast here,
    // and is cut when constants are folded.
    if (cast instanceof RexLiteral) {
      return cast;
    }

    // A value already of the type, such as the parameter of CAST(? AS VARCHAR(2)), comes back uncast
    // and may still be longer.
    boolean converted = cast.getKind() == SqlKind.CAST || cast.getKind() == SqlKind.SAFE_CAST;
    RexNode value = converted ? ((RexCall) cast).getOperands().get(0) : cast;
    if (SqlTypeUtil.isBinary(cast.getType())) {
      // Bytes, or a text's UTF-8, are cut to n bytes. No other type is cast to bytes.
      if (!SqlTypeUtil.isBinary(value.getType()) && !SqlTypeUtil.isCharacter(value.getType())) {
        return cast;
      }
      RexNode bytes =
          SqlTypeUtil.isBinary(value.getType())
              ? value
              : asBytes(rex, value, cast.getKind() == SqlKind.SAFE_CAST);
      return TextCut.make(rex, cast.getType(), bytes, length);
    }
    RexNode text = SqlTypeUtil.isCharacter(value.getType()) ? value : asText(rex, (RexCall) cast);
    return TextCut.make(rex, cast.getType(), text, length);
  }

  /** A text cast to as many bytes as it has. */
  static RexNode asBytes(RexBuilder rex, RexNode text, boolean safe) {
    RelDataTypeFactory types = rex.getTypeFactory();
    return rex.makeAbstractCast(
        types.createTypeWithNullability(types.createSqlType(SqlTypeName.VARBINARY), text.getType().isNullable()),
        text,
        safe);
  }

  /** The same cast, to text of any length. */
  private static RexNode asText(RexBuilder rex, RexCall cast) {
    RelDataTypeFactory types = rex.getTypeFactory();
    RelDataType text =
        types.createTypeWithNullability(
            types.createSqlType(SqlTypeName.VARCHAR), cast.getType().isNullable());
    return cast.getOperands().size() > 1 && cast.getOperands().get(1) instanceof RexLiteral format
        ? rex.makeAbstractCast(text, cast.getOperands().get(0), cast.getKind() == SqlKind.SAFE_CAST, format)
        : rex.makeAbstractCast(text, cast.getOperands().get(0), cast.getKind() == SqlKind.SAFE_CAST);
  }
}
