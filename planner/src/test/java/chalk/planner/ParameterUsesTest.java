package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.ir.v1.Type;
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
 * F447: a use that gives a parameter no type takes one from beside it. {@code ? IS NULL} takes the
 * type of the parameter's other uses, a parameter left of {@code IN} the type of the list, and one in
 * {@code COALESCE} the type of the other values; one in a text function is text (F451). Before, {@code @id IS NULL OR id = @id} took text
 * for its first use and refused a number.
 *
 * <p>Each statement is written as the client renders it, one {@code ?} for each place a name stands,
 * with the {@code ?} each repeats.
 */
class ParameterUsesTest {

  // ---- IS NULL ----

  /** The optional filter, whichever half is written first and whatever the column's type. */
  @Test
  void a_tested_parameter_takes_the_type_of_its_other_use() {
    assertThat(types("SELECT symbol FROM bars WHERE ? IS NULL OR trade_count = ?", 0, 0))
        .containsExactly("I32", "I32");
    assertThat(types("SELECT symbol FROM bars WHERE trade_count = ? OR ? IS NULL", 0, 0))
        .containsExactly("I32", "I32");
    assertThat(types("SELECT symbol FROM bars WHERE ? IS NOT NULL AND ts > ?", 0, 0))
        .containsExactly("TIMESTAMP", "TIMESTAMP");
    assertThat(types("SELECT symbol FROM bars WHERE ? IS NULL OR \"close\" > ?", 0, 0))
        .containsExactly("FP64", "FP64");
    assertThat(types("SELECT symbol FROM bars WHERE ? IS NULL OR symbol = ?", 0, 0))
        .containsExactly("STRING", "STRING");
  }

  /** Two filters: each test takes its own parameter's type, not its neighbour's. */
  @Test
  void each_test_takes_its_own_parameters_type() {
    assertThat(
            types(
                "SELECT symbol FROM bars WHERE (? IS NULL OR trade_count >= ?)"
                    + " AND (? IS NULL OR ts < ?)",
                0, 0, 2, 2))
        .containsExactly("I32", "I32", "TIMESTAMP", "TIMESTAMP");
  }

  /** The use that types it may be in a subquery, and the test in the outer query, or the reverse. */
  @Test
  void a_use_in_a_subquery_types_a_test_outside_it() {
    assertThat(
            types(
                "SELECT symbol FROM bars WHERE ? IS NULL OR symbol IN"
                    + " (SELECT symbol FROM bars WHERE trade_count = ?)",
                0, 0))
        .containsExactly("I32", "I32");
    assertThat(
            types(
                "SELECT symbol FROM bars WHERE trade_count = ? AND symbol IN"
                    + " (SELECT symbol FROM bars WHERE ? IS NOT NULL)",
                0, 0))
        .containsExactly("I32", "I32");
  }

  /** Each use that gives the parameter a type keeps it (D408), and the test takes the first's. */
  @Test
  void uses_of_two_types_keep_them_and_the_test_takes_the_first() {
    assertThat(
            types(
                "SELECT symbol FROM bars WHERE ? IS NULL OR trade_count = ? OR \"close\" = ?",
                0, 0, 0))
        .containsExactly("I32", "I32", "FP64");
    assertThat(
            types(
                "SELECT symbol FROM bars WHERE \"close\" = ? OR trade_count = ? OR ? IS NULL",
                0, 0, 0))
        .containsExactly("FP64", "I32", "FP64");
  }

  /** Two positional parameters are two, and a parameter only tested has nothing to take. */
  @Test
  void a_parameter_nothing_else_types_is_text() {
    assertThat(types("SELECT symbol FROM bars WHERE ? IS NULL OR trade_count = ?"))
        .containsExactly("STRING", "I32");
    assertThat(types("SELECT symbol FROM bars WHERE ? IS NULL")).containsExactly("STRING");
  }

  /** One parameter once they share a type, so a source is sent the test beside the comparison. */
  @Test
  void a_database_is_sent_one_parameter() {
    RemoteQuery query =
        remote("SELECT symbol FROM db.bars WHERE ? IS NULL OR trade_count = ?", 0, 0);

    assertThat(query.getQueryText()).contains("IS NULL").contains("\"trade_count\" = ");
    assertThat(query.getParametersList())
        .extracting(parameter -> parameter.getParam().getIndex())
        .containsOnly(0);
  }

  // ---- IN ----

  /** The type of a list's values, a query's column, or both a column and a constant. */
  @Test
  void a_parameter_left_of_in_takes_the_type_of_the_list() {
    assertThat(types("SELECT symbol FROM bars WHERE ? IN (1, 2)")).containsExactly("I32");
    assertThat(types("SELECT symbol FROM bars WHERE ? NOT IN ('', 'any')")).containsExactly("STRING");
    assertThat(types("SELECT symbol FROM bars WHERE ? IN (NULL, trade_count, 5)"))
        .containsExactly("I32");
    assertThat(types("SELECT symbol FROM bars WHERE ? IN (ts, ?)"))
        .containsExactly("TIMESTAMP", "TIMESTAMP");
    assertThat(types("SELECT symbol FROM bars WHERE ? IN (SELECT trade_count FROM bars)"))
        .containsExactly("I32");
  }

  /** With parameters alone on both sides nothing says what any is, and the refusal says so. */
  @Test
  void a_parameter_in_a_list_of_parameters_is_refused_as_untyped() {
    assertThatThrownBy(() -> types("SELECT symbol FROM bars WHERE ? IN (?, ?)"))
        .hasStackTraceContaining("Illegal use of dynamic parameter")
        .satisfies(
            error -> assertThat(error.getCause().toString()).doesNotContain("SqlNodeList"));
    assertThat(types("SELECT symbol FROM bars WHERE CAST(? AS INTEGER) IN (?, ?)"))
        .containsExactly("I32", "I32", "I32");
  }

