package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.diag.PlanningGovernor;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.TotalOrdering;
import java.util.List;
import org.junit.jupiter.api.Test;

/**
 * Whether a statement is totally ordered, and what leaves its order open (design 86, D385). The TPC-H tables
 * here declare their key and an ascending order on it, so an open first row over them is stabilised
 * by that order; EF Core's Northwind tables, as discovery would describe a SQLite database, declare
 * keys and no order, so one over them is reported.
 */
class TotalOrderingTest {

  // ---------------------------------------------------------------------- stabilising

  @Test
  void an_open_row_limit_over_a_table_is_stabilised_by_its_declared_order() {
    PlannerPipeline.Result result =
        plan(TestCatalogs.declared(), "SELECT o_orderkey FROM main.orders FETCH FIRST 3 ROWS ONLY");

    // The rows are fixed; the statement asks no order of them, which is a reason about order alone.
    assertThat(kinds(result)).containsExactly(TotalOrdering.UNORDERED_RESULT);
    assertThat(result.totalOrdering().rowsTotal()).isTrue();
    assertThat(result.logicalPlanText()).contains("sort0=[$0]").contains("fetch=[3]");
  }

  @Test
  void stabilising_reaches_through_a_filter_and_a_projection() {
    PlannerPipeline.Result result =
        plan(
            TestCatalogs.declared(),
            "SELECT o_totalprice FROM main.orders WHERE o_orderstatus = 'F' FETCH FIRST 3 ROWS ONLY");

    assertThat(result.totalOrdering().rowsTotal()).isTrue();
  }

  @Test
  void stabilising_does_not_reach_through_a_join() {
    PlannerPipeline.Result result =
        plan(
            TestCatalogs.declared(),
            "SELECT o.o_orderkey FROM main.orders o JOIN main.customer c ON o.o_custkey = c.c_custkey"
                + " FETCH FIRST 3 ROWS ONLY");

    assertThat(kinds(result)).contains(TotalOrdering.UNORDERED_ROW_LIMIT);
    assertThat(result.totalOrdering().rowsTotal()).isFalse();
  }

  @Test
  void an_open_row_limit_over_a_table_that_declares_no_order_is_reported() {
    PlannerPipeline.Result result =
        plan(northwind(), "SELECT \"OrderID\" FROM \"Orders\" FETCH FIRST 3 ROWS ONLY");

    assertThat(result.totalOrdering().reasons())
        .contains(new TotalOrdering.Reason(TotalOrdering.UNORDERED_ROW_LIMIT, "LIMIT", List.of()));
  }

  @Test
  void a_first_row_over_a_unique_key_is_total_without_an_order() {
    PlannerPipeline.Result result =
        plan(
            northwind(),
            "SELECT \"OrderDate\" FROM \"Orders\" WHERE \"OrderID\" = 10248 FETCH FIRST 1 ROWS ONLY");

    assertThat(result.totalOrdering().total()).isTrue();
  }

  // -------------------------------------------------------------------------- ties

  @Test
  void a_row_limit_whose_order_ties_is_reported_naming_the_keys() {
    PlannerPipeline.Result result =
        plan(
            northwind(),
            "SELECT \"OrderID\" FROM \"Orders\" ORDER BY \"CustomerID\" FETCH FIRST 3 ROWS ONLY");

    assertThat(result.totalOrdering().reasons())
        .contains(new TotalOrdering.Reason(TotalOrdering.TIED_ROW_LIMIT, "LIMIT", List.of("CustomerID")));
  }

  @Test
  void a_row_limit_ordered_by_a_key_is_total() {
    PlannerPipeline.Result result =
        plan(
            northwind(),
            "SELECT \"OrderID\" FROM \"Orders\" ORDER BY \"OrderID\" FETCH FIRST 3 ROWS ONLY");

    assertThat(result.totalOrdering().total()).isTrue();
  }

  @Test
  void a_key_held_through_a_join_on_the_other_side_s_key_is_still_unique() {
    PlannerPipeline.Result result =
        plan(
            TestCatalogs.declared(),
            "SELECT o.o_orderkey FROM main.orders o JOIN main.customer c ON o.o_custkey = c.c_custkey"
                + " ORDER BY o.o_orderkey FETCH FIRST 3 ROWS ONLY");

    assertThat(result.totalOrdering().total()).isTrue();
  }

  // ----------------------------------------------------------------------- windows

