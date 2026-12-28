package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelNode;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;
import org.junit.jupiter.params.provider.ValueSource;

/** A NULL that nothing in the statement gives a type is an INTEGER; one that has a type keeps it. */
class UntypedNullTest {

  /** {@code #} is the NULL: written bare, the statement has the plan it has with a cast. */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "SELECT # AS x",
        "SELECT symbol, # AS x, # AS y FROM db.bars",
        "SELECT symbol, x FROM (SELECT symbol, # AS x FROM db.bars) AS t WHERE x IS NULL",
        "WITH t AS (SELECT symbol, # AS x FROM db.bars) SELECT x, symbol FROM t ORDER BY symbol LIMIT 3",
        "SELECT DISTINCT symbol, # AS x FROM db.bars",
        "SELECT symbol, # AS x, COUNT(*) AS n FROM db.bars GROUP BY symbol",
        "SELECT MIN(x) AS a, COUNT(x) AS b FROM (SELECT # AS x FROM db.bars) AS t",
        "SELECT # AS x UNION ALL SELECT # AS x",
        "VALUES (1, #), (2, #)",
        "SELECT b.symbol, t.x FROM db.bars AS b LEFT JOIN (SELECT symbol, # AS x FROM db.bars) AS t ON b.symbol = t.symbol",
        "SELECT symbol FROM db.bars WHERE volume IN (SELECT CAST(# AS BIGINT) FROM db.bars)",
      })
  void a_bare_null_has_the_plan_of_one_cast_to_an_integer(String sql) {
    assertThat(plan(sql.replace("#", "NULL"))).isEqualTo(plan(sql.replace("#", "CAST(NULL AS INTEGER)")));
  }

  /** A {@code UNION}, and an {@code IN}, give the column the type on their other side. */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "SELECT symbol, # AS x FROM db.bars UNION ALL SELECT symbol, symbol FROM db.bars",
        "SELECT symbol FROM db.bars WHERE symbol IN (SELECT # FROM db.bars)",
        "SELECT symbol FROM db.bars WHERE symbol NOT IN (SELECT # FROM db.bars)",
        "SELECT symbol FROM db.bars WHERE symbol = ANY (SELECT # FROM db.bars)",
      })
  void a_null_beside_a_column_of_text_is_text(String sql) {
    assertThat(plan(sql.replace("#", "NULL"))).isEqualTo(plan(sql.replace("#", "CAST(NULL AS VARCHAR)")));
  }

  /** The column is an INTEGER as it leaves its query, and a use outside still reads a bare NULL. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '"',
      value = {
        "x || 'a'; VARCHAR",
        "COALESCE(x, symbol); VARCHAR",
        "CAST(x AS DATE); DATE",
        "x + 1.5; DECIMAL",
        "x = symbol; BOOLEAN",
        "x; INTEGER",
      })
  void a_use_gives_the_null_the_type_it_needs(String use, String type) {
    var row = planned("SELECT " + use + " AS y FROM (SELECT DISTINCT symbol, NULL AS x FROM db.bars) AS t").getRowType();

    assertThat(row.getFieldList().get(0).getType().getSqlTypeName()).hasToString(type);
  }

  /** What is bound may be something else, so the expression is not a NULL. */
  @ParameterizedTest
  @ValueSource(strings = {"COALESCE(?, NULL)", "NULLIF(?, NULL)", "CASE WHEN volume > 1 THEN ? END", "? = NULL"})
  void a_parameter_that_only_a_null_gives_a_type_is_refused(String expression) {
    assertThatThrownBy(() -> plan("SELECT " + expression + " AS x FROM db.bars"))
        .hasStackTraceContaining("Illegal use of dynamic parameter");
  }

  /** The subquery may give two rows, which is an error that a NULL in its place would hide. */
  @Test
  void an_untyped_expression_over_a_subquery_is_refused_by_name() {
    assertThatThrownBy(
            () -> plan("SELECT COALESCE((SELECT NULL FROM db.bars), NULL) AS x FROM db.bars"))
        .hasStackTraceContaining("an expression over a subquery or a parameter, of the type of a bare NULL")
        .hasStackTraceContaining("CAST(NULL AS INTEGER)");
  }

  private static String plan(String sql) {
    return RelOptUtil.toString(planned(sql));
  }

  private static RelNode planned(String sql) {
    var catalog =
        new CatalogRegistry()
            .register(
                TestCatalogs.withRemote(
                    "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.postgresProfile()));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      return pipeline.plan(sql, false).physical();
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }
}
