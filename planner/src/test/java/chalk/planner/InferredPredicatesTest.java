package chalk.planner;

import static chalk.planner.TestCatalogs.column;
import static chalk.planner.TestCatalogs.nullable;
import static chalk.planner.TestCatalogs.type;
import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.QueryLanguage;
import chalk.ir.v1.Schema;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.SourceKind;
import chalk.ir.v1.Table;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.ir.v1.UniqueKey;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.diag.HepTransformations;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * What one side of a join must satisfy is put on the other side too, and planning ends (F562, F457).
 *
 * <p>Where one key could be null and the other could not, the condition was put on both sides again
 * and again, for ever. Which conditions did it depended on whether Calcite types them by what they
 * read: {@code LIKE} on two tables, and {@code IN} and {@code BETWEEN} on three. So each condition is
 * tried over each join, with each table's key required and not.
 *
 * <p>Every assertion is on the number of times a rule fired, and never on time: a run that would not
 * end is stopped at {@link #BUDGET}.
 */
class InferredPredicatesTest {
  /** The statements here come to 60 at most. One that doesn't end reaches any number. */
  private static final int BUDGET = 300;

  private static final List<String> JOINS =
      List.of(
          "SELECT a.id FROM a JOIN b ON b.k = a.k WHERE ",
          "SELECT a.id FROM a JOIN b ON b.k = a.k AND b.n = a.n WHERE ",
          "SELECT a.id FROM a LEFT JOIN b ON b.k = a.k WHERE ",
          "SELECT a.id FROM a JOIN b ON b.k = a.k JOIN c ON c.k = b.k WHERE ",
          "SELECT a.id FROM a WHERE a.k IN (SELECT k FROM b) AND ",
          "SELECT a.id FROM a WHERE a.k NOT IN (SELECT k FROM b) AND ",
          "SELECT a.id FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.k = a.k) AND ");

  @ParameterizedTest
  @ValueSource(
      strings = {
        "a.k LIKE 'a%'",
        "a.k NOT LIKE 'a%'",
        "a.k LIKE 'a%' ESCAPE '!'",
        "(a.k LIKE 'a%' OR a.k = 'b')",
        "(a.k LIKE 'a%') IS TRUE",
        "CASE WHEN a.k LIKE 'a%' THEN 1 ELSE 2 END = 1",
        "a.k = 'a'",
        "a.k <> 'a'",
        "a.k < 'a'",
        "a.k IN ('a', 'b')",
        "a.k NOT IN ('a', 'b')",
        "a.k BETWEEN 'a' AND 'c'",
        "a.k IS NOT NULL",
        "a.k IS DISTINCT FROM 'a'",
        "a.k IS NOT DISTINCT FROM 'a'",
        "COALESCE(a.k, 'z') = 'a'",
        "UPPER(a.k) = 'A'",
        "CHAR_LENGTH(a.k) > 2",
        "(a.k, a.n) < ('a', 1)",
        "(a.k, a.n) IN (('a', 1), ('b', 2))"
      })
  void a_condition_on_a_join_key_is_planned(String condition) throws Exception {
    List<String> endless = new ArrayList<>();
    for (int nullable = 0; nullable < 8; nullable++) {
      RegisteredCatalog catalog =
          catalog((nullable & 1) != 0, (nullable & 2) != 0, (nullable & 4) != 0);
      for (String join : JOINS) {
        if (!ends(catalog, join + condition)) {
          endless.add(join + condition);
        }
      }
    }
    assertThat(endless).isEmpty();
  }

  /** The condition is on the other table's key, which is the one that may be null. */
  @Test
  void a_condition_on_the_other_side_s_key_is_planned() throws Exception {
    assertThat(
            ends(
                catalog(false, true, false),
                "SELECT a.id FROM a JOIN b ON b.k = a.k WHERE b.k LIKE 'a%'"))
        .isTrue();
  }

  /** Two lists written out, compared by row, with a NULL in one: the first statement to do it (F457). */
  @ParameterizedTest
  @ValueSource(strings = {"< SOME", "<= SOME", "<> SOME", ">= ALL", "> ALL"})
  void a_row_compared_with_a_written_out_list_is_planned(String comparison) throws Exception {
    assertThat(
            ends(
                catalog(false, false, false),
                "SELECT x FROM (VALUES (1, 5), (CAST(NULL AS INT), 1)) AS t(x, y) WHERE (x, y) "
                    + comparison
                    + " (SELECT a, b FROM (VALUES (2, 0), (3, 1)) AS s(a, b))"))
        .isTrue();
  }

  /** Both tables are read by the condition, and each has it once. */
  @Test
  void the_condition_is_put_on_the_other_side_once() throws Exception {
    for (String join : List.of("JOIN", "LEFT JOIN")) {
      String plan =
          plan(
              catalog(false, true, false),
              "SELECT a.id FROM a " + join + " b ON b.k = a.k WHERE a.k LIKE 'a%'");

      assertThat(plan).containsOnlyOnce("LIKE($1, 'a%')").containsOnlyOnce("LIKE($0, 'a%')");
    }
  }

  /** From the first of three tables to the last, though no condition names those two together. */
  @Test
  void the_condition_reaches_every_table_of_a_chain() throws Exception {
    String plan =
        plan(
            catalog(false, true, false),
            "SELECT a.id FROM a JOIN b ON b.k = a.k JOIN c ON c.k = b.k WHERE a.k LIKE 'a%'");

    assertThat(plan.lines().filter(line -> line.contains("LIKE("))).hasSize(3);
  }

  /** A LEFT JOIN keeps the rows of its left side, so what its right side must satisfy stays there. */
  @Test
  void the_kept_side_of_an_outer_join_takes_no_condition() throws Exception {
    String plan =
        plan(
            catalog(false, true, false),
            "SELECT a.id FROM a LEFT JOIN (SELECT k FROM b WHERE k LIKE 'a%') b ON b.k = a.k");

    assertThat(plan.lines().filter(line -> line.contains("LIKE("))).hasSize(1);
  }

  private static boolean ends(RegisteredCatalog catalog, String sql) throws Exception {
    try (HepTransformations counter = HepTransformations.install(BUDGET);
        PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      try {
        pipeline.plan(sql, false);
        return true;
      } catch (Exception refused) {
        if (counter.total() < BUDGET) {
          throw new AssertionError(sql, refused);
        }
        return false;
      }
    }
  }

  private static String plan(RegisteredCatalog catalog, String sql) throws Exception {
    try (HepTransformations counter = HepTransformations.install(BUDGET);
        PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      String plan = pipeline.plan(sql, true).physicalPlanText();
      assertThat(counter.total()).isLessThan(BUDGET);
      return plan;
    }
  }

  private static RegisteredCatalog catalog(boolean a, boolean b, boolean c) {
    return new CatalogRegistry()
        .register(
            CatalogContext.newBuilder()
                .setContextId("inferred")
                .setEpoch(1)
                .addSchemas(
                    Schema.newBuilder()
                        .setSourceId("mem")
                        .setName("main")
                        .setKind(SourceKind.SOURCE_KIND_LOCAL)
                        .setCapabilities(
                            SourceCapabilities.newBuilder()
                                .setQueryLanguage(QueryLanguage.QUERY_LANGUAGE_NONE)
                                .setSupportsCase(true))
                        .addTables(table("a", a))
                        .addTables(table("b", b))
                        .addTables(table("c", c)))
                .build());
  }

  private static Table table(String name, boolean nullable) {
    return Table.newBuilder()
        .setName(name)
        .setRowCount(100)
        .addColumns(column("id", type(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("k", key(TypeKind.TYPE_KIND_STRING, nullable)))
        .addColumns(column("n", key(TypeKind.TYPE_KIND_I32, nullable)))
        .addUniqueKeys(UniqueKey.newBuilder().addColumns(0))
        .build();
  }

  private static Type key(TypeKind kind, boolean nullable) {
    return nullable ? nullable(kind) : type(kind);
  }
}
