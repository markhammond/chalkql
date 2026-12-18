package chalk.planner.plan.rules;

import chalk.planner.plan.ColumnTypeComparisons;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rex.RexNode;

/**
 * A filter's or a join's comparisons with a constant, written over the column or expression they
 * compare rather than over a cast of it or its {@code FLOOR} or {@code CEIL} (F362, D389): {@code
 * CAST(trade_count AS DECIMAL(11, 1)) >= 2.5} is {@code trade_count >= 3}, and {@code FLOOR(x) = k}
 * is {@code x >= k AND x < k + 1}. A database can then use an index or a column's statistics for
 * it, and so can an in-process table. See {@link ColumnTypeComparisons} for what is rewritten and
 * what is left as written.
 */
public final class ColumnTypeComparisonsRule extends RelRule<ChalkRuleConfig> {

  public static final ColumnTypeComparisonsRule FILTER =
      new ColumnTypeComparisonsRule(
          ChalkRuleConfig.of(
              "ColumnTypeComparisonsRule:Filter",
              b -> b.operand(Filter.class).anyInputs(),
              ColumnTypeComparisonsRule::new));

  public static final ColumnTypeComparisonsRule JOIN =
      new ColumnTypeComparisonsRule(
          ChalkRuleConfig.of(
              "ColumnTypeComparisonsRule:Join",
              b -> b.operand(Join.class).anyInputs(),
              ColumnTypeComparisonsRule::new));

  private ColumnTypeComparisonsRule(ChalkRuleConfig config) {
    super(config);
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    if (call.rel(0) instanceof Filter filter) {
      RexNode condition =
          ColumnTypeComparisons.rewrite(filter.getCluster().getRexBuilder(), filter.getCondition());
      if (condition != filter.getCondition()) {
        call.transformTo(filter.copy(filter.getTraitSet(), filter.getInput(), condition));
      }
    } else if (call.rel(0) instanceof Join join) {
      RexNode condition =
          ColumnTypeComparisons.rewrite(join.getCluster().getRexBuilder(), join.getCondition());
      if (condition != join.getCondition()) {
        call.transformTo(
            join.copy(
                join.getTraitSet(),
                condition,
                join.getLeft(),
                join.getRight(),
                join.getJoinType(),
                join.isSemiJoinDone()));
      }
    }
  }
}
