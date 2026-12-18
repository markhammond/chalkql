package chalk.planner.plan.rules;

import chalk.planner.plan.RowComparisons;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;

/**
 * A comparison of rows whose first values a filter already pins, written without them (F363, D390):
 * {@code tenant_id = 5 AND (tenant_id, id) > (5, ?)} is {@code tenant_id = 5 AND id > ?}.
 *
 * <p>Where the filter's equality pins a row's first value to what the row is compared with, that
 * pair is equal in every row the filter keeps, and the next pair decides. Calcite reduces the
 * comparisons of values a row stands for this way, but not a row comparison, and a database needs
 * it: PostgreSQL 16 seeks an index on {@code (tenant_id, id)} from {@code tenant_id = ?} where both
 * are written, and reads the whole tenant (measured 2026-12-18: 732 buffers against 4). A pinned
 * value is a literal, or the very same parameter, as the row is compared with; another parameter
 * may hold another value. A named parameter written twice is one parameter (F365), so {@code
 * tenant_id = @t AND (tenant_id, id) > (@t, @last)} drops its pair; a positional {@code ?} written
 * twice is two, and its pin is best written outside the row, {@code tenant_id = ? AND (placed_at,
 * id) > (?, ?)}, which PostgreSQL seeks an index on {@code (tenant_id, placed_at, id)} to
 * directly. Rows pinned in every pair are equal: {@code >}
 * and {@code <} hold for none of them, {@code >=} and {@code <=} for all.
 */
public final class PinnedRowComparisonRule extends RelRule<ChalkRuleConfig> {

  public static final PinnedRowComparisonRule INSTANCE =
      new PinnedRowComparisonRule(
          ChalkRuleConfig.of(
              "PinnedRowComparisonRule",
              b -> b.operand(Filter.class).anyInputs(),
              PinnedRowComparisonRule::new));

  private PinnedRowComparisonRule(ChalkRuleConfig config) {
    super(config);
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    Filter filter = call.rel(0);
    List<RexNode> conjuncts = RelOptUtil.conjunctions(filter.getCondition());
    if (conjuncts.stream().noneMatch(RowComparisons::is)) {
      return;
    }
    Map<RexNode, RexNode> pins = new HashMap<>();
    for (RexNode conjunct : conjuncts) {
      if (conjunct.getKind() == SqlKind.EQUALS) {
        List<RexNode> operands = ((RexCall) conjunct).getOperands();
        RexNode left = RexUtil.removeCast(operands.get(0));
        RexNode right = RexUtil.removeCast(operands.get(1));
        if (value(right)) {
          pins.put(left, right);
        } else if (value(left)) {
          pins.put(right, left);
        }
      }
    }
    if (pins.isEmpty()) {
      return;
    }

    RexBuilder rex = filter.getCluster().getRexBuilder();
    List<RexNode> written = new ArrayList<>(conjuncts.size());
    boolean changed = false;
    for (RexNode conjunct : conjuncts) {
      if (!RowComparisons.is(conjunct)) {
        written.add(conjunct);
        continue;
      }
      RexCall rows = (RexCall) conjunct;
      List<RexNode> left = RowComparisons.left(rows);
      List<RexNode> right = RowComparisons.right(rows);
      int pinned = 0;
      while (pinned < left.size()
          && same(pins.get(RexUtil.removeCast(left.get(pinned))), right.get(pinned))) {
        pinned++;
      }
      if (pinned == 0) {
        written.add(conjunct);
        continue;
      }
      changed = true;
      if (pinned == left.size()) {
        boolean inclusive =
            rows.getKind() == SqlKind.GREATER_THAN_OR_EQUAL
                || rows.getKind() == SqlKind.LESS_THAN_OR_EQUAL;
        written.add(rex.makeLiteral(inclusive));
      } else {
        written.add(
            RowComparisons.make(
                rex,
                rows.getKind(),
                left.subList(pinned, left.size()),
                right.subList(pinned, right.size())));
      }
    }
    if (changed) {
      call.transformTo(
          filter.copy(filter.getTraitSet(), filter.getInput(), RexUtil.composeConjunction(rex, written)));
    }
  }

  /** A value a pin may hold: a literal that is not NULL, or a parameter. */
  private static boolean value(RexNode node) {
    return (node instanceof RexLiteral literal && !literal.isNull())
        || node instanceof RexDynamicParam;
  }

  /** Whether the pinned value is the one the row is compared with. */
  private static boolean same(RexNode pinned, RexNode compared) {
    if (pinned == null) {
      return false;
    }
    RexNode other = RexUtil.removeCast(compared);
    if (pinned instanceof RexDynamicParam a && other instanceof RexDynamicParam b) {
      return a.equals(b) || (a.getIndex() == b.getIndex() && a.getClass() == b.getClass()
          && !(a instanceof chalk.planner.entitlement.BoundParam));
    }
    if (pinned instanceof RexLiteral a && other instanceof RexLiteral b) {
      Comparable<?> x = a.getValueAs(Comparable.class);
      Comparable<?> y = b.getValueAs(Comparable.class);
      if (x instanceof BigDecimal p && y instanceof BigDecimal q) {
        return p.compareTo(q) == 0;
      }
      return x != null && x.equals(y);
    }
    return false;
  }
}