  @Test
  void an_open_first_row_by_partition_is_stabilised_by_the_declared_order() {
    // EF Core's c.Orders.FirstOrDefault(), as Calcite decorrelates it: ROW_NUMBER() by customer.
    String sql =
        "SELECT c.c_custkey, (SELECT o.o_orderkey FROM main.orders o WHERE o.o_custkey ="
            + " c.c_custkey FETCH FIRST 1 ROWS ONLY) AS first_order FROM main.customer c ORDER BY"
            + " c.c_custkey";

    assertThat(plan(TestCatalogs.declared(), sql).totalOrdering().total()).isTrue();
  }

  @Test
  void an_open_first_row_by_partition_over_a_table_that_declares_no_order_is_reported() {
    String sql =
        "SELECT \"c\".\"CustomerID\", (SELECT \"o\".\"OrderID\" FROM \"Orders\" AS \"o\" WHERE"
            + " \"c\".\"CustomerID\" = \"o\".\"CustomerID\" FETCH FIRST 1 ROWS ONLY) AS \"First\""
            + " FROM \"Customers\" AS \"c\" ORDER BY \"c\".\"CustomerID\"";
    PlannerPipeline.Result result = plan(northwind(), sql);

    assertThat(result.totalOrdering().reasons())
        .contains(
            new TotalOrdering.Reason(TotalOrdering.TIED_WINDOW, "ROW_NUMBER", List.of("CustomerID")));
    assertThat(result.totalOrdering().orderTotal()).isTrue();
  }

  @Test
  void a_rank_over_ties_is_total() {
    PlannerPipeline.Result result =
        plan(
            northwind(),
            "SELECT \"OrderID\", RANK() OVER (PARTITION BY \"CustomerID\" ORDER BY \"OrderDate\")"
                + " AS \"r\" FROM \"Orders\" ORDER BY \"OrderID\"");

    assertThat(result.totalOrdering().total()).isTrue();
  }

  @Test
  void a_row_number_over_tied_dates_is_reported() {
    PlannerPipeline.Result result =
        plan(
            northwind(),
            "SELECT \"OrderID\", ROW_NUMBER() OVER (PARTITION BY \"CustomerID\" ORDER BY"
                + " \"OrderDate\") AS \"n\" FROM \"Orders\" ORDER BY \"OrderID\"");

    assertThat(result.totalOrdering().reasons())
        .contains(
            new TotalOrdering.Reason(
                TotalOrdering.TIED_WINDOW, "ROW_NUMBER", List.of("CustomerID", "OrderDate")));
  }

  // ---------------------------------------------------------------------- the result

  @Test
  void a_result_with_no_order_has_rows_but_no_order() {
    PlannerPipeline.Result result = plan(northwind(), "SELECT \"OrderID\" FROM \"Orders\"");

    assertThat(result.totalOrdering().rowsTotal()).isTrue();
    assertThat(result.totalOrdering().orderTotal()).isFalse();
    assertThat(kinds(result)).containsExactly(TotalOrdering.UNORDERED_RESULT);
  }

  @Test
  void a_result_ordered_by_a_column_that_ties_is_reported() {
    PlannerPipeline.Result result =
        plan(northwind(), "SELECT \"OrderID\" FROM \"Orders\" ORDER BY \"CustomerID\"");

    assertThat(result.totalOrdering().reasons())
        .containsExactly(
            new TotalOrdering.Reason(TotalOrdering.TIED_RESULT, "ORDER BY", List.of("CustomerID")));
  }

  @Test
  void a_one_row_result_needs_no_order() {
    assertThat(plan(northwind(), "SELECT COUNT(*) FROM \"Orders\"").totalOrdering().total()).isTrue();
  }

  // ---------------------------------------------------------------------- the levels

  @Test
  void off_computes_nothing_and_changes_nothing() {
    PlannerPipeline.Result off =
        plan(
            TestCatalogs.declared(),
            "SELECT o_orderkey FROM main.orders FETCH FIRST 3 ROWS ONLY",
            TotalOrdering.Policy.OFF);

    assertThat(off.totalOrdering()).isNull();
    assertThat(off.logicalPlanText()).doesNotContain("sort0=");
  }

  /** Stabilising changes the plan, never the statement: its logical digest is taken first (D342). */
  @Test
  void stabilising_leaves_the_logical_digest_alone() {
    String sql = "SELECT o_orderkey FROM main.orders FETCH FIRST 3 ROWS ONLY";
    PlannerPipeline.Result off = plan(TestCatalogs.declared(), sql, TotalOrdering.Policy.OFF);
    PlannerPipeline.Result report = plan(TestCatalogs.declared(), sql, TotalOrdering.Policy.REPORT);

    assertThat(report.logicalPlanText()).contains("sort0=");
    assertThat(report.logicalDigest()).isEqualTo(off.logicalDigest());
  }