  // ---- COALESCE ----

  /** The other way to write an optional filter; and the parameter is still one, though it is copied. */
  @Test
  void a_parameter_in_coalesce_takes_the_type_of_the_other_values() {
    assertThat(types("SELECT symbol FROM bars WHERE trade_count = COALESCE(?, trade_count)"))
        .containsExactly("I32");
    assertThat(types("SELECT symbol FROM bars WHERE COALESCE(?, ts) = ts"))
        .containsExactly("TIMESTAMP");
    assertThat(types("SELECT symbol FROM bars WHERE COALESCE(?, 0) = 0 OR trade_count = ?", 0, 0))
        .containsExactly("I32", "I32");
    assertThat(types("SELECT symbol FROM bars WHERE symbol = COALESCE(?, ?, symbol) AND ts > ?"))
        .containsExactly("STRING", "STRING", "TIMESTAMP");
  }

  // ---- text functions and NULLIF ----

  /** F451: a text function gives its parameter text, wherever the function stands. */
  @Test
  void a_parameter_in_a_text_function_is_text() {
    for (String where :
        List.of(
            "symbol = UPPER(?)",
            "symbol = LOWER(TRIM(?))",
            "UPPER(?) = symbol",
            "symbol = TRIM(BOTH ? FROM symbol)",
            "symbol = LTRIM(RTRIM(?))",
            "CHAR_LENGTH(?) = 3",
            "symbol = REPLACE(symbol, ?, '')",
            "POSITION(? IN symbol) > 0",
            "STARTS_WITH(symbol, ?)",
            "symbol = ? || 'USDT'",
            "symbol LIKE ? || '%'",
            "symbol NOT LIKE '%' || LOWER(?) || '%'",
            "symbol = COALESCE(UPPER(?), 'BTCUSDT')")) {
      assertThat(types("SELECT ts FROM bars WHERE " + where)).as(where).containsExactly("STRING");
    }

    assertThat(types("SELECT UPPER(?) AS x FROM bars")).containsExactly("STRING");
    assertThat(types("SELECT ts FROM bars WHERE ? LIKE ?")).containsExactly("STRING", "STRING");
  }

  /** Where a text function counts characters, the parameter is a whole number. */
  @Test
  void a_parameter_that_counts_characters_is_a_whole_number() {
    assertThat(types("SELECT ts FROM bars WHERE SUBSTRING(?, ?, ?) = symbol"))
        .containsExactly("STRING", "I32", "I32");
  }

  /** {@code NULLIF} types its parameter as its comparison does, under arithmetic too. */
  @Test
  void a_parameter_in_nullif_takes_the_type_it_is_compared_with() {
    assertThat(types("SELECT ts FROM bars WHERE trade_count = NULLIF(?, 0)")).containsExactly("I32");
    assertThat(types("SELECT ts FROM bars WHERE symbol = NULLIF(?, '')")).containsExactly("STRING");
    assertThat(types("SELECT ts FROM bars WHERE \"close\" / NULLIF(?, 0) > 1"))
        .containsExactly("I32");
    assertThat(types("SELECT ts FROM bars WHERE COALESCE(NULLIF(?, 0e0), 1) > \"close\""))
        .containsExactly("FP64");
    assertThat(types("SELECT ts FROM bars WHERE \"close\" / CASE WHEN ? = 0 THEN 1 ELSE 2 END > 1"))
        .containsExactly("I32");
  }

  /** A test for NULL takes text from a text function, as from any other use. */
  @Test
  void a_test_takes_its_type_from_a_text_function() {
    assertThat(types("SELECT ts FROM bars WHERE ? IS NULL OR symbol LIKE ? || '%'", 0, 0))
        .containsExactly("STRING", "STRING");
  }

  /** A function over numbers takes any of them, so it says nothing of its parameter. */
  @Test
  void a_function_over_numbers_gives_no_type() {
    assertThatThrownBy(() -> types("SELECT ts FROM bars WHERE trade_count = ABS(?)"))
        .hasStackTraceContaining("Illegal use of dynamic parameter");
  }

  // ---- helpers ----

  private static List<String> types(String sql, Integer... sameAs) {
    List<String> types = new ArrayList<>();
    for (Type type : plan(TestCatalogs.declared(), sql, List.of(sameAs)).getParameterTypesList()) {
      types.add(type.getKind().name().substring("TYPE_KIND_".length()));
    }
    return types;
  }

  private static RemoteQuery remote(String sql, Integer... sameAs) {
    CatalogContext catalog =
        TestCatalogs.withRemote(
            "db",
            TestCatalogs.fullSqlCapabilities().build(),
            TestCatalogs.postgresProfile());
    List<RemoteQuery> found = new ArrayList<>();
    collect(plan(catalog, sql, List.of(sameAs)).getRoot(), found);
    assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
    return found.get(0);
  }

  private static Plan plan(CatalogContext context, String sql, List<Integer> sameAs) {
    RegisteredCatalog catalog = new CatalogRegistry().register(context);
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false, List.of(), sameAs);
      return new RelToIr(
              new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
              result.physical().getCluster().getRexBuilder(),
              org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
              IrVersionGate.current())
          .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static void collect(Rel rel, List<RemoteQuery> into) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      into.add(rel.getRemoteQuery());
      return;
    }
    for (Rel input : IrNodes.inputs(rel)) {
      collect(input, into);
    }
  }
}
