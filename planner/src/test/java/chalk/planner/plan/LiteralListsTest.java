package chalk.planner.plan;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.planner.TestCatalogs;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import java.util.stream.Collectors;
import java.util.stream.IntStream;
import org.apache.calcite.plan.RelOptPredicateList;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexSimplify;
import org.apache.calcite.rex.RexUtil;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * Design 96: a long list of literals is gathered in one pass into the condition Calcite's simplifier makes
 * of it an element at a time.
 */
class LiteralListsTest {

  /** Lists of every kind of literal, long enough to be gathered, beside other conditions and alone. */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "volume IN (%1$s)",
        "volume NOT IN (%1$s)",
        "volume IN (%1$s, 5, 5, -9)",
        "volume IN (%1$s) OR volume > 100000",
        "volume NOT IN (%1$s) AND volume > 10 AND symbol <> 'x'",
        "volume IN (%1$s) AND trade_count NOT IN (%1$s)",
        "volume IN (%1$s) OR symbol = 'x' OR trade_count IN (%1$s)",
        "symbol IN (%2$s)",
        "symbol NOT IN (%2$s)",
        "symbol IN (%2$s, 'longer than the rest', '')",
        "close IN (%3$s)",
        "close NOT IN (%3$s)",
        "ts IN (%4$s)",
        "ts NOT IN (%4$s)",
        "volume + 1 IN (%1$s)",
        "volume IN (%1$s, NULL)",
        "NOT (volume IN (%1$s) AND trade_count > 3)",
      })
  void a_gathered_list_is_what_calcite_makes_of_it(String condition) throws Exception {
    Filter filter = filter("SELECT symbol FROM bars WHERE " + written(condition, 30));
    RexNode asWritten = filter.getCondition();
    RexNode gathered = ((Filter) LiteralLists.gather(filter)).getCondition();

    assertThat(gathered.toString()).isNotEqualTo(asWritten.toString()).contains("SEARCH");
    assertThat(simplified(filter, gathered)).isEqualTo(simplified(filter, evaluated(filter, asWritten)));
  }

  @Test
  void a_list_in_a_sub_query_is_gathered_too() throws Exception {
    String sql =
        "SELECT symbol FROM bars WHERE symbol IN (SELECT symbol FROM bars WHERE " + written("volume IN (%1$s)", 25) + ")";
    assertThat(org.apache.calcite.plan.RelOptUtil.toString(LiteralLists.gather(filter(sql))))
        .contains("SEARCH");
  }

  @Test
  void a_short_list_and_a_list_of_parameters_are_left_as_written() throws Exception {
    Filter few = filter("SELECT symbol FROM bars WHERE " + written("volume IN (%1$s)", 19));
    assertThat(LiteralLists.gather(few)).isSameAs(few);
    Filter bound =
        filter("SELECT symbol FROM bars WHERE volume IN (" + String.join(", ", java.util.Collections.nCopies(30, "?")) + ")");
    assertThat(LiteralLists.gather(bound)).isSameAs(bound);
  }

  // ---- the parts ----

  private static final RegisteredCatalog CATALOG = new CatalogRegistry().register(TestCatalogs.corpus());

  private static String written(String condition, int length) {
    return String.format(
        condition,
        list(length, i -> String.valueOf(i * 7 % 1000)),
        list(length, i -> "'s" + i * 7 % 1000 + "'"),
        list(length, i -> i + "." + i % 10),
        list(length, i -> String.format("TIMESTAMP '2026-01-%02d 00:00:0%d'", i % 28 + 1, i % 10)));
  }

  private static String list(int length, java.util.function.IntFunction<String> literal) {
    return IntStream.range(0, length).mapToObj(literal).collect(Collectors.joining(", "));
  }

  private static org.apache.calcite.rex.RexBuilder rex(RelNode rel) {
    return rel.getCluster().getRexBuilder();
  }

  private static String simplified(RelNode rel, RexNode condition) {
    return new RexSimplify(rex(rel), RelOptPredicateList.EMPTY, RexUtil.EXECUTOR)
        .simplifyUnknownAsFalse(condition)
        .toString();
  }

  /** The condition with each cast of a literal evaluated, which Calcite does before it reads the list. */
  private static RexNode evaluated(RelNode rel, RexNode condition) {
    return condition.accept(
        new org.apache.calcite.rex.RexShuttle() {
          @Override
          public RexNode visitCall(org.apache.calcite.rex.RexCall call) {
            if (call.getKind() != org.apache.calcite.sql.SqlKind.CAST || !RexUtil.isConstant(call)) {
              return super.visitCall(call);
            }
            java.util.List<RexNode> reduced = new java.util.ArrayList<>();
            rel.getCluster().getPlanner().getExecutor().reduce(rex(rel), java.util.List.of(call), reduced);
            return reduced.get(0);
          }
        });
  }

  /** The statement's first filter, as the converter leaves it. */
  private static Filter filter(String sql) throws Exception {
    try (PlannerPipeline pipeline = PlannerPipeline.create(CATALOG, PushdownPolicy.full())) {
      RelNode rel = pipeline.logical(sql);
      while (!(rel instanceof Filter filter)) {
        rel = rel.getInput(0);
      }
      return filter;
    }
  }
}
