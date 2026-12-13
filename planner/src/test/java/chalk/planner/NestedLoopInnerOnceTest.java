package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.CrossSourceJoinPolicy;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.plan.JoinPolicy;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import chalk.planner.plan.rel.ChalkNestedLoopJoin;
import chalk.planner.plan.rel.SourceToLocalConverter;
import chalk.planner.rpc.v1.DisabledCapability;
import chalk.planner.rpc.v1.PushdownLevel;
import com.google.common.collect.ImmutableList;
import java.util.List;
import org.apache.calcite.plan.volcano.RelSubset;
import org.apache.calcite.rel.RelNode;
import org.junit.jupiter.api.Test;

/**
 * A nested loop reads its inner side once and holds it, as a hash join holds its build side, so a
 * database query on that side is a plan and is costed as one fetch (D384, design 85). Until then it
 * was refused after the search, whatever the alternatives: a cross join, an {@code ON TRUE} left
 * join or a comparison join over a database query (F320), a cross-source join with a selective local
 * side (F33), and a cross-source join whose local table was empty at prepare (F279). The local-join
 * guardrail is what may still refuse one.
 */
class NestedLoopInnerOnceTest {

  /** Every join kept in ChalkQL, so the one-database shapes meet a nested loop as they did in F320. */
  private static final PushdownPolicy NO_JOIN_PUSHDOWN =
      new PushdownPolicy(
          PushdownLevel.PUSHDOWN_LEVEL_FULL,
          false,
          List.of(DisabledCapability.DISABLED_CAPABILITY_JOIN));

  @Test
  void a_cross_join_over_a_database_query_plans() {
    assertNestedLoopOverAFetch(
        plan("SELECT n.n_name, r.r_name FROM db.nation n CROSS JOIN db.region r"));
  }

  @Test
  void a_left_join_on_true_between_two_top_ns_plans() {
    assertNestedLoopOverAFetch(
        plan(
            "SELECT c.c_custkey, o.o_orderkey"
                + " FROM (SELECT c_custkey FROM db.customer ORDER BY c_custkey FETCH FIRST 10 ROWS"
                + " ONLY) AS c"
                + " LEFT JOIN (SELECT o_orderkey FROM db.orders ORDER BY o_orderkey FETCH FIRST 10"
                + " ROWS ONLY) AS o ON TRUE"));
  }

  @Test
  void a_comparison_join_over_a_database_query_plans() {
    assertNestedLoopOverAFetch(
        plan(
            "SELECT n.n_name, r.r_name FROM db.nation n JOIN db.region r"
                + " ON n.n_regionkey < r.r_regionkey"));
  }

  /**
   * An equality left join with a one-row outer side plans as cost decides, a hash join or a nested
   * loop, and is never refused: the shape of the 22 equality joins the SQLite run lost to a refusal
   * that ran on the finished plan and could not fall back.
   */
  @Test
  void an_equality_with_a_one_row_outer_side_plans() {
    PlannerPipeline.Result result =
        plan(
            "SELECT r.r_name, n.n_name"
                + " FROM (SELECT r_regionkey, r_name FROM db.region WHERE r_regionkey = 1) AS r"
                + " LEFT JOIN db.nation n ON n.n_regionkey = r.r_regionkey");

    assertThat(result.physicalPlanText()).containsAnyOf("ChalkNestedLoopJoin", "ChalkHashJoin");
  }