  /**
   * Stabilising edits the logical plan before the search, so the order is in every plan the search can
   * end with: the whole search, and one stopped at its first complete plan.
   */
  @Test
  void a_stabilised_first_row_keeps_its_order_however_the_search_ends() throws Exception {
    String sql =
        "SELECT x.o_orderkey, c.c_name FROM (SELECT o_orderkey, o_custkey FROM main.orders"
            + " FETCH FIRST 3 ROWS ONLY) x JOIN main.customer c ON x.o_custkey = c.c_custkey";
    PlanningGovernor stopped = PlanningGovernor.create(0, 0, 0, 0, true);
    stopped.requestStop();

    for (PlanningGovernor governor : java.util.Arrays.asList(null, stopped)) {
      try (PlannerPipeline pipeline =
          PlannerPipeline.create(
              new CatalogRegistry().register(TestCatalogs.declared()), PushdownPolicy.full())) {
        pipeline.totalOrdering(TotalOrdering.Policy.REPORT);
        PlannerPipeline.Result result =
            pipeline.finish(
                pipeline.front(sql),
                chalk.planner.entitlement.BoundContext.EMPTY,
                true,
                null,
                governor);
        String limit =
            PlannerPipeline.explain(result.physical())
                .lines()
                .filter(line -> line.contains("fetch=[3]"))
                .findFirst()
                .orElseThrow();

        assertThat(result.totalOrdering().rowsTotal()).isTrue();
        assertThat(limit).contains("order=[[0]]");
      }
    }
  }

  @Test
  void require_refuses_what_is_left_naming_each_reason() {
    assertThatThrownBy(
            () ->
                plan(
                    northwind(),
                    "SELECT \"OrderID\" FROM \"Orders\" ORDER BY \"CustomerID\" FETCH FIRST 3 ROWS"
                        + " ONLY",
                    TotalOrdering.Policy.REQUIRE))
        .isInstanceOf(TotalOrdering.NotTotallyOrderedException.class)
        .hasMessageContaining("TiedRowLimit at LIMIT over CustomerID")
        .hasMessageContaining("TiedResult at ORDER BY over CustomerID");
  }

  @Test
  void require_plans_what_is_total() {
    assertThat(
            plan(
                    TestCatalogs.declared(),
                    "SELECT o_orderkey FROM main.orders ORDER BY o_orderkey FETCH FIRST 3 ROWS ONLY",
                    TotalOrdering.Policy.REQUIRE)
                .totalOrdering()
                .total())
        .isTrue();
  }

  // ---------------------------------------------------------------------- a keyed result (§8 k)

  /**
   * A result read by key, as a standing view reads it, has no order of its own: its key decides it.
   * A grouped result with no ORDER BY is open in its order as a statement, and total as a view.
   */
  @Test
  void a_keyed_result_is_ordered_by_its_key() {
    String sql = "SELECT o_custkey, COUNT(*) AS n FROM main.orders GROUP BY o_custkey";

    assertThat(kinds(plan(TestCatalogs.declared(), sql))).containsExactly("UnorderedResult");
    PlannerPipeline.Result keyed =
        plan(TestCatalogs.declared(), sql, TotalOrdering.Policy.REQUIRE, true);
    assertThat(keyed.totalOrdering().total()).isTrue();
    assertThat(keyed.totalOrdering().reasons()).isEmpty();
  }

  /** A keyed result still reports, and under Require refuses, what leaves its rows open. */
  @Test
  void a_keyed_result_is_judged_on_its_rows() {
    String sql =
        "SELECT \"OrderID\", ROW_NUMBER() OVER (PARTITION BY \"CustomerID\") AS rn FROM \"Orders\"";

    PlannerPipeline.Result reported = plan(northwind(), sql, TotalOrdering.Policy.REPORT, true);
    assertThat(kinds(reported)).containsExactly("TiedWindow");
    assertThat(reported.totalOrdering().orderTotal()).isTrue();
    assertThat(reported.totalOrdering().rowsTotal()).isFalse();
    assertThatThrownBy(() -> plan(northwind(), sql, TotalOrdering.Policy.REQUIRE, true))
        .isInstanceOf(TotalOrdering.NotTotallyOrderedException.class)
        .hasMessageContaining("TiedWindow at ROW_NUMBER")
        .hasMessageNotContaining("UnorderedResult");
  }

  // ---------------------------------------------------------------------- a key across a join (§8 l)

