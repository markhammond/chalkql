package chalk.planner.plan;

import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeUtil;

/**
 * Calcite's {@link RexBuilder}, which keeps a cast of a double or a float literal to an exact type as
 * a cast (F352, D388).
 *
 * <p>Calcite holds such a literal as the shortest digits that read back as the double, not the
 * double's value, and replaces a cast of it with a literal of those digits wherever they fit the
 * type: {@code CAST(0.3E0 AS DECIMAL(20, 18))} became {@code 0.300000000000000000}, where the double
 * is 0.29999999999999998889… and a column holding it casts to {@code 0.299999999999999989}. Kept, the
 * cast is folded by {@link ChalkRounding} from the double's exact value, rounded as Chalk rounds into
 * the type, so a constant casts as a column does.
 */
public final class ChalkRexBuilder extends RexBuilder {
  public ChalkRexBuilder(RelDataTypeFactory typeFactory) {
    super(typeFactory);
  }

  @Override
  public RexNode makeCast(
      SqlParserPos pos,
      RelDataType type,
      RexNode exp,
      boolean matchNullability,
      boolean safe,
      RexLiteral format) {
    if (exp instanceof RexLiteral literal
        && !literal.isNull()
        && SqlTypeUtil.isApproximateNumeric(literal.getType())
        && SqlTypeUtil.isExactNumeric(type)) {
      return makeAbstractCast(pos, type, exp, safe, format);
    }
    return super.makeCast(pos, type, exp, matchNullability, safe, format);
  }
}
