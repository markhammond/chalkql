package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.StringCollation;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.InvalidCatalogException;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import org.junit.jupiter.api.Test;

/**
 * Design 88: where a source's string equality is byte-wise though its order follows a locale, as
 * PostgreSQL's is under any deterministic collation, equality, {@code IN}, joins on string keys,
 * grouping and {@code DISTINCT} are sent and ordering stays; and a column whose source treats its
 * strings otherwise (F326) keeps every string operation on it here.
 *
 * <p>No database is involved: what is asserted is whether each operation stayed in Chalk.
 */
class StringEqualityPushdownTest {

  private static String plan(SourceCapabilities capabilities, DialectProfile profile, String sql) {
    return plan(TestCatalogs.withRemote("db", capabilities, profile), sql);
  }

  private static String plan(CatalogContext catalog, String sql) {
    RegisteredCatalog registered = new CatalogRegistry().register(catalog);
    try (PlannerPipeline pipeline = PlannerPipeline.create(registered, PushdownPolicy.full())) {
      return pipeline.plan(sql, true).physicalPlanText();
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static SourceCapabilities full() {
    return TestCatalogs.fullSqlCapabilities().build();
  }

  /** The PostgreSQL preset: a locale collation whose equality and LIKE are Chalk's. */
  private static DialectProfile postgres() {
    return TestCatalogs.postgresProfile();
  }

  private static DialectProfile postgresWithoutTheClaim() {
    return postgres().toBuilder().setEqualityMatchesCodePoints(false).build();
  }

  /** {@code customer.c_name} marked as a column its source treats otherwise. */
  private static CatalogContext withMarkedName(DialectProfile profile) {
    CatalogContext.Builder catalog = TestCatalogs.withRemote("db", full(), profile).toBuilder();
    for (int s = 0; s < catalog.getSchemasCount(); s++) {
      chalk.ir.v1.Schema.Builder schema = catalog.getSchemasBuilder(s);
      if (!schema.getName().equals("db")) {
        continue;
      }
      for (int t = 0; t < schema.getTablesCount(); t++) {
        chalk.ir.v1.Table.Builder table = schema.getTablesBuilder(t);
        if (!table.getName().equals("customer")) {
          continue;
        }
        for (int c = 0; c < table.getColumnsCount(); c++) {
          if (table.getColumns(c).getName().equals("c_name")) {
            table.setColumns(c, table.getColumns(c).toBuilder().setStringsDifferInSource(true));
          }
        }
      }
    }
    return catalog.build();
  }

  // ------------------------------------------------------------- equality, under the claim

  @Test
  void string_equality_and_inequality_are_sent() {
    assertThat(plan(full(), postgres(), "SELECT c_name FROM db.customer WHERE c_mktsegment = 'BUILDING'"))
        .doesNotContain("ChalkFilter");
    assertThat(plan(full(), postgres(), "SELECT c_name FROM db.customer WHERE c_mktsegment <> 'BUILDING'"))
        .doesNotContain("ChalkFilter");
  }

  @Test
  void a_string_in_list_is_sent() {
    assertThat(
            plan(
                full(),
                postgres(),
                "SELECT c_name FROM db.customer WHERE c_mktsegment IN ('BUILDING', 'MACHINERY')"))
        .doesNotContain("ChalkFilter");
  }

  @Test
  void a_join_on_string_keys_is_sent() {
    String plan =
        plan(
            full(),
            postgres(),
            "SELECT c.c_custkey, s.s_suppkey FROM db.customer c JOIN db.supplier s ON c.c_name = s.s_name");

    assertThat(plan).contains("SourceJoin").doesNotContain("ChalkHashJoin");
  }

  @Test
  void grouping_distinct_and_a_distinct_count_over_strings_are_sent() {
    assertThat(plan(full(), postgres(), "SELECT c_mktsegment, COUNT(*) FROM db.customer GROUP BY c_mktsegment"))
        .contains("SourceAggregate");
    assertThat(plan(full(), postgres(), "SELECT DISTINCT c_mktsegment FROM db.customer"))
        .contains("SourceAggregate");
    assertThat(plan(full(), postgres(), "SELECT COUNT(DISTINCT c_mktsegment) FROM db.customer"))
        .contains("SourceAggregate");
  }

  // ------------------------------------------------------------- order, which still stays

  @Test
  void an_order_between_strings_stays() {
    assertThat(plan(full(), postgres(), "SELECT c_name FROM db.customer WHERE c_mktsegment > 'B'"))
        .contains("ChalkFilter");
    assertThat(
            plan(
                full(),
                postgres(),
                "SELECT c_name FROM db.customer WHERE c_mktsegment BETWEEN 'A' AND 'C'"))
        .contains("ChalkFilter");
    assertThat(plan(full(), postgres(), "SELECT c_name FROM db.customer ORDER BY c_name"))
        .doesNotContain("SourceSort");
    assertThat(plan(full(), postgres(), "SELECT MIN(c_name) FROM db.customer"))
        .doesNotContain("SourceAggregate");
  }

  // ------------------------------------------------------------- without the claim

  @Test
  void without_the_claim_string_equality_stays_as_it_did() {
    DialectProfile locale = postgresWithoutTheClaim();

    assertThat(plan(full(), locale, "SELECT c_name FROM db.customer WHERE c_mktsegment = 'BUILDING'"))
        .contains("ChalkFilter");
    assertThat(plan(full(), locale, "SELECT c_mktsegment, COUNT(*) FROM db.customer GROUP BY c_mktsegment"))
        .doesNotContain("SourceAggregate");
  }

  @Test
  void the_claim_beside_a_case_insensitive_collation_is_refused() {
    DialectProfile contradicts =
        postgres().toBuilder()
            .setStringCollation(StringCollation.STRING_COLLATION_CASE_INSENSITIVE)
            .setLikeMatchesCodePoints(false)
            .build();
    SourceCapabilities.Builder noLike = TestCatalogs.fullSqlCapabilities();
    java.util.List<chalk.ir.v1.PredicateShape> shapes =
        new java.util.ArrayList<>(noLike.getPushablePredicatesList());
    shapes.remove(chalk.ir.v1.PredicateShape.PREDICATE_SHAPE_LIKE);
    shapes.remove(chalk.ir.v1.PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX);
    SourceCapabilities capabilities = noLike.clearPushablePredicates().addAllPushablePredicates(shapes).build();
    assertThatThrownBy(
            () -> new CatalogRegistry().register(TestCatalogs.withRemote("db", capabilities, contradicts)))
        .isInstanceOf(InvalidCatalogException.class)
        .hasMessageContaining("equality_matches_code_points");
  }

  // ------------------------------------------------------------- a marked column (F326)

  @Test
  void every_string_operation_on_a_marked_column_stays() {
    CatalogContext catalog = withMarkedName(TestCatalogs.duckDbProfile());

    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name = 'Customer#000000001'"))
        .contains("ChalkFilter");
    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name LIKE 'Customer%'"))
        .contains("ChalkFilter");
    assertThat(plan(catalog, "SELECT UPPER(c_name) FROM db.customer")).doesNotContain("SourceProject(EXPR");
    assertThat(plan(catalog, "SELECT c_name, COUNT(*) FROM db.customer GROUP BY c_name"))
        .doesNotContain("SourceAggregate");
    assertThat(plan(catalog, "SELECT c_name FROM db.customer ORDER BY c_name")).doesNotContain("SourceSort");
    assertThat(
            plan(
                catalog,
                "SELECT c.c_custkey FROM db.customer c JOIN db.supplier s ON c.c_name = s.s_name"))
        .doesNotContain("SourceJoin");
  }

  @Test
  void a_marked_column_is_still_read_and_counted_and_other_conditions_still_go() {
    CatalogContext catalog = withMarkedName(TestCatalogs.duckDbProfile());

    assertThat(plan(catalog, "SELECT c_name FROM db.customer WHERE c_custkey = 1"))
        .contains("SourceFilter")
        .doesNotContain("ChalkFilter");
    assertThat(plan(catalog, "SELECT COUNT(c_name) FROM db.customer")).contains("SourceAggregate");

    String split =
        plan(
            catalog,
            "SELECT c_custkey FROM db.customer WHERE c_custkey < 10 AND c_name = 'Customer#000000001'");
    assertThat(split).contains("SourceFilter").contains("ChalkFilter");
    // The condition on c_name ($1) stays here; the one on c_custkey is sent beneath it.
    assertThat(split.substring(split.indexOf("ChalkFilter"), split.indexOf("SourceToLocalConverter")))
        .contains("=($1, 'Customer#000000001')")
        .doesNotContain("<($");
  }

  @Test
  void a_marked_column_keeps_its_equality_under_the_claim_too() {
    CatalogContext catalog = withMarkedName(postgres());

    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name = 'Customer#000000001'"))
        .contains("ChalkFilter");
    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_mktsegment = 'BUILDING'"))
        .doesNotContain("ChalkFilter");
  }

  // ------------------------------------------------------------- a char(n), within its length (§3.3)

  /** {@code table.column} in schema db marked as a {@code char(padded)}. */
  private static CatalogContext marked(CatalogContext catalog, String table, String column, int padded) {
    CatalogContext.Builder builder = catalog.toBuilder();
    for (int s = 0; s < builder.getSchemasCount(); s++) {
      chalk.ir.v1.Schema.Builder schema = builder.getSchemasBuilder(s);
      if (!schema.getName().equals("db")) {
        continue;
      }
      for (int t = 0; t < schema.getTablesCount(); t++) {
        chalk.ir.v1.Table.Builder found = schema.getTablesBuilder(t);
        if (!found.getName().equals(table)) {
          continue;
        }
        for (int c = 0; c < found.getColumnsCount(); c++) {
          if (found.getColumns(c).getName().equals(column)) {
            found.setColumns(
                c,
                found.getColumns(c).toBuilder().setStringsDifferInSource(true).setPaddedLength(padded));
          }
        }
      }
    }
    return builder.build();
  }

  /** {@code customer.c_name} a {@code char(25)}, and {@code supplier.s_name} a {@code char(names)}. */
  private static CatalogContext chars(int names) {
    return marked(
        marked(TestCatalogs.withRemote("db", full(), postgres()), "customer", "c_name", 25),
        "supplier",
        "s_name",
        names);
  }

  /** 'Customer#000000001' padded to 25 characters, as a char(25) holds it. */
  private static final String PADDED = "Customer#000000001       ";

  @Test
  void a_char_n_compared_within_its_own_length_is_sent() {
    CatalogContext catalog = chars(25);

    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name = '" + PADDED + "'"))
        .doesNotContain("ChalkFilter");
    assertThat(
            plan(
                catalog,
                "SELECT c_custkey FROM db.customer WHERE c_name IN ('" + PADDED + "', '"
                    + PADDED.replace('1', '2') + "')"))
        .doesNotContain("ChalkFilter");
    assertThat(
            plan(
                catalog,
                "SELECT c.c_custkey FROM db.customer c JOIN db.supplier s ON c.c_name = s.s_name"))
        .contains("SourceJoin");
    assertThat(plan(catalog, "SELECT c_name, COUNT(*) FROM db.customer GROUP BY c_name"))
        .contains("SourceAggregate");
    assertThat(plan(catalog, "SELECT COUNT(DISTINCT c_name) FROM db.customer"))
        .contains("SourceAggregate");
    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name LIKE 'Customer%'"))
        .doesNotContain("ChalkFilter");
  }

  @Test
  void a_char_n_against_another_length_an_unpadded_string_or_an_order_stays() {
    CatalogContext catalog = chars(25);

    // A literal of another length: PostgreSQL pads it, Chalk does not.
    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name = 'Customer#000000001'"))
        .contains("ChalkFilter");
    assertThat(
            plan(
                catalog,
                "SELECT c_custkey FROM db.customer WHERE c_name IN ('" + PADDED + "', 'short')"))
        .contains("ChalkFilter");
    // An unmarked string: PostgreSQL compares as text, without the padding.
    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE c_name = c_phone"))
        .contains("ChalkFilter");
    // Its functions, and its order.
    assertThat(plan(catalog, "SELECT c_custkey FROM db.customer WHERE UPPER(c_name) = '" + PADDED + "'"))
        .contains("ChalkFilter");
    assertThat(plan(catalog, "SELECT c_name FROM db.customer ORDER BY c_name")).doesNotContain("SourceSort");
    assertThat(plan(catalog, "SELECT MAX(c_name) FROM db.customer")).doesNotContain("SourceAggregate");

    // A char(26) beside a char(25): equal values differ by a trailing space here, not there.
    assertThat(
            plan(
                chars(26),
                "SELECT c.c_custkey FROM db.customer c JOIN db.supplier s ON c.c_name = s.s_name"))
        .doesNotContain("SourceJoin");
  }

  @Test
  void a_padded_length_without_the_marker_is_refused() {
    CatalogContext.Builder catalog = TestCatalogs.withRemote("db", full(), postgres()).toBuilder();
    for (int s = 0; s < catalog.getSchemasCount(); s++) {
      chalk.ir.v1.Schema.Builder schema = catalog.getSchemasBuilder(s);
      if (!schema.getName().equals("db")) {
        continue;
      }
      for (int t = 0; t < schema.getTablesCount(); t++) {
        chalk.ir.v1.Table.Builder table = schema.getTablesBuilder(t);
        if (table.getName().equals("customer")) {
          table.setColumns(1, table.getColumns(1).toBuilder().setPaddedLength(25));
        }
      }
    }

    assertThatThrownBy(() -> new CatalogRegistry().register(catalog.build()))
        .isInstanceOf(InvalidCatalogException.class)
        .hasMessageContaining("padded_length");
  }

  @Test
  void a_marker_on_a_column_that_is_not_a_string_is_refused() {
    CatalogContext.Builder catalog = TestCatalogs.withRemote("db", full(), postgres()).toBuilder();
    for (int s = 0; s < catalog.getSchemasCount(); s++) {
      chalk.ir.v1.Schema.Builder schema = catalog.getSchemasBuilder(s);
      if (!schema.getName().equals("db")) {
        continue;
      }
      for (int t = 0; t < schema.getTablesCount(); t++) {
        chalk.ir.v1.Table.Builder table = schema.getTablesBuilder(t);
        if (table.getName().equals("customer")) {
          table.setColumns(0, table.getColumns(0).toBuilder().setStringsDifferInSource(true));
        }
      }
    }

    assertThatThrownBy(() -> new CatalogRegistry().register(catalog.build()))
        .isInstanceOf(InvalidCatalogException.class)
        .hasMessageContaining("strings_differ_in_source");
  }
}
