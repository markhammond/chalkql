package chalk.planner.ir;

import chalk.planner.plan.RowComparisons;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql2rel.SqlRexContext;
import org.apache.calcite.sql2rel.SqlRexConvertlet;

/**
 * A comparison of two rows, {@code (ts, id) > (?, ?)}, in the form the rest of planning reads it
 * (F363, D390).
 *
 * <p>The validator lets a row compare with a row, and casts one to the other's type where their
 * values differ in type, so a converted comparison may hold {@code CAST(ROW(?, ?) AS …)}. An
 * ordering comparison is written here as {@link RowComparisons#make} writes one: two {@code ROW}
 * calls, each pair cast to a type both fit, which every later stage takes apart the same way
 * ({@link RowComparisons}). {@code (a, b) <> (x, y)} is written {@code a <> x OR b <> y}, the
 * inequality of any pair: that is the shape the entitlement pass recognises as a test of a column
 * it may only test (design 36), so a row's {@code <>} keeps what a value's has. Calcite already
 * writes {@code =} as {@code a = x AND b = y}.
 */
public final class RowComparisonConvertlet implements SqlRexConvertlet {

  public static final RowComparisonConvertlet INSTANCE = new RowComparisonConvertlet();

  private RowComparisonConvertlet() {}

  /** Whether this is an ordering comparison, or {@code <>}, of two rows of the same length. */
  public static boolean applies(SqlCall call) {
    if (!(call.getKind() == SqlKind.LESS_THAN
            || call.getKind() == SqlKind.LESS_THAN_OR_EQUAL
            || call.getKind() == SqlKind.GREATER_THAN
            || call.getKind() == SqlKind.GREATER_THAN_OR_EQUAL
            || call.getKind() == SqlKind.NOT_EQUALS)
        || call.operandCount() != 2) {
      return false;
    }
    int left = width(call.operand(0));
    return left > 0 && left == width(call.operand(1));
  }

  /**
   * How many values a row holds, or 0 if this is not one. The validator casts one row to the
   * other's type where their values differ in type, so a row may come wrapped in a cast.
   */
  private static int width(SqlNode node) {
    if (node.getKind() == SqlKind.CAST && ((SqlCall) node).operand(0).getKind() == SqlKind.ROW) {
      return width(((SqlCall) node).operand(0));
    }
    return node.getKind() == SqlKind.ROW ? ((SqlCall) node).operandCount() : 0;
  }

  /** A converted row's values, each in its field's type where the row was cast. */
  private static List<RexNode> values(RexBuilder rex, RexNode row) {
    if (row.getKind() == SqlKind.CAST
        && ((RexCall) row).getOperands().get(0).getKind() == SqlKind.ROW) {
      List<RexNode> inner = ((RexCall) ((RexCall) row).getOperands().get(0)).getOperands();
      List<RexNode> cast = new ArrayList<>();
      for (int i = 0; i < inner.size(); i++) {
        cast.add(rex.ensureType(row.getType().getFieldList().get(i).getType(), inner.get(i), true));
      }
      return cast;
    }
    return ((RexCall) row).getOperands();
  }

  @Override
  public RexNode convertCall(SqlRexContext cx, SqlCall call) {
    RexBuilder rex = cx.getRexBuilder();
    List<RexNode> left = values(rex, cx.convertExpression(call.operand(0)));
    List<RexNode> right = values(rex, cx.convertExpression(call.operand(1)));
    if (call.getKind() != SqlKind.NOT_EQUALS) {
      return RowComparisons.make(rex, call.getKind(), left, right);
    }
    List<RexNode> differs = new ArrayList<>();
    for (int i = 0; i < left.size(); i++) {
      RexNode l = left.get(i);
      RexNode r = right.get(i);
      RelDataType both = rex.getTypeFactory().leastRestrictive(List.of(l.getType(), r.getType()));
      if (both != null) {
        l = rex.ensureType(both, l, true);
        r = rex.ensureType(both, r, true);
      }
      differs.add(rex.makeCall(SqlStdOperatorTable.NOT_EQUALS, l, r));
    }
    return differs.size() == 1 ? differs.get(0) : rex.makeCall(SqlStdOperatorTable.OR, differs);
  }
}
