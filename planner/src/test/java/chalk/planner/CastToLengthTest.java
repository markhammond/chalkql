package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.SourceCapabilities;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * F465: a cast the statement writes to {@code VARCHAR(n)} or {@code CHAR(n)} is a cut to its first
 * {@code n} characters. A database measured to cut as Chalk does is sent it as {@code SUBSTRING(x, 1,
 * n)}, whether or not the source declares {@code SUBSTRING}; another is not. {@code LEFT} and {@code
 * RIGHT} of a written length are the same.
 */
class CastToLengthTest {

  private static final String CUT = "$chalk$cut(";

  @ParameterizedTest
  @ValueSource(strings = {"CAST(c_name AS VARCHAR(4))", "CAST(c_name AS CHAR(4))", "CAST(c_name AS CHARACTER VARYING(4))"})
  void a_written_length_cuts(String cast) {
    assertThat(plan(sqlite(), "SELECT " + cast + " AS n FROM db.customer"))
        .contains("SENT: SELECT SUBSTRING(\"c_name\", 1, 4) AS \"n\" FROM");
  }

  @Test
  void a_cast_with_no_length_does_not() {
    assertThat(plan(sqlite(), "SELECT CAST(c_name AS VARCHAR) AS n FROM db.customer"))
        .doesNotContain("SUBSTRING");
  }

  @Test
  void another_type_is_cast_and_then_cut() {
    assertThat(plan(sqlite(), "SELECT CAST(c_custkey AS VARCHAR(3)) AS n FROM db.customer"))
        .contains("SUBSTRING(CAST(\"c_custkey\" AS VARCHAR), 1, 3)");
  }

  @Test
  void a_constant_is_cut_while_planning() {
    assertThat(plan(sqlite(), "SELECT c_name FROM db.customer WHERE c_mktsegment = CAST('BUILDING' AS VARCHAR(5))"))
        .contains("'BUILD'")
        .doesNotContain("BUILDING");
    assertThat(plan(sqlite(), "SELECT c_name FROM db.customer WHERE c_mktsegment = CAST(CAST(1234 AS VARCHAR(3)) AS VARCHAR(2))"))
        .contains("'12'");
  }

  /** Calcite measures a literal in UTF-16 units, so this one is left whole for the executor. */
  @Test
  void a_constant_whose_cut_calcite_would_split_is_left() {
    assertThat(plan(sqlite(), "SELECT c_name FROM db.customer WHERE c_mktsegment = CAST('a\uD83D\uDE00bc' AS VARCHAR(2))"))
        .contains("SUBSTRING('a\uD83D\uDE00bc', 1, 2)");
  }

  @Test
  void a_filter_on_a_cut_is_sent_to_a_database_that_cuts_alike() {
    String sql = "SELECT c_custkey FROM db.customer WHERE CAST(c_mktsegment AS VARCHAR(80)) = 'BUILDING'";

    for (DialectProfile profile :
        new DialectProfile[] {sqlite(), TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile()}) {
      assertThat(plan(profile, sql))
          .as(profile.getDialect())
          .contains("SUBSTRING(\"c_mktsegment\", 1, 80) = 'BUILDING'")
          .doesNotContain("ChalkFilter");
    }
  }

  @Test
  void a_dialect_not_measured_or_a_source_without_substring_is_not_sent_it() {
    String sql = "SELECT c_custkey FROM db.customer WHERE CAST(c_mktsegment AS VARCHAR(80)) = 'BUILDING'";
    DialectProfile ansi = sqlite().toBuilder().setDialect("ansi").build();
    SourceCapabilities without =
        withoutSubstring().toBuilder().addUnsupportedFunctions(FunctionId.FUNCTION_ID_SUBSTRING).build();

    assertThat(plan(withoutSubstring(), ansi, sql)).contains("ChalkFilter").contains(CUT);
    assertThat(plan(without, sqlite(), sql)).contains("ChalkFilter").contains(CUT);
  }

  /** What a statement writes as {@code SUBSTRING} is still the source's to declare. */
  @Test
  void a_written_substring_is_sent_only_by_declaration() {
    assertThat(plan(withoutSubstring(), sqlite(), "SELECT c_custkey FROM db.customer WHERE SUBSTRING(c_name, 1, 4) = 'Cust'"))
        .contains("ChalkFilter");
  }

  /** The planner types the parameter {@code VARCHAR(1)} and casts it; it must not be cut to fit. */
  @Test
  void a_length_the_planner_adds_does_not_cut() {
    assertThat(plan(sqlite(), "SELECT c_custkey FROM db.customer WHERE CAST(c_name AS VARCHAR(1)) = ?"))
        .containsOnlyOnce("SUBSTRING");
  }

