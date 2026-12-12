package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.rel.ChalkAdaptiveJoin;
import chalk.planner.plan.rel.ChalkLookupJoin;
import org.apache.calcite.plan.RelOptCost;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.junit.jupiter.api.Test;

/**
 * What a join charges for the calls across a source boundary (ADR 0025 V144, part 2h and part 2i).
 *
 * <p>A cross-source join's right input is a subtree whose own {@code SourceToLocalConverter} already
 * charges one {@code remote_call_cost}, and Volcano adds that to the join's <em>self</em> cost. So a
 * join whose driving side fits in one call must add no call charge of its own: charging it again
 * made a lookup lose to a full fetch of any table whose whole content cost less than one extra
 * imaginary round trip, which at the shipped costs is any table under about five hundred rows.
 *
 * <p>The two nodes reach it by different arithmetic — {@link ChalkLookupJoin} instantiates its right
 * input per call, and {@link ChalkAdaptiveJoin} holds its lookup branch as a field beside a right
 * input that is the local alternative — so both are pinned here, in the one place a reader can
 * compare them. A cross-source {@code Through} is decided by exactly this comparison
 * (docs/design/16-entitlements.md §3.13, D229).
 *
 * <p>Beside them is the nested loop, which charges nothing for a remote inner side: it reads that side
 * once and holds it, as a hash join holds its build side, so the one fetch is the subtree's own
 * (D384). It charged one round trip per outer row until then (F51), for a streaming loop that never
 * existed.
 */
class JoinCallCostTest {

  /** The shipped {@code remote_call_cost} (D38): what one round trip is worth. */
  private static final double REMOTE_CALL = 1000.0;

  /**
   * A source whose IN list is wide enough that every key of the fixture fits one call, and whose
   * round trip costs {@code remoteCall}.
   *
   * <p>Raising that one number is what makes the assertion sharp: a self cost that charged the first
   * call would move with it by a thousandfold, and one that does not is unchanged.
   */
  private static RegisteredCatalog generous(double remoteCall) {
    chalk.ir.v1.CatalogContext catalog =
        TestCatalogs.withRemote(
            "db",
            TestCatalogs.fullSqlCapabilities().setMaxInList(500_000).build(),
            TestCatalogs.duckDbProfile());
    chalk.ir.v1.CatalogContext.Builder edited = catalog.toBuilder();
    for (int s = 0; s < edited.getSchemasCount(); s++) {
      if (edited.getSchemas(s).getKind() == chalk.ir.v1.SourceKind.SOURCE_KIND_REMOTE) {
        edited.setSchemas(
            s,
            edited.getSchemas(s).toBuilder()
                .setCostProfile(
                    chalk.ir.v1.CostProfile.newBuilder()
                        .setRemoteCallCost(remoteCall)
                        .setRemoteRowCost(2.0)));
      }
    }
    return new CatalogRegistry().register(edited.build());
  }

