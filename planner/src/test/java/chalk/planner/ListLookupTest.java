package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.Expr;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.Plan;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import java.util.List;
import java.util.stream.Collectors;
import java.util.stream.IntStream;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * Design 96: a value ChalkQL compares with a list, {@code IN} or {@code NOT IN}, alone or among other
 * conditions, is looked up in the list once for each row.
 */
class ListLookupTest {

  private static final RegisteredCatalog CATALOG = new CatalogRegistry().register(TestCatalogs.corpus());

  @ParameterizedTest
  @ValueSource(ints = {2, 19, 20, 300})
  void a_value_not_in_a_list_is_looked_up_once(int length) {
    for (String list : List.of(literals(length), String.join(", ", java.util.Collections.nCopies(length, "?")))) {
      Expr condition = condition("SELECT symbol FROM bars WHERE volume NOT IN (" + list + ")");
      assertThat(condition.getCall().getFunction()).isEqualTo(FunctionId.FUNCTION_ID_NOT);
      assertThat(condition.getCall().getArgs(0).getInList().getOptionsCount()).isEqualTo(length);
    }
  }

  @Test
  void lists_are_found_among_other_conditions() {
    Expr both =
        condition(
            "SELECT symbol FROM bars WHERE volume <> ? AND trade_count <> ? AND volume <> ? AND open > ? AND trade_count <> ?");
    assertThat(both.getCall().getFunction()).isEqualTo(FunctionId.FUNCTION_ID_AND);
    assertThat(both.getCall().getArgsList())
        .extracting(arg -> arg.getCall().getFunction())
        .containsExactly(
            FunctionId.FUNCTION_ID_NOT, FunctionId.FUNCTION_ID_NOT, FunctionId.FUNCTION_ID_GT);

    Expr either = condition("SELECT symbol FROM bars WHERE volume IN (?, ?, ?) OR trade_count = ?");
    assertThat(either.getCall().getFunction()).isEqualTo(FunctionId.FUNCTION_ID_OR);
    assertThat(either.getCall().getArgs(0).getInList().getOptionsCount()).isEqualTo(3);
    assertThat(either.getCall().getArgs(1).getCall().getFunction()).isEqualTo(FunctionId.FUNCTION_ID_EQ);
  }

  private static String literals(int length) {
    return IntStream.range(0, length).mapToObj(String::valueOf).collect(Collectors.joining(", "));
  }

  private static Expr condition(String sql) {
    try (PlannerPipeline pipeline = PlannerPipeline.create(CATALOG, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      return find(plan.getRoot());
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static Expr find(chalk.ir.v1.Rel rel) {
    if (rel.hasFilter()) {
      return rel.getFilter().getCondition();
    }
    for (chalk.ir.v1.Rel input : chalk.planner.IrNodes.inputs(rel)) {
      Expr found = find(input);
      if (found != null) {
        return found;
      }
    }
    return null;
  }
}