  /** F482: a {@code CHAR} without its length is one character long in PostgreSQL. */
  @Test
  void a_char_is_sent_as_varchar() {
    assertThat(plan(TestCatalogs.postgresProfile(), "SELECT CAST(c_custkey AS CHAR) AS n FROM db.customer"))
        .contains("CAST(\"c_custkey\" AS VARCHAR)");
  }

  /** D414: {@code LEFT} is the same cut, and {@code RIGHT} each database's own form. */
  @Test
  void left_and_right_are_sent_where_they_were_measured() {
    String left = "SELECT c_custkey FROM db.customer WHERE LEFT(c_name, 4) = 'Cust'";
    String right = "SELECT c_custkey FROM db.customer WHERE RIGHT(c_name, 4) = '0001'";

    assertThat(plan(sqlite(), left)).contains("SUBSTRING(\"c_name\", 1, 4) = 'Cust'");
    assertThat(plan(sqlite(), right)).contains("SUBSTR(\"c_name\", -4) = '0001'");
    assertThat(plan(TestCatalogs.postgresProfile(), right)).contains("RIGHT(\"c_name\", 4) = '0001'");
    assertThat(plan(TestCatalogs.duckDbProfile(), right)).contains("RIGHT(\"c_name\", 4) = '0001'");
  }

  /** SQLite reads {@code SUBSTR(x, -0)} as the whole text; ANSI and Oracle have no {@code RIGHT}. */
  @Test
  void the_last_characters_stay_where_a_database_would_differ() {
    String right = "SELECT c_custkey FROM db.customer WHERE RIGHT(c_name, 4) = '0001'";

    assertThat(plan(sqlite(), "SELECT RIGHT(c_name, 0) AS n FROM db.customer")).doesNotContain("SENT: SELECT SUBSTR");
    for (String dialect : new String[] {"ansi", "oracle"}) {
      assertThat(plan(sqlite().toBuilder().setDialect(dialect).build(), right))
          .as(dialect)
          .contains("ChalkFilter");
    }
  }

  /** A length read from a row is never sent a start before the first character. */
  @Test
  void a_length_from_a_column_starts_at_the_first_character_or_later() {
    assertThat(plan(sqlite(), "SELECT RIGHT(c_name, CAST(c_custkey AS INTEGER)) AS n FROM db.customer"))
        .contains("CASE(>(CHAR_LENGTH($1), CAST($0):INTEGER");
  }

  /** A binary value is not text: LEFT and RIGHT refuse it rather than read its hexadecimal digits. */
  @Test
  void a_binary_value_is_refused_not_read_as_hexadecimal() {
    for (String call : new String[] {"LEFT(X'ABCDEF', 1)", "RIGHT(X'ABCDEF', 1)", "LEFT(X'ABCDEF', c_custkey)"}) {
      String sql = "SELECT " + call + " AS v FROM db.customer";
      String name = call.substring(0, call.indexOf('('));
      assertThatThrownBy(() -> plan(sqlite(), sql))
          .as(sql)
          .hasStackTraceContaining("Cannot apply '" + name + "'");
    }
  }

  private static DialectProfile sqlite() {
    return TestCatalogs.sqliteProfile();
  }

  private static SourceCapabilities withoutSubstring() {
    return TestCatalogs.fullSqlCapabilities().build();
  }

  private static String plan(DialectProfile profile, String sql) {
    return plan(withoutSubstring(), profile, sql);
  }

  private static String plan(SourceCapabilities capabilities, DialectProfile profile, String sql) {
    var registered = new CatalogRegistry().register(TestCatalogs.withRemote("db", capabilities, profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(registered, PushdownPolicy.full())) {
      var result = pipeline.plan(sql, true);
      var ir =
          new chalk.planner.ir.RelToIr(
                  new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  chalk.planner.ir.IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      return result.physicalPlanText() + "SENT: " + sent(ir.getRoot());
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  /** The SQL the plan sends, or nothing where it sends none. */
  private static String sent(chalk.ir.v1.Rel rel) {
    if (rel.hasRemoteQuery()) {
      return rel.getRemoteQuery().getQueryText();
    }
    for (chalk.ir.v1.Rel input : IrNodes.inputs(rel)) {
      String below = sent(input);
      if (!below.isEmpty()) {
        return below;
      }
    }
    return "";
  }
}
