package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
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
 * Design 93: a column Oracle holds as UTF-16, an {@code NVARCHAR2}, whose equality agrees with
 * Chalk's and whose order doesn't (a character beyond U+FFFF sorts before U+E000 there). Equality is
 * sent over the column as stored, so an index answers it; an order, a search or a function goes
 * through {@code TO_CHAR}, which orders by code point; and a dialect with no such conversion keeps
 * all but equality in Chalk.
 */
class NationalStringsTest {

  /** {@code customer.c_name} marked as held in UTF-16. */
  private static CatalogContext withNationalName(chalk.ir.v1.DialectProfile profile) {
    CatalogContext.Builder catalog =
        TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile).toBuilder();
    for (int s = 0; s < catalog.getSchemasCount(); s++) {
      chalk.ir.v1.Schema.Builder schema = catalog.getSchemasBuilder(s);
      for (int t = 0; t < schema.getTablesCount(); t++) {
        chalk.ir.v1.Table.Builder table = schema.getTablesBuilder(t);
        if (!schema.getName().equals("db") || !table.getName().equals("customer")) {
          continue;
        }
        for (int c = 0; c < table.getColumnsCount(); c++) {
          if (table.getColumns(c).getName().equals("c_name")) {
            table.setColumns(c, table.getColumns(c).toBuilder().setUtf16InSource(true));
          }
        }
      }
    }
    return catalog.build();
  }

  private static List<RemoteQuery> sent(chalk.ir.v1.DialectProfile profile, String sql) {
    RegisteredCatalog catalog = new CatalogRegistry().register(withNationalName(profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<RemoteQuery> found = new ArrayList<>();
      collect(plan.getRoot(), found);
      return found;
    } catch (Exception failure) {
      throw new AssertionError("planning " + sql, failure);
    }
  }

  private static void collect(Rel rel, List<RemoteQuery> found) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      found.add(rel.getRemoteQuery());
      return;
    }
    for (Rel input : chalk.planner.IrNodes.inputs(rel)) {
      collect(input, found);
    }
  }

  private static String oracle(String sql) {
    List<RemoteQuery> queries = sent(TestCatalogs.oracleProfile(23), sql);
    assertThat(queries).as("one statement sent for: " + sql).hasSize(1);
    return queries.get(0).getQueryText();
  }

  @Test
  void equality_and_an_in_list_are_sent_over_the_column_as_stored() {
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name = 'Customer#1'"))
        .contains("\"c_name\" = 'Customer#1'")
        .doesNotContain("TO_CHAR");
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name IN ('a', 'b')"))
        .contains("\"c_name\" IN ('a', 'b')");
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name NOT IN ('a', 'b')"))
        .contains("\"c_name\" NOT IN ('a', 'b')");
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name IN (?, ?)"))
        .contains("\"c_name\" IN (?, ?)");
  }

  @Test
  void a_range_and_a_keyset_page_go_through_to_char() {
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name > 'Customer#5'"))
        .contains("TO_CHAR(\"c_name\") > 'Customer#5'");
    assertThat(
            oracle(
                "SELECT c_name, c_custkey FROM db.customer WHERE (c_name, c_custkey) > (?, ?)"
                    + " ORDER BY c_name, c_custkey LIMIT 10"))
        .contains("TO_CHAR(\"c_name\") > ?")
        .contains("FETCH NEXT 10 ROWS ONLY");
  }

  @Test
  void a_sort_key_and_min_are_read_through_to_char() {
    String sorted = oracle("SELECT c_name FROM db.customer ORDER BY c_name LIMIT 5");
    assertThat(sorted).contains("TO_CHAR(\"c_name\")").contains("ORDER BY");
    assertThat(oracle("SELECT MIN(c_name) AS m FROM db.customer")).contains("TO_CHAR(\"c_name\")");
  }

  @Test
  void like_keeps_the_column_unless_its_pattern_counts_characters() {
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name LIKE 'Cust%'"))
        .contains("\"c_name\" LIKE 'Cust%'")
        .doesNotContain("TO_CHAR");
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name LIKE 'C_st%'"))
        .contains("TO_CHAR(\"c_name\") LIKE 'C_st%'");
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE c_name LIKE ?"))
        .contains("TO_CHAR(\"c_name\") LIKE ?");
  }

  @Test
  void a_function_reads_the_converted_value() {
    assertThat(oracle("SELECT c_custkey FROM db.customer WHERE UPPER(c_name) = 'X'"))
        .contains("UPPER(TO_CHAR(\"c_name\"))");
  }

  /** A dialect with no conversion keeps an order over the column in Chalk, and sends equality. */
  @Test
  void without_a_conversion_only_equality_is_sent() {
    chalk.ir.v1.DialectProfile postgres = TestCatalogs.postgresProfile();
    List<RemoteQuery> equal = sent(postgres, "SELECT c_custkey FROM db.customer WHERE c_name = 'x'");
    assertThat(equal).hasSize(1);
    assertThat(equal.get(0).getQueryText()).contains("\"c_name\" = 'x'");

    List<RemoteQuery> ranged = sent(postgres, "SELECT c_custkey FROM db.customer WHERE c_name > 'x'");
    assertThat(ranged).allSatisfy(q -> assertThat(q.getQueryText()).doesNotContain("\"c_name\" >"));
  }
}
