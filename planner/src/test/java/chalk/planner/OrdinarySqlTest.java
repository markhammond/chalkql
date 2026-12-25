package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.lang.reflect.Method;
import java.util.Set;
import java.util.TreeSet;
import org.apache.calcite.sql.validate.SqlConformance;
import org.apache.calcite.sql.validate.SqlConformanceEnum;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;
import org.junit.jupiter.params.provider.EnumSource;
import org.junit.jupiter.params.provider.ValueSource;

/** D415: ordinary SQL with no library and no dialect, and the levels that still refuse some of it. */
class OrdinarySqlTest {

  /**
   * ChalkQL settles two of a level's answers for the parser and one for the validator. Every other is
   * the level's own, those a later Calcite adds included.
   */
  @ParameterizedTest
  @EnumSource(SqlConformanceEnum.class)
  void a_level_answers_as_calcites_does_but_for_what_chalk_settles(SqlConformanceEnum level)
      throws Exception {
    assertThat(changed(level, SqlConfigs.parser(level).conformance()))
        .isSubsetOf("isBangEqualAllowed", "isPercentRemainderAllowed");
    assertThat(changed(level, SqlConfigs.validator(level).conformance()))
        .isEqualTo(level == SqlConformanceEnum.BABEL ? Set.of("isNonStrictGroupBy") : Set.of());
    assertThat(SqlConfigs.parser(level).conformance()).hasToString(level.name());
  }

  private static Set<String> changed(SqlConformance level, SqlConformance read) throws Exception {
    Set<String> changed = new TreeSet<>();
    for (Method method : SqlConformance.class.getMethods()) {
      if (method.getParameterCount() == 0
          && !java.lang.reflect.Modifier.isStatic(method.getModifiers())
          && !method.invoke(level).equals(method.invoke(read))) {
        changed.add(method.getName());
      }
    }
    return changed;
  }

  @ParameterizedTest
  @CsvSource({
    "DEFAULT, true, true",
    "LENIENT, true, true",
    "BABEL, true, true",
    "PRAGMATIC_99, true, true",
    "PRAGMATIC_2003, true, true",
    "SQL_SERVER_2008, true, true",
    "MYSQL_5, true, true",
    "BIG_QUERY, true, true",
    "ORACLE_10, true, false",
    "ORACLE_12, true, false",
    "STRICT_92, false, false",
    "STRICT_99, false, false",
    "STRICT_2003, false, false",
  })
  void bang_equal_and_percent_are_read_but_where_the_level_is_strict_or_the_database_has_none(
      SqlConformanceEnum level, boolean bang, boolean percent) {
    SqlConformance read = SqlConfigs.parser(level).conformance();
    assertThat(read.isBangEqualAllowed()).isEqualTo(bang);
    assertThat(read.isPercentRemainderAllowed()).isEqualTo(percent);
  }

  /** A name given after AS is not one written in a text or a comment. */
  @ParameterizedTest
  @ValueSource(strings = {
    "SELECT year FROM db.customer WHERE c_name = 'AS year'",
    "SELECT year FROM db.customer -- AS year",
    "SELECT year /* c_name AS year */ FROM db.customer",
  })
  void a_reserved_word_given_nowhere_is_refused(String sql) {
    assertThatThrownBy(() -> plan(sql)).hasStackTraceContaining("'year' is a reserved word");
  }

  /** The text is searched whole, however long a literal it holds and whatever a quoted name holds. */
  @Test
  void a_name_is_found_past_a_long_text_and_an_apostrophe() {
    String text = "x''".repeat(50_000);
    assertThat(plan("SELECT o.year, '" + text + "' AS \"it's $1\" FROM (SELECT c_custkey AS year FROM db.customer) AS o"))
        .contains("SENT: ");
  }

  @Test
  void any_value_is_planned_as_the_least() {
    assertThat(plan("SELECT ANY_VALUE(c_name) AS n FROM db.customer"))
        .contains("MIN(")
        .doesNotContain("ANY_VALUE(");
  }

  @Test
  void a_unit_that_is_no_unit_is_refused_by_name() {
    assertThatThrownBy(() -> plan("SELECT DATE_TRUNC('fortnight', DATE '2024-01-01') AS d FROM db.customer"))
        .hasMessageContaining("DATE_TRUNC to 'fortnight'");
  }

  /** F347: a constant argument is found where the database makes it a column of its own query. */
  @Test
  void a_separator_is_found_below_a_database() {
    assertThat(plan("SELECT STRING_AGG(c_name, ', ') AS n FROM db.customer")).contains("SENT: ");
    assertThat(measure("SELECT STRING_AGG(c_name, ', ' ORDER BY c_custkey) AS n FROM db.customer WHERE c_custkey < 9"))
        .contains("string_value: \", \"");
  }

  private static String measure(String sql) {
    return ir(sql).getRoot().toString();
  }

  private static String plan(String sql) {
    return new Planned(sql).text;
  }

  private static chalk.ir.v1.Plan ir(String sql) {
    return new Planned(sql).ir;
  }

  private static final class Planned {
    private final String text;
    private final chalk.ir.v1.Plan ir;

    Planned(String sql) {
      var registered =
          new CatalogRegistry()
              .register(
                  TestCatalogs.withRemote(
                      "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.duckDbProfile()));
      try (PlannerPipeline pipeline = PlannerPipeline.create(registered, PushdownPolicy.full())) {
        var result = pipeline.plan(sql, true);
        ir =
            new chalk.planner.ir.RelToIr(
                    new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
                    result.physical().getCluster().getRexBuilder(),
                    org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                    chalk.planner.ir.IrVersionGate.current())
                .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
        text = result.physicalPlanText() + "SENT: " + sent(ir.getRoot());
      } catch (RuntimeException refused) {
        throw refused;
      } catch (Exception failure) {
        throw new AssertionError("planning failed for: " + sql, failure);
      }
    }

    private static String sent(chalk.ir.v1.Rel rel) {
      if (rel.hasRemoteQuery()) {
        return rel.getRemoteQuery().getQueryText();
      }
      return IrNodes.inputs(rel).stream().map(Planned::sent).filter(below -> !below.isEmpty()).findFirst().orElse("");
    }
  }
}