  /**
   * A non-equality cross-source join whose local side a predicate narrows to a row: the nested loop
   * wins on cost with the database's table on its inner side, and plans (F33).
   */
  @Test
  void a_cross_source_join_with_a_selective_local_side_plans() {
    assertNestedLoopOverAFetch(
        plan(
            PushdownPolicy.full(),
            CrossSourceJoinPolicy.getDefaultInstance(),
            TestCatalogs.withRemote(
                "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.duckDbProfile()),
            "SELECT c.c_name, o.o_orderkey FROM main.customer c"
                + " LEFT JOIN db.orders o ON o.o_custkey > c.c_custkey WHERE c.c_custkey = 7"));
  }

  /**
   * A cross-source join on a key whose local table is empty at prepare, its database side pinned by a
   * parameter, which takes the lookup join away: the nested loop wins on cost and plans, where it was
   * refused until the table had rows (F279).
   */
  @Test
  void a_cross_source_join_over_an_empty_local_table_plans() {
    CatalogContext catalog =
        TestCatalogs.withRemote(
            "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.duckDbProfile());
    CatalogContext.Builder emptied = catalog.toBuilder();
    for (int s = 0; s < emptied.getSchemasCount(); s++) {
      if (emptied.getSchemas(s).getName().equals("main")) {
        var schema = emptied.getSchemasBuilder(s);
        for (int t = 0; t < schema.getTablesCount(); t++) {
          if (schema.getTables(t).getName().equals("customer")) {
            schema.getTablesBuilder(t).setRowCount(0);
          }
        }
      }
    }

    PlannerPipeline.Result result =
        plan(
            PushdownPolicy.full(),
            CrossSourceJoinPolicy.getDefaultInstance(),
            emptied.build(),
            "SELECT c.c_name, o.o_orderkey FROM main.customer c"
                + " LEFT JOIN (SELECT o_orderkey, o_custkey FROM db.orders WHERE o_orderstatus = ?)"
                + " AS o ON o.o_custkey = c.c_custkey");

    assertThat(result.physicalPlanText()).contains("SourceToLocalConverter");
  }

  /**
   * The guardrail still refuses a nested loop that would fetch more than the policy allows, counting
   * its inner side like any local join's (D104).
   */
  @Test
  void the_guardrail_refuses_a_nested_loop_that_fetches_too_much() {
    assertThatThrownBy(
            () ->
                plan(
                    NO_JOIN_PUSHDOWN,
                    CrossSourceJoinPolicy.newBuilder().setLocalJoinMaxRows(10).build(),
                    remote(),
                    "SELECT n.n_name, r.r_name FROM db.nation n CROSS JOIN db.region r"))
        .hasStackTraceContaining("local_join_max_rows is 10");
  }

  private static void assertNestedLoopOverAFetch(PlannerPipeline.Result result) {
    assertThat(nestedLoopsOverAFetch(result.physical()))
        .as("a nested loop with a database query on its inner side in%n%s", result.physicalPlanText())
        .isPositive();
  }

  private static int nestedLoopsOverAFetch(RelNode rel) {
    RelNode node = resolve(rel);
    int found = node instanceof ChalkNestedLoopJoin join && fetches(join.getRight()) ? 1 : 0;
    for (RelNode input : node.getInputs()) {
      found += nestedLoopsOverAFetch(input);
    }
    return found;
  }

  private static boolean fetches(RelNode rel) {
    RelNode node = resolve(rel);
    if (node instanceof SourceToLocalConverter) {
      return true;
    }
    for (RelNode input : node.getInputs()) {
      if (fetches(input)) {
        return true;
      }
    }
    return false;
  }

  private static RelNode resolve(RelNode rel) {
    if (rel instanceof RelSubset subset) {
      RelNode best = subset.getBest();
      return best != null ? best : subset.getOriginal();
    }
    return rel;
  }

  private static CatalogContext remote() {
    return TestCatalogs.withRemote(
        "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.sqliteProfile());
  }

  private static PlannerPipeline.Result plan(String sql) {
    return plan(NO_JOIN_PUSHDOWN, CrossSourceJoinPolicy.getDefaultInstance(), remote(), sql);
  }

  private static PlannerPipeline.Result plan(
      PushdownPolicy pushdown, CrossSourceJoinPolicy joins, CatalogContext context, String sql) {
    RegisteredCatalog catalog = new CatalogRegistry().register(context);
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            catalog,
            pushdown,
            SqlConfigs.DEFAULT_CONFORMANCE,
            ImmutableList.of(),
            JoinPolicy.of(CrossSourceJoinPolicy.getDefaultInstance(), joins))) {
      return pipeline.plan(sql, true);
    } catch (RuntimeException failure) {
      throw failure;
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }
}
