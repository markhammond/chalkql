package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

import chalk.ir.v1.FunctionId;
import chalk.ir.v1.IndexLookup;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.planner.diag.PlanText;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.junit.jupiter.api.Test;

/**
 * F363, D390: over an in-process table, a comparison of rows is planned as one, and ChalkQL's
 * executors evaluate it as one ({@code ROW_LT} and its kin). An index on the row's first value seeks
 * the bound the row comparison puts on it, {@code ts <= x} for {@code (ts, symbol) <= (x, y)}, and
 * the row comparison checks the rest of each row the seek reads.
 */
class RowComparisonLookupTest {

  private static final String STATEMENT =
      "SELECT symbol, ts FROM bars WHERE (ts, symbol) <= (TIMESTAMP '2000-01-02 00:00:00', 'A')";

  @Test
  void an_index_on_the_first_value_seeks_its_bound_and_the_row_comparison_checks_the_rest() {
    assertThat(text(STATEMENT))
        .contains("ChalkIndexLookup(table=[[main, bars]], index=[ix_bars_ts_symbol], ranges=[[[-inf, [2000-01-02")
        .contains("ChalkFilter(condition=[<=(ROW($1, $0), ROW(");

    Plan plan = ir(STATEMENT);
    List<Rel> filters = new ArrayList<>();
    List<IndexLookup> lookups = new ArrayList<>();
    collect(plan.getRoot(), filters, lookups);
    assertThat(lookups).hasSize(1);
    assertThat(lookups.get(0).getRanges(0).getLowerList()).isEmpty();
    assertThat(lookups.get(0).getRanges(0).getUpperCount()).isEqualTo(1);
    assertThat(filters).hasSize(1);
    assertThat(filters.get(0).getFilter().getCondition().getCall().getFunction())
        .isEqualTo(FunctionId.FUNCTION_ID_ROW_LE);
    assertThat(filters.get(0).getFilter().getCondition().getCall().getArgsCount()).isEqualTo(4);
  }

  private static void collect(Rel rel, List<Rel> filters, List<IndexLookup> lookups) {
    if (rel.hasFilter()) {
      filters.add(rel);
    }
    if (rel.hasIndexLookup()) {
      lookups.add(rel.getIndexLookup());
    }
    for (Rel input : IrNodes.inputs(rel)) {
      collect(input, filters, lookups);
    }
  }

  private static String text(String sql) {
    return PlanText.withAttributes(plan(sql).physical());
  }

  private static PlannerPipeline.Result plan(String sql) {
    assumeTrue(
        Files.exists(CorpusQueries.corpusDir().resolve("schemas/corpus.binpb")),
        "the recorded corpus catalog carries the statistics the cost model reads");
    CorpusPlanner planner = new CorpusPlanner();
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            planner.catalog(), PushdownPolicy.full(), SqlConfigs.DEFAULT_CONFORMANCE, List.of())) {
      return pipeline.plan(sql, true);
    } catch (RuntimeException e) {
      throw e;
    } catch (Exception e) {
      throw new AssertionError("planning failed for: " + sql, e);
    }
  }

  private static Plan ir(String sql) {
    PlannerPipeline.Result result = plan(sql);
    return new RelToIr(
            new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
            result.physical().getCluster().getRexBuilder(),
            RelMetadataQuery.instance(),
            IrVersionGate.current())
        .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
  }
}