  private static RelNode physical(String sql, double remoteCall) throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(generous(remoteCall), PushdownPolicy.full())) {
      return pipeline.plan(sql, true).physical();
    }
  }

  private static @org.checkerframework.checker.nullness.qual.Nullable RelNode find(
      RelNode rel, Class<?> kind) {
    if (kind.isInstance(rel)) {
      return rel;
    }
    for (RelNode input : rel.getInputs()) {
      RelNode found = find(input, kind);
      if (found != null) {
        return found;
      }
    }
    return null;
  }

  private static double selfCost(RelNode rel) {
    RelMetadataQuery mq = rel.getCluster().getMetadataQuery();
    RelOptCost cost = mq.getNonCumulativeCost(rel);
    return cost == null ? Double.NaN : cost.getRows();
  }

  private static final String LOOKUP_SHAPE =
      "SELECT c.c_name, o.o_orderkey FROM main.customer c"
          + " JOIN db.orders o ON o.o_custkey = c.c_custkey";

  /** A guessed small side is what makes the planner choose the adaptive node instead (D97). */
  private static final String ADAPTIVE_SHAPE =
      "SELECT c.c_name, o.o_orderkey FROM"
          + " (SELECT c_custkey, c_name FROM main.customer WHERE c_mktsegment = 'BUILDING') c"
          + " JOIN db.orders o ON o.o_custkey = c.c_custkey";

  @Test
  void a_lookup_join_that_makes_one_call_charges_no_call_at_all() throws Exception {
    RelNode cheap = find(physical(LOOKUP_SHAPE, REMOTE_CALL), ChalkLookupJoin.class);
    RelNode dear = find(physical(LOOKUP_SHAPE, REMOTE_CALL * 1000), ChalkLookupJoin.class);

    assertThat(cheap).isNotNull();
    assertThat(dear).isNotNull();
    // The one call this join makes is the one its right input already charged, so a round trip
    // worth a thousand times more leaves this node's own cost exactly where it was.
    assertThat(selfCost(dear)).isEqualTo(selfCost(cheap));
  }

  @Test
  void an_adaptive_join_that_makes_one_call_charges_no_call_at_all() throws Exception {
    RelNode cheap = find(physical(ADAPTIVE_SHAPE, REMOTE_CALL), ChalkAdaptiveJoin.class);
    RelNode dear = find(physical(ADAPTIVE_SHAPE, REMOTE_CALL * 1000), ChalkAdaptiveJoin.class);

    assertThat(cheap).isNotNull();
    assertThat(dear).isNotNull();
    assertThat(selfCost(dear)).isEqualTo(selfCost(cheap));
  }

  // ------------------------------------------- a nested loop's remote inner side (F51, D384)

  /**
   * A {@link ChalkNestedLoopJoin} reads its inner side once and holds it (D384), so a remote query
   * there costs the one fetch its own boundary already charges, and nothing per outer row. Until
   * D384 it charged a round trip per outer row (F51), the cost of a streaming loop the executor
   * never had, for a shape {@code CrossSourceSupport} then refused at any size.
   */
  @Test
  void a_nested_loop_join_charges_nothing_more_for_a_remote_inner_side() throws Exception {
    Nested cheap = nestedLoop(REMOTE_CALL, /* remoteInner= */ true);
    Nested dear = nestedLoop(REMOTE_CALL * 1000, /* remoteInner= */ true);

    assertThat(cheap.outerRows()).isGreaterThan(1);
    assertThat(dear.selfCost()).isEqualTo(cheap.selfCost());
  }

  /** And an inner side that is local costs no round trip, however dear one is. */
  @Test
  void a_nested_loop_join_over_a_local_inner_side_charges_no_call() throws Exception {
    assertThat(nestedLoop(REMOTE_CALL * 1000, /* remoteInner= */ false).selfCost())
        .isEqualTo(nestedLoop(REMOTE_CALL, /* remoteInner= */ false).selfCost());
  }

  /**
   * And the same where the fetch hides <b>under a join</b> on the inner side (F55): the whole inner
   * subtree is read once, the join inside it and its fetch included.
   */
  @Test
  void a_nested_loop_join_charges_nothing_more_for_a_fetch_under_a_join_on_its_inner_side()
      throws Exception {
    Nested cheap = nestedLoopOverJoin(REMOTE_CALL);
    Nested dear = nestedLoopOverJoin(REMOTE_CALL * 1000);

    assertThat(cheap.outerRows()).isGreaterThan(0);
    assertThat(dear.selfCost()).isEqualTo(cheap.selfCost());
  }

  /**
   * And the planner's check passes it: a remote query on a nested loop's inner side is a plan, with
   * the local-join guardrail the only thing that may refuse it (D384).
   */
  @Test
  void the_check_passes_a_fetch_under_a_join_on_an_inner_side() throws Exception {
    RelNode physical = physical(LOOKUP_SHAPE, REMOTE_CALL);
    org.assertj.core.api.Assertions.assertThatCode(
            () ->
                chalk.planner.plan.CrossSourceSupport.check(
                    hidden(physical), chalk.planner.plan.JoinPolicy.DEFAULT))
        .doesNotThrowAnyException();
  }

  /** One nested-loop join's self cost, and how many outer rows it was costed over. */
  private record Nested(double selfCost, double outerRows) {}

  private static Nested nestedLoopOverJoin(double remoteCall) throws Exception {
    RelNode physical = physical(LOOKUP_SHAPE, remoteCall);
    RelNode join = hidden(physical);
    return new Nested(
        selfCost(join), physical.getCluster().getMetadataQuery().getRowCount(join.getInput(0)));
  }

  /**
   * A nested-loop join whose inner side is a <em>join</em> with the remote fetch inside it, which is
   * the shape the boundary reading walked straight past.
   */
  private static RelNode hidden(RelNode physical) {
    RelNode remote = find(physical, chalk.planner.plan.rel.SourceToLocalConverter.class);
    RelNode local = find(physical, chalk.planner.plan.rel.ChalkTableScan.class);
    assertThat(remote).isNotNull();
    assertThat(local).isNotNull();

    org.apache.calcite.rex.RexNode always =
        physical.getCluster().getRexBuilder().makeLiteral(true);
    RelNode inner =
        chalk.planner.plan.rel.ChalkHashJoin.create(
            remote, local, always, java.util.Set.of(),
            org.apache.calcite.rel.core.JoinRelType.INNER);
    return chalk.planner.plan.rel.ChalkNestedLoopJoin.create(
        local, inner, always, java.util.Set.of(),
        org.apache.calcite.rel.core.JoinRelType.INNER);
  }

  private static Nested nestedLoop(double remoteCall, boolean remoteInner) throws Exception {
    RelNode physical = physical(LOOKUP_SHAPE, remoteCall);
    RelNode remote = find(physical, chalk.planner.plan.rel.SourceToLocalConverter.class);
    RelNode local = find(physical, chalk.planner.plan.rel.ChalkTableScan.class);
    assertThat(remote).isNotNull();
    assertThat(local).isNotNull();

    RelNode outer = remoteInner ? local : remote;
    RelNode inner = remoteInner ? remote : local;
    // A cross join: this node's cost does not read the condition, and a literal keeps the two
    // inputs' row types out of it.
    RelNode join =
        chalk.planner.plan.rel.ChalkNestedLoopJoin.create(
            outer,
            inner,
            physical.getCluster().getRexBuilder().makeLiteral(true),
            java.util.Set.of(),
            org.apache.calcite.rel.core.JoinRelType.INNER);
    return new Nested(selfCost(join), physical.getCluster().getMetadataQuery().getRowCount(outer));
  }
}
