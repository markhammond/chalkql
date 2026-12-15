package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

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
 * Design 88 §5: {@code STARTS_WITH(col, p)} over an in-process table is answered from an index on
 * {@code col}, as {@code col LIKE 'p%'} is (D282, D313, D314). A literal prefix is a bare prefix
 * range with nothing to re-check, its {@code %}, {@code _} and backslash escaped; a parameter is a
 * prefix range read from its value, and the lookup re-checks the {@code STARTS_WITH}.
 *
 * <p>Against the recorded corpus catalog, as {@code LikeEscapeTest} is: {@code terms} has a PREFIX
 * index on {@code name}, and {@code bars_small} an ordered one led by {@code symbol}.
 */
class StartsWithLookupTest {

  @Test
  void a_literal_prefix_is_a_lookup_on_a_prefix_index_with_nothing_to_recheck() {
    String text = text("SELECT name FROM terms WHERE STARTS_WITH(name, 'Int')");
    assertThat(text).contains("ChalkIndexLookup").doesNotContain("ChalkFilter").doesNotContain("residual");

    IndexLookup lookup = lookupOf(ir("SELECT name FROM terms WHERE STARTS_WITH(name, 'Int')"));
    assertThat(lookup.getRanges(0).getPrefix()).isTrue();
    assertThat(lookup.hasResidual()).isFalse();
  }

  @Test
  void a_literal_prefix_with_wildcards_in_it_is_escaped_so_they_match_themselves() {
    // The SQL literal 'I_n%t\' is the text I_n%t\ with one backslash, written as a LIKE prefix
    // under the escape \: each of _, % and \ escaped, and % after it.
    IndexLookup lookup = lookupOf(ir("SELECT name FROM terms WHERE STARTS_WITH(name, 'I_n%t\\')"));
    assertThat(lookup.getRanges(0).getPrefix()).isTrue();
    assertThat(lookup.getRanges(0).getEscape()).isEqualTo("\\");
    assertThat(lookup.getRanges(0).getLower(0).getLiteral().getStringValue())
        .isEqualTo("I\\_n\\%t\\\\%");
    assertThat(lookup.hasResidual()).isFalse();
  }

  @Test
  void a_literal_prefix_is_a_lookup_on_an_ordered_index() {
    String text = text("SELECT symbol FROM bars_small WHERE STARTS_WITH(symbol, 'BTC')");
    assertThat(text).contains("ChalkIndexLookup").doesNotContain("ChalkFilter");
  }

  @Test
  void a_parameter_prefix_is_a_lookup_that_rechecks_its_starts_with() {
    String text = text("SELECT name FROM terms WHERE STARTS_WITH(name, CAST(? AS VARCHAR))");
    assertThat(text).contains("ChalkIndexLookup").contains("residual=[STARTS_WITH(");
    assertThat(text).doesNotContain("ChalkFilter");

    IndexLookup lookup =
        lookupOf(ir("SELECT name FROM terms WHERE STARTS_WITH(name, CAST(? AS VARCHAR))"));
    assertThat(lookup.getRanges(0).getPrefix()).isTrue();
    assertThat(lookup.getRanges(0).getEscape()).isEmpty();
    assertThat(lookup.hasResidual()).isTrue();
    assertThat(lookup.getResidual().getCall().getFunction())
        .isEqualTo(chalk.ir.v1.FunctionId.FUNCTION_ID_STARTS_WITH);
  }

  @Test
  void a_column_with_no_index_is_an_ordinary_filter() {
    assertThat(text("SELECT name FROM terms WHERE STARTS_WITH(text, 'Int')"))
        .contains("ChalkFilter")
        .doesNotContain("ChalkIndexLookup");
  }

  @Test
  void ends_with_is_never_a_lookup() {
    assertThat(text("SELECT name FROM terms WHERE ENDS_WITH(name, 'nt')"))
        .doesNotContain("ChalkIndexLookup");
  }

  private static IndexLookup lookupOf(Plan plan) {
    List<IndexLookup> found = new ArrayList<>();
    collect(plan.getRoot(), found);
    assertThat(found).hasSize(1);
    return found.get(0);
  }

  private static void collect(Rel rel, List<IndexLookup> found) {
    if (rel.hasIndexLookup()) {
      found.add(rel.getIndexLookup());
    }
    for (Rel input : IrNodes.inputs(rel)) {
      collect(input, found);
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
