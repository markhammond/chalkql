package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Expr;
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
import com.google.protobuf.Message;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.Timeout;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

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

  /**
   * The test keeps that type in a select list, whose types Calcite infers again as it converts the
   * statement (F493): every use in the plan reads the type the plan declares for it.
   */
  @Test
  void a_test_in_a_select_list_keeps_the_type_it_took() {
    for (String sql :
        List.of(
            "SELECT ? IS NULL AS o, trade_count + ? AS e FROM bars",
            "SELECT ? IS NULL AS o FROM bars WHERE trade_count = ?",
            "SELECT *, ? IS NOT NULL AS o FROM bars WHERE trade_count = ?",
            "SELECT CASE WHEN ? IS NULL THEN trade_count ELSE ? END AS e FROM bars",
            "SELECT SUM(CASE WHEN ? IS NULL THEN trade_count ELSE ? END) AS e FROM bars",
            "SELECT o FROM (SELECT ? IS NULL AS o, trade_count = ? AS e FROM bars) AS q WHERE e",
            "WITH q AS (SELECT ? IS NULL AS o, trade_count = ? AS e FROM bars) SELECT o FROM q WHERE e",
            "SELECT ? IS NULL AS o FROM bars WHERE trade_count = ? UNION ALL SELECT TRUE FROM bars")) {
      assertThat(types(sql, 0, 0)).as(sql).containsExactly("I32", "I32");
    }
    assertThat(types("SELECT ? IS NULL AS o, ts > ? AS e FROM bars", 0, 0))
        .containsExactly("TIMESTAMP", "TIMESTAMP");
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

  /**
   * In a select list too, and one {@code ?} has one type though a rewrite writes it twice: beside a
   * use of another type it keeps the one {@code COALESCE} gives it.
   */
  @Test
  void a_parameter_in_coalesce_has_one_type_wherever_it_stands() {
    assertThat(types("SELECT COALESCE(?, trade_count) AS e FROM bars")).containsExactly("I32");
    assertThat(types("SELECT DISTINCT COALESCE(?, ts) AS e FROM bars")).containsExactly("TIMESTAMP");
    assertThat(types("SELECT COALESCE(?, trade_count) AS e FROM bars WHERE \"close\" = ?", 0, 0))
        .containsExactly("I32", "FP64");
    assertThat(
            types("SELECT symbol FROM bars WHERE \"close\" = ? OR COALESCE(?, trade_count) = 3", 0, 0))
        .containsExactly("FP64", "I32");
  }

  // ---- ORDER BY ----

  /** An expression to sort by types its parameters, as one in WHERE does (F494). */
  @Test
  void a_parameter_in_order_by_takes_its_type_from_beside_it() {
    assertThat(types("SELECT symbol FROM bars ORDER BY trade_count + ?")).containsExactly("I32");
    assertThat(types("SELECT symbol FROM bars ORDER BY COALESCE(?, ts) DESC, symbol"))
        .containsExactly("TIMESTAMP");
    assertThat(
            types(
                "SELECT symbol FROM bars ORDER BY CASE WHEN ? IS NULL THEN trade_count ELSE ? END", 0, 0))
        .containsExactly("I32", "I32");
    assertThat(types("SELECT symbol, trade_count AS n FROM bars ORDER BY n * ? NULLS LAST"))
        .containsExactly("I32");
    assertThat(
            types("SELECT symbol FROM bars UNION ALL SELECT symbol FROM bars ORDER BY symbol = ?"))
        .containsExactly("STRING");
  }

  /** Alone, it has nothing to take a type from, and the refusal says what to write. */
  @Test
  void a_parameter_that_is_all_there_is_to_sort_by_is_refused() {
    assertThatThrownBy(() -> types("SELECT symbol FROM bars ORDER BY ?"))
        .hasRootCauseMessage("Illegal use of dynamic parameter");
  }

  // ---- GROUP BY ----

  /** An expression with a repeated parameter is the one it is grouped by, wherever it stands (F495). */
  @Test
  void an_expression_with_a_repeated_parameter_is_found_among_the_grouped() {
    assertThat(
            types(
                "SELECT COALESCE(?, trade_count) AS e, COUNT(*) AS n FROM bars"
                    + " GROUP BY COALESCE(?, trade_count) ORDER BY COALESCE(?, trade_count)",
                0, 0, 0))
        .containsExactly("I32", "I32", "I32");
    assertThat(
            types(
                "SELECT symbol, trade_count + ? AS e, COUNT(*) AS n FROM bars"
                    + " GROUP BY ROLLUP(symbol, trade_count + ?) HAVING 3 < trade_count + ?",
                0, 0, 0))
        .containsExactly("I32", "I32", "I32");
  }

  // ---- arithmetic ----

  /**
   * A parameter in arithmetic takes the type of the number beside it, whatever stands around the
   * arithmetic (F436). Each of these was refused, though {@code 100 < trade_count * ?} was not.
   */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "trade_count * ? > 100",
        "? + trade_count > 1",
        "trade_count / ? <> 2",
        "MOD(trade_count, ?) = 1",
        "trade_count + ? BETWEEN 1 AND 3",
        "trade_count + ? IN (1, 3)",
        "trade_count + ? IN (SELECT trade_count FROM bars)",
        "trade_count * ? = ANY (SELECT trade_count FROM bars)",
        "trade_count * ? > (SELECT MAX(trade_count) FROM bars)",
        "ABS(trade_count - ?) < 3",
        "(trade_count - ?) * 2 > 5",
        "-(trade_count * ?) < 5",
        "CAST(trade_count * ? AS BIGINT) > 100",
        "COALESCE(trade_count * ?, 0) > 5",
        "GREATEST(trade_count * ?, 5) > 5",
        "CASE WHEN trade_count * ? > 5 THEN 1 ELSE 0 END = 1",
        "CASE WHEN ? < 0 THEN \"close\" END >= 1",
        "(trade_count * ?, trade_count) > (3, 4)",
        "NOT (trade_count * ? > 1)",
      })
  void a_parameter_in_arithmetic_takes_the_type_beside_it(String condition) {
    assertThat(types("SELECT symbol FROM bars WHERE " + condition)).containsExactly("I32");
    assertThat(types("SELECT " + condition + " AS e FROM bars")).containsExactly("I32");
    assertThat(types("SELECT symbol FROM bars ORDER BY " + condition)).containsExactly("I32");
  }

  /** Around an aggregate, within one, in a join, and in a window. */
  @Test
  void a_parameter_in_arithmetic_is_typed_in_every_clause() {
    assertThat(types("SELECT symbol FROM bars GROUP BY symbol HAVING SUM(trade_count) * ? > ?"))
        .containsExactly("I64", "I64");
    assertThat(types("SELECT SUM(trade_count * ? + 1) AS e FROM bars")).containsExactly("I32");
    assertThat(types("SELECT COUNT(*) FILTER (WHERE trade_count * ? > 3) AS e FROM bars"))
        .containsExactly("I32");
    assertThat(types("SELECT SUM(trade_count * ? + 1) OVER (PARTITION BY symbol) AS e FROM bars"))
        .containsExactly("I32");
    assertThat(
            types("SELECT a.symbol FROM bars a JOIN bars b ON a.trade_count * ? = b.trade_count"))
        .containsExactly("I32");
  }

  /** Each parameter's type is from beside it, not from the far side of the comparison. */
  @Test
  void a_parameter_in_arithmetic_takes_no_type_from_across_the_comparison() {
    assertThat(types("SELECT symbol FROM bars WHERE trade_count * ? > \"close\" + ?"))
        .containsExactly("I32", "FP64");
    assertThat(types("SELECT symbol FROM bars WHERE \"close\" * ? > trade_count"))
        .containsExactly("FP64");
    assertThat(types("SELECT symbol FROM bars WHERE trade_count * CAST(? AS DOUBLE) > 100"))
        .containsExactly("FP64");
    assertThat(types("SELECT symbol FROM bars WHERE CAST(? AS DOUBLE) * ? > 100"))
        .containsExactly("FP64", "FP64");
    assertThat(types("SELECT symbol FROM bars WHERE ? - INTERVAL '6' HOUR <= ts"))
        .containsExactly("TIMESTAMP");
    assertThat(
            types("SELECT symbol FROM bars WHERE ts + trade_count * ? * INTERVAL '1' DAY > ts"))
        .containsExactly("I32");
  }

  /** Where a sign or an interval stands beside the parameter, a CAST says what it is. */
  @Test
  void a_cast_types_a_parameter_beside_a_sign_or_an_interval() {
    assertThat(types("SELECT symbol FROM bars WHERE -CAST(? AS INTEGER) + trade_count > 1"))
        .containsExactly("I32");
    assertThat(
            types("SELECT symbol FROM bars WHERE ts + CAST(? AS INTEGER) * INTERVAL '1' DAY > ts"))
        .containsExactly("I32");
  }

  /** Nothing beside either says what it is, and the comparison may be of another type. */
  @ParameterizedTest
  @ValueSource(strings = {"? * ? > trade_count", "trade_count < ? + ?", "ABS(?) > 3"})
  void parameters_alone_in_arithmetic_are_refused(String condition) {
    assertThatThrownBy(() -> types("SELECT symbol FROM bars WHERE " + condition))
        .hasMessageContaining("planning failed");
  }

  /** Each level of a long sum is looked into once. Twice would be 2^40 times at the innermost. */
  @Test
  @Timeout(value = 60, threadMode = Timeout.ThreadMode.SEPARATE_THREAD)
  void a_long_sum_is_typed_in_a_step_for_each_term() {
    assertThat(types("SELECT symbol FROM bars WHERE trade_count + ?" + " + 1".repeat(40) + " > 3"))
        .containsExactly("I32");
  }

  /** Two positional parameters may be given two values, so they are not. */
  @Test
  void two_parameters_are_not_one_expression_to_group_by() {
    assertThatThrownBy(
            () -> types("SELECT trade_count + ? AS e FROM bars GROUP BY trade_count + ?"))
        .hasRootCauseMessage("Expression 'trade_count' is not being grouped");
  }

  /**
   * A database is sent such an expression once, in a sub-query, and groups by its name: PostgreSQL
   * and DuckDB take the {@code ?} in SELECT and the one in GROUP BY for two values (F496).
   */
  @Test
  void a_database_groups_by_the_name_of_an_expression_with_a_parameter() {
    assertThat(remote("SELECT DISTINCT COALESCE(?, trade_count) AS e FROM db.bars").getQueryText())
        .isEqualToNormalizingWhitespace(
            "SELECT \"e\" FROM (SELECT COALESCE(?, \"trade_count\") AS \"e\" FROM \"bars\") AS \"t\""
                + " GROUP BY \"e\"");
    assertThat(
            remote(
                    "SELECT trade_count + ? AS e, COUNT(*) AS n FROM db.bars WHERE symbol = ?"
                        + " GROUP BY trade_count + ?",
                    0, 1, 0)
                .getQueryText())
        .containsOnlyOnce("+ ?");
    assertThat(remote("SELECT DISTINCT trade_count + 1 AS e FROM db.bars").getQueryText())
        .doesNotContain("(SELECT");
  }

  /** A function over a date takes the date's type from what it stands beside (F500). */
  @Test
  void a_parameter_in_a_date_function_takes_the_type_it_is_compared_with() {
    for (String call :
        List.of(
            "DATE_TRUNC('month', ?)",
            "FLOOR(? TO DAY)",
            "CEIL(? TO DAY)",
            "TIMESTAMPADD(DAY, 1, ?)",
            "DATE_TRUNC('month', ?) - INTERVAL '1' MONTH",
            "TIMESTAMPADD(DAY, 1, FLOOR(? TO DAY))")) {
      assertThat(types("SELECT symbol FROM bars WHERE ts >= " + call)).as(call).containsExactly("TIMESTAMP");
      assertThat(types("SELECT symbol FROM bars WHERE " + call + " <= ts")).as(call).containsExactly("TIMESTAMP");
      assertThat(types("SELECT symbol FROM bars WHERE CAST(ts AS DATE) >= " + call)).as(call).containsExactly("DATE");
    }
    assertThat(types("SELECT symbol FROM bars WHERE ts >= TIMESTAMPADD(DAY, ?, ?)")).containsExactly("I32", "TIMESTAMP");
  }

  /** TIMESTAMPDIFF counts between two of a kind, whatever its count is compared with. */
  @Test
  void a_parameter_counted_from_takes_the_type_it_is_counted_to() {
    assertThat(types("SELECT TIMESTAMPDIFF(HOUR, ?, ts) AS h FROM bars")).containsExactly("TIMESTAMP");
    assertThat(types("SELECT symbol FROM bars WHERE TIMESTAMPDIFF(HOUR, ts, ?) > 1")).containsExactly("TIMESTAMP");
    assertThat(types("SELECT symbol FROM bars WHERE 1 < TIMESTAMPDIFF(DAY, CAST(ts AS DATE), ?)")).containsExactly("DATE");
    assertThat(types("SELECT symbol FROM bars WHERE TIMESTAMPDIFF(HOUR, ? - INTERVAL '1' DAY, ts) > 1"))
        .containsExactly("TIMESTAMP");
  }

  /** How many digits to keep is a count. */
  @Test
  void a_number_of_digits_is_a_whole_number() {
    assertThat(types("SELECT ROUND(\"close\", ?) AS r, TRUNCATE(\"close\", ?) AS t FROM bars"))
        .containsExactly("I32", "I32");
  }

  /** Nothing beside these says whether the parameter is a date, a timestamp or a time. */
  @Test
  void a_date_function_beside_no_date_needs_a_cast() {
    for (String condition :
        List.of("EXTRACT(HOUR FROM ?) = 1", "YEAR(?) = 2026", "TIMESTAMPDIFF(HOUR, ?, ?) > 1", "FLOOR(? TO DAY) = ?")) {
      assertThatThrownBy(() -> types("SELECT symbol FROM bars WHERE " + condition)).as(condition).isInstanceOf(AssertionError.class);
    }
  }

  /**
   * An expression is the one grouped by wherever it is written again, though Calcite converts a value
   * within it: a NULL to the type of the others, or an integer to a DECIMAL (F497).
   */
  @Test
  void a_converted_expression_is_the_one_grouped_by() {
    for (String e :
        List.of("trade_count IN (3, NULL)", "5 IN (trade_count, NULL)", "trade_count NOT IN (3, NULL)", "trade_count IN (3, 4.5)")) {
      types("SELECT " + e + " AS e, COUNT(*) AS n FROM bars GROUP BY " + e + " ORDER BY " + e + " DESC NULLS LAST");
      types("SELECT COUNT(*) AS n FROM bars GROUP BY " + e + " HAVING " + e + " IS NULL");
      types("SELECT DISTINCT " + e + " AS e FROM bars ORDER BY " + e);
      types("SELECT " + e + " AS e FROM bars GROUP BY ROLLUP(symbol, " + e + ") HAVING " + e + " ORDER BY symbol, " + e);
    }
    assertThatThrownBy(
            () -> types("SELECT COUNT(*) FROM bars GROUP BY trade_count IN (3, NULL) ORDER BY trade_count IN (4, NULL)"))
        .hasRootCauseMessage("Expression 'trade_count' is not being grouped");
    assertThatThrownBy(() -> types("SELECT COUNT(*) FROM bars GROUP BY symbol HAVING trade_count IN (3, NULL)"))
        .hasRootCauseMessage("Expression 'trade_count' is not being grouped");
  }

  // ---- helpers ----

  private static List<String> types(String sql, Integer... sameAs) {
    List<String> types = new ArrayList<>();
    Plan plan = plan(TestCatalogs.declared(), sql, List.of(sameAs));
    for (Type type : plan.getParameterTypesList()) {
      types.add(type.getKind().name().substring("TYPE_KIND_".length()));
    }
    for (Expr use : uses(plan)) {
      assertThat(use.getType().getKind())
          .as("parameter %s in: %s", use.getParam().getIndex(), sql)
          .isEqualTo(plan.getParameterTypes(use.getParam().getIndex()).getKind());
    }
    return types;
  }

  /** Every expression of the plan that reads a parameter, wherever it stands. */
  private static List<Expr> uses(Message message) {
    List<Expr> found = new ArrayList<>();
    if (message instanceof Expr expr && expr.getKindCase() == Expr.KindCase.PARAM) {
      found.add(expr);
    }
    for (Object value : message.getAllFields().values()) {
      for (Object one : value instanceof List<?> list ? list : List.of(value)) {
        if (one instanceof Message inner) {
          found.addAll(uses(inner));
        }
      }
    }
    return found;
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
