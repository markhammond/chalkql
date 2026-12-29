package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.planner.entitlement.BoundContext;
import chalk.planner.entitlement.PolicyOptions;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.JoinPolicy;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.StatementDialect;
import chalk.planner.types.TypeMapper;
import java.util.List;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.sql.validate.SqlConformanceEnum;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

/** Statements that were planned and then could not be written as a plan an executor runs. */
class ExecutablePlanTest {
  private static final CorpusPlanner CORPUS = new CorpusPlanner();

  private static Plan plan(SqlConformanceEnum level, String sql) throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            CORPUS.catalog(),
            PushdownPolicy.full(),
            level,
            StatementDialect.CHALKQL,
            List.of(),
            JoinPolicy.DEFAULT,
            BoundContext.EMPTY,
            PolicyOptions.DEFAULTS)) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      return new RelToIr(
              new TypeMapper(result.physical().getCluster().getTypeFactory()),
              result.physical().getCluster().getRexBuilder(),
              RelMetadataQuery.instance(),
              IrVersionGate.current())
          .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
    }
  }

  /**
   * Two levels, BigQuery's and SQL Server's, ask for arithmetic that raises on overflow. ChalkQL's
   * does at every level, so every level gives the same plan.
   */
  @ParameterizedTest
  @EnumSource(SqlConformanceEnum.class)
  void integer_arithmetic_is_the_same_plan_at_every_level(SqlConformanceEnum level) throws Exception {
    String sql =
        "SELECT o_orderkey + 1, o_orderkey - o_custkey, o_orderkey * 2, o_orderkey / 2, -o_orderkey, SUM(o_custkey + 1)"
            + " FROM orders WHERE o_orderkey + 1 > 2 GROUP BY o_orderkey, o_custkey";

    assertThat(plan(level, sql).getRoot()).isEqualTo(plan(SqlConformanceEnum.DEFAULT, sql).getRoot());
  }

  /**
   * The planner works out a constant sum, unless its result does not fit: that one is left for the
   * executor to raise on. One beside it that does fit is still worked out.
   */
  @Test
  void a_constant_that_does_not_fit_is_left_to_the_executor() throws Exception {
    for (SqlConformanceEnum level : List.of(SqlConformanceEnum.DEFAULT, SqlConformanceEnum.SQL_SERVER_2008)) {
      String text = plan(level, "SELECT 2147483647 + 1 AS a, 20 + 3 AS b, 9223372036854775807 * 2 AS c FROM orders").toString();

      assertThat(text).contains("i32_value: 23", "FUNCTION_ID_ADD", "FUNCTION_ID_MULTIPLY");
      assertThat(text).doesNotContain("-2147483648", "i64_value: -2");
    }
  }

  /** An UNPIVOT is a CASE that ends in a NULL of no type. */
  @Test
  void an_unpivot_is_a_plan_an_executor_runs() throws Exception {
    for (String nulls : new String[] {"", "INCLUDE NULLS "}) {
      String sql =
          "SELECT * FROM (SELECT o_orderkey, o_clerk, o_comment FROM orders) UNPIVOT "
              + nulls
              + "(v FOR k IN (o_clerk AS 'clerk', o_comment AS 'a comment'))";

      assertThat(plan(SqlConformanceEnum.DEFAULT, sql).hasRoot()).isTrue();
    }
  }

  /** A window that reads no column stands on a constant, since no executor runs rows of no columns. */
  @Test
  void a_window_that_reads_no_column_has_rows_to_count() throws Exception {
    for (String sql :
        List.of(
            "SELECT COUNT(*) OVER () FROM orders",
            "SELECT COUNT(*) OVER () FROM orders WHERE o_orderkey = 4",
            "SELECT NTILE(2) OVER () FROM orders WHERE o_orderkey = 4",
            "SELECT ROW_NUMBER() OVER () AS n, o_clerk FROM orders WHERE o_clerk = 'x'",
            "SELECT COUNT(*) OVER () FROM orders WHERE FALSE")) {
      Plan plan = plan(SqlConformanceEnum.DEFAULT, sql);

      assertThat(emptyProjections(plan.getRoot())).as(sql).isZero();
      assertThat(plan.getOutputType().getFieldsCount()).as(sql).isEqualTo(sql.contains("AS n") ? 2 : 1);
    }
  }

  private static long emptyProjections(Rel rel) {
    long here = rel.hasProject() && rel.getProject().getExprsCount() == 0 ? 1 : 0;
    return here + IrNodes.inputs(rel).stream().mapToLong(ExecutablePlanTest::emptyProjections).sum();
  }
}
