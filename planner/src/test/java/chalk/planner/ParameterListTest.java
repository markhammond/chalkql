package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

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
 * Design 96: a value compared with a list of parameters is sent as the list the statement wrote, at
 * every length up to the source's own limit, and as several lists past it.
 */
class ParameterListTest {

  private static final String BARS = "SELECT symbol FROM db.bars WHERE ";

  @Test
  void a_list_of_parameters_is_sent_as_a_list() {
    assertThat(sent("volume IN (?, ?, ?)")).endsWith("WHERE \"volume\" IN (?, ?, ?)");
  }

  @Test
  void a_list_a_value_is_not_in_is_sent_as_one_too() {
    assertThat(sent("volume NOT IN (?, ?, ?)")).endsWith("WHERE \"volume\" NOT IN (?, ?, ?)");
  }

  @Test
  void a_long_list_is_written_without_nesting() {
    assertThat(sent("volume IN (" + marks(100) + ")"))
        .endsWith("WHERE \"volume\" IN (" + marks(100) + ")");
  }

  @Test
  void a_list_beside_other_conditions_keeps_them() {
    assertThat(sent("volume > 0 AND volume NOT IN (?, ?) AND trade_count <> ?"))
        .endsWith("WHERE \"volume\" > 0 AND \"volume\" NOT IN (?, ?) AND \"trade_count\" <> ?");
    assertThat(sent("volume IN (?, ?) OR trade_count IN (?, ?)"))
        .endsWith("WHERE \"volume\" IN (?, ?) OR \"trade_count\" IN (?, ?)");
  }

  @Test
  void comparisons_of_different_values_stay_comparisons() {
    assertThat(sent("volume = ? OR trade_count = ?"))
        .endsWith("WHERE \"volume\" = ? OR \"trade_count\" = ?");
  }

  @Test
  void a_list_past_the_sources_limit_is_sent_as_several() {
    assertThat(sent("volume IN (?, ?, ?, ?)", capabilities -> capabilities.setMaxInList(2), true))
        .endsWith("WHERE \"volume\" IN (?, ?) OR \"volume\" IN (?, ?)");
    assertThat(sent("volume NOT IN (?, ?, ?)", capabilities -> capabilities.setMaxInList(2), true))
        .endsWith("WHERE \"volume\" NOT IN (?, ?) AND \"volume\" <> ?");
  }

  @Test
  void a_source_that_takes_no_lists_is_sent_comparisons() {
    assertThat(sent("volume IN (?, ?)", capabilities -> capabilities.setMaxInList(0), true))
        .endsWith("WHERE \"volume\" = ? OR \"volume\" = ?");
  }

  @Test
  void a_request_that_turns_lists_off_is_sent_comparisons() {
    assertThat(sent("volume IN (?, ?)", capabilities -> capabilities, false))
        .endsWith("WHERE \"volume\" = ? OR \"volume\" = ?");
  }

  /** Twelve unknown values were once expected to leave no rows, and the count of the rest was not sent (F440). */
  @Test
  void work_over_what_is_not_in_a_list_is_sent_at_every_length() {
    for (int length : new int[] {1, 3, 12, 200}) {
      assertThat(query("SELECT COUNT(*) FROM db.bars WHERE volume NOT IN (" + marks(length) + ")", capabilities -> capabilities, true))
          .startsWith("SELECT COUNT(*)");
    }
  }

  private static String marks(int count) {
    return String.join(", ", java.util.Collections.nCopies(count, "?"));
  }

  private static String sent(String where) {
    return sent(where, capabilities -> capabilities, true);
  }

  private static String sent(
      String where,
      java.util.function.UnaryOperator<chalk.ir.v1.SourceCapabilities.Builder> capabilities,
      boolean sendsLists) {
    return query(BARS + where, capabilities, sendsLists);
  }

  private static String query(
      String sql,
      java.util.function.UnaryOperator<chalk.ir.v1.SourceCapabilities.Builder> capabilities,
      boolean sendsLists) {
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(
                TestCatalogs.withRemote(
                    "db",
                    capabilities.apply(TestCatalogs.fullSqlCapabilities()).build(),
                    TestCatalogs.postgresProfile()));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current(),
                  sendsLists)
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<RemoteQuery> found = new ArrayList<>();
      collect(plan.getRoot(), found);
      assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
      return found.get(0).getQueryText();
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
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