  /**
   * A key on one side of a join decides its join keys, and the join's equality carries them across:
   * each order's rows, one per part it holds, are unique by part beside the order's key. So a window
   * ordered by that key has no ties, though the parts per order come from a DISTINCT with no key.
   */
  @Test
  void a_key_is_carried_across_a_joins_equality() {
    String sql =
        "SELECT o.o_orderkey, ROW_NUMBER() OVER (PARTITION BY c.l_partkey ORDER BY o.o_orderkey) AS rn"
            + " FROM main.orders o JOIN (SELECT DISTINCT l_orderkey, l_partkey FROM main.lineitem) c"
            + " ON c.l_orderkey = o.o_orderkey";

    assertThat(kinds(plan(TestCatalogs.declared(), sql))).containsExactly("UnorderedResult");
  }

  /**
   * Not across a right join: a part with no order stands with a null key, and two such rows of one
   * part tie.
   */
  @Test
  void a_key_is_not_carried_to_rows_a_join_leaves_unmatched() {
    String sql =
        "SELECT o.o_orderkey, ROW_NUMBER() OVER (PARTITION BY c.l_partkey ORDER BY o.o_orderkey) AS rn"
            + " FROM main.orders o RIGHT JOIN (SELECT DISTINCT l_orderkey, l_partkey FROM main.lineitem) c"
            + " ON c.l_orderkey = o.o_orderkey";

    assertThat(kinds(plan(TestCatalogs.declared(), sql))).contains("TiedWindow");
  }

  /**
   * Through an entitlement barrier too: a policy fences the entitled join, and the fence passes its
   * input's rows through as they are, so the key it carries still decides the window's ties.
   */
  @Test
  void a_key_is_carried_through_an_entitlement_barrier() throws Exception {
    String sql =
        "WITH cohort AS (SELECT DISTINCT org_id, member_id FROM main.orders),"
            + " pending AS (SELECT m.id, c.member_id FROM main.members m"
            + " JOIN cohort c ON c.org_id = m.org_id)"
            + " SELECT id, ROW_NUMBER() OVER (PARTITION BY member_id ORDER BY id) AS rn FROM pending";

    PlannerPipeline.Result result = entitled(sql);

    assertThat(result.logicalPlanText()).contains("EntitlementBarrier");
    assertThat(kinds(result)).containsExactly("UnorderedResult");
  }

  /**
   * A computed key is set aside: the plain columns beside it decide every row, so the CASE that
   * orders first cannot make two rows tie. Reading both sides of the join, the CASE stays above it,
   * over the fence, as a dispatcher's ranking of its notices can.
   */
  @Test
  void a_computed_order_key_is_set_aside() throws Exception {
    String sql =
        "WITH cohort AS (SELECT DISTINCT org_id, member_id FROM main.orders),"
            + " pending AS (SELECT m.id, m.postcode, c.member_id FROM main.members m"
            + " JOIN cohort c ON c.org_id = m.org_id)"
            + " SELECT id, ROW_NUMBER() OVER (PARTITION BY member_id"
            + " ORDER BY CASE WHEN postcode = '2000' AND member_id > 1 THEN 0 ELSE 1 END, id) AS rn"
            + " FROM pending";

    PlannerPipeline.Result result = entitled(sql);

    assertThat(kinds(result)).containsExactly("UnorderedResult");
  }

  private static PlannerPipeline.Result entitled(String sql) throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            new CatalogRegistry().register(TenancyCatalogs.catalog()),
            PushdownPolicy.full(),
            chalk.planner.plan.SqlConfigs.DEFAULT_CONFORMANCE,
            List.of(),
            chalk.planner.plan.JoinPolicy.DEFAULT,
            chalk.planner.entitlement.BoundContext.of(TenancyCatalogs.manager(1, 2)),
            chalk.planner.entitlement.PolicyOptions.DEFAULTS)) {
      pipeline.totalOrdering(TotalOrdering.Policy.REPORT);
      return pipeline.plan(sql, true);
    }
  }

  private static CatalogContext northwind() {
    return NorthwindDatabase.catalog(TestCatalogs.sqliteProfile());
  }

  private static List<String> kinds(PlannerPipeline.Result result) {
    return result.totalOrdering().reasons().stream().map(TotalOrdering.Reason::kind).toList();
  }

  private static PlannerPipeline.Result plan(CatalogContext catalog, String sql) {
    return plan(catalog, sql, TotalOrdering.Policy.REPORT);
  }

  private static PlannerPipeline.Result plan(
      CatalogContext catalog, String sql, TotalOrdering.Policy policy) {
    return plan(catalog, sql, policy, false);
  }

  private static PlannerPipeline.Result plan(
      CatalogContext catalog, String sql, TotalOrdering.Policy policy, boolean keyedResult) {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(new CatalogRegistry().register(catalog), PushdownPolicy.full())) {
      pipeline.totalOrdering(policy);
      pipeline.keyedResult(keyedResult);
      return pipeline.plan(sql, true);
    } catch (RuntimeException failure) {
      throw failure;
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }
}
