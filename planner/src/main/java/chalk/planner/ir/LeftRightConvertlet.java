package chalk.planner.ir;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.plan.ChalkOperatorTable;
import chalk.planner.plan.TextCut;
import java.math.BigDecimal;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql2rel.SqlRexContext;
import org.apache.calcite.sql2rel.SqlRexConvertlet;

/**
 * {@code LEFT(text, n)} and {@code RIGHT(text, n)} as what they stand for (D414). Where {@code n} is a
 * literal, each is a {@link TextCut}, which a policy may use in a mask and a database is sent. Where it
 * is a column or a parameter, each is a {@code SUBSTRING} of that length.
 *
 * <p>A negative {@code n} is refused, here or, where it is not known yet, by {@code SUBSTRING} as the
 * statement runs. PostgreSQL and DuckDB leave that many characters out, MySQL gives an empty text, and
 * SQL Server refuses it.
 *
 * <p>A binary value is cut the same way, by bytes, as MySQL and Calcite cut one.
 */
final class LeftRightConvertlet implements SqlRexConvertlet {
  static final LeftRightConvertlet INSTANCE = new LeftRightConvertlet();

  private LeftRightConvertlet() {}

  @Override
  public RexNode convertCall(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    RelDataType type = cx.getValidator().getValidatedNodeType(call);
    boolean left = call.getOperator() == ChalkOperatorTable.LEFT;
    RexNode text = cx.convertExpression(call.operand(0));
    RexNode count = cx.convertExpression(call.operand(1));
    if (RexLiteral.isNullLiteral(text) || RexLiteral.isNullLiteral(count)) {
      return rex.makeNullLiteral(type);
    }

    BigDecimal written = literal(count);
    if (written != null) {
      if (written.signum() < 0) {
        throw new UnsupportedFeatureException(
            ErrorCode.UNSUPPORTED_SQL,
            call.getOperator().getName() + " of " + written.toPlainString() + " characters",
            "Databases disagree on what a negative length means. Write how many characters to keep.");
      }
      // More than a text can hold is the whole of it.
      int length = written.min(BigDecimal.valueOf(Integer.MAX_VALUE)).intValue();
      return left
          ? TextCut.make(rex, type, text, length)
          : TextCut.makeLast(rex, type, text, length);
    }

    RelDataTypeFactory types = rex.getTypeFactory();
    RexNode length =
        rex.ensureType(
            types.createTypeWithNullability(
                types.createSqlType(SqlTypeName.INTEGER), count.getType().isNullable()),
            count,
            false);
    RexNode first = rex.makeExactLiteral(BigDecimal.ONE);
    return rex.makeCall(
        type,
        SqlStdOperatorTable.SUBSTRING,
        List.of(text, left ? first : startOfLast(rex, text, length, first), length));
  }

  /**
   * Where the last {@code length} characters start: the first character where there are no more. A
   * source that runs {@code SUBSTRING} is so never sent a start before it, which SQLite would count
   * from the end.
   */
  private static RexNode startOfLast(RexBuilder rex, RexNode text, RexNode length, RexNode first) {
    RexNode characters = rex.makeCall(TextCut.lengthOf(text.getType()), text);
    return rex.makeCall(
        SqlStdOperatorTable.CASE,
        rex.makeCall(SqlStdOperatorTable.GREATER_THAN, characters, length),
        rex.makeCall(
            SqlStdOperatorTable.PLUS,
            rex.makeCall(SqlStdOperatorTable.MINUS, characters, length),
            first),
        first);
  }

  /** The number {@code count} is written as, with its sign, or null where it is not a literal. */
  private static @org.checkerframework.checker.nullness.qual.Nullable BigDecimal literal(RexNode count) {
    if (count instanceof RexLiteral literal) {
      return literal.getValueAs(BigDecimal.class);
    }
    return count.getKind() == SqlKind.MINUS_PREFIX
            && ((RexCall) count).getOperands().get(0) instanceof RexLiteral literal
        ? literal.getValueAs(BigDecimal.class).negate()
        : null;
  }
}
