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
 * F367: a comparison with a {@code VALUES} list is the list. Each parameter in it takes the type of
 * the value it is compared with, and PostgreSQL is sent the comparison as it is sent an {@code IN}
 * list, where the parameters were refused for want of a type, and with casts the whole table was
 * read and the rows joined in Chalk.
 */
class ValuesListTest {

  private static final String BARS = "SELECT symbol FROM db.bars WHERE ";

  @Test
  void equal_to_any_of_a_values_list_of_parameters_is_an_in_list() {
    Planned planned = plan("volume = ANY (VALUES (?), (?), (?))");

    assertThat(planned.sent()).contains("WHERE \"volume\" = ? OR \"volume\" = ? OR \"volume\" = ?");
    assertThat(planned.parameterTypes()).containsExactly("BIGINT", "BIGINT", "BIGINT");
  }

  @Test
  void in_a_values_list_is_the_same_list() {
    assertThat(plan("volume IN (VALUES (?), (?))").sent())
        .contains("WHERE \"volume\" = ? OR \"volume\" = ?");
  }

  @Test
  void greater_than_all_of_a_values_list_is_each_comparison() {
    assertThat(plan("volume > ALL (VALUES (?), (?))").sent())
        .contains("WHERE \"volume\" > ? AND \"volume\" > ?");
  }

  @Test
  void less_than_any_of_a_values_list_is_either_comparison() {
    assertThat(plan("trade_count < ANY (VALUES (?), (?))").sent())
        .contains("WHERE \"trade_count\" < ? OR \"trade_count\" < ?");
  }

  @Test
  void a_values_list_of_literals_is_sent_as_an_in_list() {
    assertThat(plan("symbol = ANY (VALUES ('EUR'), ('JPY'))").sent())
        .contains("WHERE \"symbol\" IN ('EUR', 'JPY')");
  }

  /** A value compared that is not a column, a literal or a parameter is not repeated; it plans as before. */
  @Test
  void a_computed_value_compared_with_all_of_a_list_is_left_a_sub_query() {
    assertThat(plan("volume + 1 > ALL (VALUES (1), (2))").sent()).doesNotContain("> 1 AND");
  }

  private record Planned(String sent, List<String> parameterTypes) {}

  private static Planned plan(String where) {
    String sql = BARS + where;
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(
                TestCatalogs.withRemote(
                    "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.postgresProfile()));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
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
      List<String> types =
          result.parameterRowType().getFieldList().stream()
              .map(field -> field.getType().getSqlTypeName().getName())
              .toList();
      return new Planned(found.get(0).getQueryText(), types);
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
