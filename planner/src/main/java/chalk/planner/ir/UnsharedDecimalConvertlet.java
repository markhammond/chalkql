package chalk.planner.ir;

import chalk.planner.plan.RowComparisons;
import chalk.planner.types.DecimalsApart;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql2rel.SqlRexContext;
import org.apache.calcite.sql2rel.SqlRexConvertlet;
import org.apache.calcite.sql2rel.StandardConvertletTable;

/**
 * {@code =} and {@code <>} of two DECIMALs that share no type, each side as it is (F511). Calcite's own
 * conversion casts the two to the least restrictive type, which it does for no other comparison, and that
 * type rounds one of them: see {@link DecimalsApart}. So are two rows with such a pair in them. Every
 * other pair is converted as it was.
 */
final class UnsharedDecimalConvertlet implements SqlRexConvertlet {
  static final UnsharedDecimalConvertlet INSTANCE = new UnsharedDecimalConvertlet();

  private UnsharedDecimalConvertlet() {}

  static boolean applies(SqlCall call) {
    return (call.getKind() == SqlKind.EQUALS || call.getKind() == SqlKind.NOT_EQUALS)
        && call.operandCount() == 2;
  }

  @Override
  public RexNode convertCall(SqlRexContext cx, SqlCall call) {
    RelDataType left = cx.getValidator().getValidatedNodeType(call.operand(0));
    RelDataType right = cx.getValidator().getValidatedNodeType(call.operand(1));
    if (DecimalsApart.apart(left, right)) {
      return cx.getRexBuilder()
          .makeCall(
              call.getOperator(),
              cx.convertExpression(call.operand(0)),
              cx.convertExpression(call.operand(1)));
    }
    return rowsApart(call, left, right)
        ? equal(cx, call)
        : StandardConvertletTable.INSTANCE.get(call).convertCall(cx, call);
  }

  /** Whether these are two rows written out, compared by {@code =}, with such a pair in them. */
  private static boolean rowsApart(SqlCall call, RelDataType left, RelDataType right) {
    if (call.getKind() != SqlKind.EQUALS
        || call.operand(0).getKind() != SqlKind.ROW
        || call.operand(1).getKind() != SqlKind.ROW
        || left.getFieldCount() != right.getFieldCount()) {
      return false;
    }
    for (int i = 0; i < left.getFieldCount(); i++) {
      if (DecimalsApart.apart(
          left.getFieldList().get(i).getType(), right.getFieldList().get(i).getType())) {
        return true;
      }
    }
    return false;
  }

  /** The equality of each pair of values, as Calcite writes the equality of two rows. */
  private static RexNode equal(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    List<RexNode> left = ((RexCall) cx.convertExpression(call.operand(0))).getOperands();
    List<RexNode> right = ((RexCall) cx.convertExpression(call.operand(1))).getOperands();
    List<RexNode> pairs = new ArrayList<>();
    for (int i = 0; i < left.size(); i++) {
      pairs.add(RowComparisons.make(rex, SqlKind.EQUALS, List.of(left.get(i)), List.of(right.get(i))));
    }
    return RexUtil.composeConjunction(rex, pairs);
  }
}
