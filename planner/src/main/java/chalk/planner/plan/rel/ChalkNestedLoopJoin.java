package chalk.planner.plan.rel;

import chalk.planner.plan.ChalkConvention;
import chalk.planner.plan.CostModel;
import com.google.common.collect.ImmutableList;
import java.util.List;
import java.util.Set;
import org.apache.calcite.plan.DeriveMode;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptCost;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.plan.RelTraitSet;
import org.apache.calcite.rel.RelCollationTraitDef;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.CorrelationId;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.metadata.RelMdCollation;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.util.Pair;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The join that always applies: buffer the right input, and for each left row evaluate the whole
 * condition against every buffered right row. Maps to the IR's {@code NestedLoopJoin} (D43). The right
 * input is read once, whatever it is, a database query included (D384).
 *
 * <p>Costed at left × right, so it wins only when nothing else can run — a non-equi condition, or a
 * cross join.
 */
public final class ChalkNestedLoopJoin extends Join implements ChalkRel {

  private ChalkNestedLoopJoin(
      RelOptCluster cluster,
      RelTraitSet traits,
      RelNode left,
      RelNode right,
      RexNode condition,
      Set<CorrelationId> variablesSet,
      JoinRelType joinType) {
    super(cluster, traits, ImmutableList.of(), left, right, condition, variablesSet, joinType);
  }

  /** Claims the left input's orderings: the outer loop runs over the left side in order. */
  public static ChalkNestedLoopJoin create(
      RelNode left,
      RelNode right,
      RexNode condition,
      Set<CorrelationId> variablesSet,
      JoinRelType joinType) {
    RelOptCluster cluster = left.getCluster();
    RelMetadataQuery mq = cluster.getMetadataQuery();
    RelTraitSet traits =
        cluster
            .traitSetOf(ChalkConvention.LOCAL)
            .replaceIfs(
                RelCollationTraitDef.INSTANCE,
                () -> RelMdCollation.enumerableNestedLoopJoin(mq, left, right, joinType));
    return new ChalkNestedLoopJoin(cluster, traits, left, right, condition, variablesSet, joinType);
  }

  @Override
  public ChalkNestedLoopJoin copy(
      RelTraitSet traitSet,
      RexNode condition,
      RelNode left,
      RelNode right,
      JoinRelType joinType,
      boolean semiJoinDone) {
    return new ChalkNestedLoopJoin(
        getCluster(), traitSet, left, right, condition, variablesSet, joinType);
  }

  @Override
  public @Nullable Pair<RelTraitSet, List<RelTraitSet>> passThroughTraits(RelTraitSet required) {
    return ChalkTraits.passThroughForJoin(
        required, joinType, left.getRowType().getFieldCount(), getTraitSet());
  }

  @Override
  public @Nullable Pair<RelTraitSet, List<RelTraitSet>> deriveTraits(
      RelTraitSet childTraits, int childId) {
    return ChalkTraits.deriveForJoin(
        childTraits, childId, joinType, getTraitSet(), right.getTraitSet());
  }

  @Override
  public DeriveMode getDeriveMode() {
    return joinType == JoinRelType.FULL || joinType == JoinRelType.RIGHT
        ? DeriveMode.PROHIBITED
        : DeriveMode.LEFT_FIRST;
  }

  /**
   * {@code left × right + output} (cost model v3), and nothing more for a <b>remote</b> inner side.
   *
   * <p>The inner side is read once and held for the whole join, as a hash join holds its build side
   * (D384): that is what the executor's nested loop does and what the IR says it does. Its one fetch
   * is charged where every fetch is, at its own boundary, so the subtree's cost already holds it.
   *
   * <p>Until D384 the inner side was read as a streaming nested loop would read it, once per outer
   * row, and this join charged a round trip per outer row for a remote one (F51), the pessimistic
   * reading of a shape {@code CrossSourceSupport} then refused at any size. With that refusal gone,
   * the surcharge would price a plan by work it does not do: it is the cost of the loop that was
   * never built. What keeps this join from winning where a hash join is valid is the comparisons,
   * left rows by right rows, which only a side of a row or two makes cheaper than hashing.
   */
  @Override
  public @Nullable RelOptCost computeSelfCost(RelOptPlanner planner, RelMetadataQuery mq) {
    double work =
        CostModel.nestedLoopJoin(mq.getRowCount(left), mq.getRowCount(right), mq.getRowCount(this));
    work = ChalkJoins.breakTies(work, this);
    return planner.getCostFactory().makeCost(work, work, 0);
  }
}
