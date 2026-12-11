package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.SourceCapabilities;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.rpc.v1.DisabledCapability;
import java.util.ArrayList;
import java.util.List;
import chalk.planner.plan.rel.ChalkLimit;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelNode;
import chalk.planner.rpc.v1.PushdownLevel;
import org.junit.jupiter.api.Test;

/**
 * A limit with an {@code ORDER BY} keeps its first rows by that order, so its input must arrive in
 * that order, whatever order its parent asks for. Asking the input for the parent's order instead
 * keeps the first rows of another order: {@code ORDER BY k FETCH FIRST 5} under {@code ORDER BY k
 * DESC} answered the last five rows rather than the first five, reversed.
 *
 * <p>The in-process plans happened to sort above the limit; over a remote source, whose rows cost a
 * fetch, passing the parent's order down was the cheaper plan, and the answers changed.
 */
class LimitKeepsItsOrderTest {

  /** The first five, reversed; the last row after an offset; the five dearest, by key. */
  private static final List<String> STATEMENTS =
      List.of(
          "SELECT o_orderkey FROM (SELECT o_orderkey FROM db.orders ORDER BY o_orderkey"
              + " FETCH FIRST 5 ROWS ONLY) AS t ORDER BY o_orderkey DESC",
          "SELECT o_orderkey FROM (SELECT o_orderkey FROM db.orders ORDER BY o_orderkey"
              + " OFFSET 20 ROWS) AS t ORDER BY o_orderkey DESC FETCH FIRST 1 ROWS ONLY",
          "SELECT o_orderkey, o_totalprice FROM (SELECT o_orderkey, o_totalprice FROM db.orders"
              + " ORDER BY o_totalprice DESC FETCH FIRST 5 ROWS ONLY) AS t ORDER BY o_orderkey");

  @Test
  public void a_limit_reads_its_own_order_over_a_source_that_takes_everything() {
    for (String sql : STATEMENTS) {
      assertLimitsReadTheirOwnOrder(plan(sql, PushdownPolicy.full()));
    }
  }

  @Test
  public void a_limit_reads_its_own_order_over_a_source_that_neither_sorts_nor_limits() {
    PushdownPolicy local =
        new PushdownPolicy(
            PushdownLevel.PUSHDOWN_LEVEL_FULL,
            false,
            List.of(
                DisabledCapability.DISABLED_CAPABILITY_SORT,
                DisabledCapability.DISABLED_CAPABILITY_LIMIT));
    for (String sql : STATEMENTS) {
      assertLimitsReadTheirOwnOrder(plan(sql, local));
    }
  }

  /**
   * Every limit with an order reads an input that delivers that order: the collation Volcano
   * gave the input satisfies the limit's own.
   */
  private static void assertLimitsReadTheirOwnOrder(PlannerPipeline.Result result) {
    List<String> wrong = new ArrayList<>();
    collect(result.physical(), wrong);
    assertThat(wrong)
        .as("limits over an input in another order in%n%s", result.physicalPlanText())
        .isEmpty();
  }

  private static void collect(RelNode node, List<String> wrong) {
    if (node instanceof ChalkLimit limit && !limit.order().getFieldCollations().isEmpty()) {
      RelCollation delivered = limit.getInput().getTraitSet().getCollation();
      if (delivered == null || !delivered.satisfies(limit.order())) {
        wrong.add(limit.order() + " over " + delivered);
      }
    }
    for (RelNode input : node.getInputs()) {
      collect(input, wrong);
    }
  }

  private static PlannerPipeline.Result plan(String sql, PushdownPolicy policy) {
    SourceCapabilities capabilities = TestCatalogs.fullSqlCapabilities().build();
    DialectProfile profile = TestCatalogs.duckDbProfile();
    RegisteredCatalog catalog =
        new CatalogRegistry().register(TestCatalogs.withRemote("db", capabilities, profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, policy)) {
      return pipeline.plan(sql, true);
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }
}
