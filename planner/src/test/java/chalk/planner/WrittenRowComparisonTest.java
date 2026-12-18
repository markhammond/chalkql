package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.Expr;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.Test;

/**
 * F365: a row comparison written out as the comparisons of its values is planned as the row
 * comparison it is, so PostgreSQL is sent the row and seeks straight to it, and every other source
 * the comparisons of values with the first pair's bound in front (D390). A named parameter written
 * more than once is planned as one parameter, as the request says it is, so the values it compares
 * are seen to be equal.
 */
class WrittenRowComparisonTest {

  private static final String BARS = "SELECT symbol FROM db.bars WHERE ";

  @Test
  void the_nested_form_is_sent_to_postgresql_as_the_row() {
    assertThat(postgres("trade_count > 5 OR (trade_count = 5 AND volume > 7)"))
        .contains("WHERE (\"trade_count\", \"volume\") > (5, 7)")
        .doesNotContain(" OR ");
  }

  /** HotChocolate's form: each disjunct repeats the equalities before it. */
  @Test
  void the_flat_form_of_three_values_is_the_row_of_three() {
    assertThat(
            postgres(
                "trade_count > 5 OR (trade_count = 5 AND volume > 7)"
                    + " OR (trade_count = 5 AND volume = 7 AND vwap > 9.5)"))
        .contains("WHERE (\"trade_count\", \"volume\", \"vwap\") > (5, 7, 9.5000000000)")
        .doesNotContain(" OR ");
  }

  /** A grid library's form, with the first pair's bound in front: the bound says nothing more. */
  @Test
  void a_bound_on_the_first_value_written_beside_the_row_is_dropped() {
    String sent =
        postgres("trade_count >= 5 AND (trade_count > 5 OR (trade_count = 5 AND volume > 7))");
    assertThat(sent).contains("WHERE (\"trade_count\", \"volume\") > (5, 7)");
    assertThat(sent).doesNotContain("\"trade_count\" >= 5");
  }

  @Test
  void a_pair_compared_the_other_way_is_written_with_its_values_swapped() {
    assertThat(postgres("trade_count > 5 OR (trade_count = 5 AND volume < 7)"))
        .contains("WHERE (\"trade_count\", 7) > (5, \"volume\")");
  }

  @Test
  void a_last_pair_that_includes_equality_makes_the_row_include_it() {
    assertThat(postgres("trade_count < 5 OR (trade_count = 5 AND volume <= 7)"))
        .contains("WHERE (\"trade_count\", \"volume\") <= (5, 7)");
  }

  /**
   * Not a row comparison: the equality ties another value, or the first pair already includes
   * equality, which makes the rest say nothing.
   */
  @Test
  void a_disjunction_that_is_not_a_row_comparison_is_left_as_written() {
    assertThat(postgres("trade_count > 5 OR (trade_count = 6 AND volume > 7)"))
        .doesNotContain("ROW")
        .doesNotContain("(\"trade_count\", \"volume\")");
    assertThat(postgres("trade_count >= 5 OR (trade_count = 5 AND volume > 7)"))
        .doesNotContain("(\"trade_count\", \"volume\")");
  }

  /** Every other source is sent the comparisons of values, the first pair's bound in front. */
  @Test
  void sqlite_is_sent_the_values_with_the_first_bound_in_front() {
    assertThat(
            remote(TestCatalogs.sqliteProfile(), "trade_count > 5 OR (trade_count = 5 AND volume > 7)", List.of())
                .getQueryText())
        .contains(
            "WHERE \"trade_count\" >= 5 AND (\"trade_count\" > 5 OR \"trade_count\" = 5 AND \"volume\" > 7)");
  }

  /**
   * A named parameter written twice is one parameter: the client renders {@code @v} as a {@code ?}
   * at each place and says the second repeats the first. Without that the two are parameters of
   * their own, which may hold different values, and the disjunction is left as written.
   */
  @Test
  void a_named_parameter_written_twice_is_recognised_as_one_value() {
    String written = "trade_count > ? OR (trade_count = ? AND volume > ?)";
    RemoteQuery repeated = remote(TestCatalogs.postgresProfile(), written, List.of(0, 0, 2));
    assertThat(repeated.getQueryText()).contains("WHERE (\"trade_count\", \"volume\") > (?, ?)");
    assertThat(parameters(repeated)).containsExactly(0, 2);

    assertThat(remote(TestCatalogs.postgresProfile(), written, List.of()).getQueryText())
        .doesNotContain("(\"trade_count\", \"volume\")");
  }

  /** So a pin written with the same named parameter drops its pair from the row (D390 (e)). */
  @Test
  void a_named_pin_drops_its_pair_from_the_row() {
    RemoteQuery pinned =
        remote(
            TestCatalogs.postgresProfile(),
            "trade_count = ? AND (trade_count, volume) > (?, ?)",
            List.of(0, 0, 2));
    assertThat(pinned.getQueryText()).contains("WHERE \"trade_count\" = ? AND \"volume\" > ?");
  }

  /**
   * A name written where it is given two types converts its value twice, possibly differently, and
   * each place stays a parameter of its own.
   */
  @Test
  void a_named_parameter_given_two_types_stays_two_parameters() {
    RemoteQuery two =
        remote(
            TestCatalogs.postgresProfile(), "trade_count = ? AND symbol = ?", List.of(0, 0));
    assertThat(parameters(two)).containsExactly(0, 1);
  }

  private static String postgres(String where) {
    return remote(TestCatalogs.postgresProfile(), where, List.of()).getQueryText();
  }

  private static RemoteQuery remote(DialectProfile profile, String where, List<Integer> sameAs) {
    String sql = BARS + where;
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(
                TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false, List.of(), sameAs);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<RemoteQuery> found = new ArrayList<>();
      collect(plan.getRoot(), found);
      assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
      return found.get(0);
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  /** The statement's parameters each {@code ?} the query is sent with reads, in order. */
  private static List<Integer> parameters(RemoteQuery query) {
    List<Integer> indexes = new ArrayList<>();
    for (Expr parameter : query.getParametersList()) {
      indexes.add(parameter.getParam().getIndex());
    }
    return indexes;
  }

  private static void collect(Rel rel, List<RemoteQuery> into) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      into.add(rel.getRemoteQuery());
      return;
    }
    for (Rel input : chalk.planner.IrNodes.inputs(rel)) {
      collect(input, into);
    }
  }
}
