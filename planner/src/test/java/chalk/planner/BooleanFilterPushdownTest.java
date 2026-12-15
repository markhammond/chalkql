package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.types.TypeMapper;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.RelNode;
import org.junit.jupiter.api.Test;

/**
 * F323: a function whose answer is itself a filter's condition is sent with the filter when the
 * source declares it, and {@code STARTS_WITH} and {@code ENDS_WITH} are written the way each database
 * can run them: its own functions in DuckDB, {@code GLOB} in SQLite, {@code LIKE} in PostgreSQL.
 *
 * <p>No database is involved. What is asserted is whether the filter stayed in Chalk, and the SQL
 * text each dialect is handed; the differential tests over the three databases are on the client.
 */
class BooleanFilterPushdownTest {

  private record Planned(String planText, List<RemoteQuery> queries) {
    String sql() {
      assertThat(queries).hasSize(1);
      return queries.get(0).getQueryText();
    }

    boolean filterStayedLocal() {
      return planText.contains("ChalkFilter");
    }
  }

  private static SourceCapabilities.Builder withAffixes() {
    return TestCatalogs.fullSqlCapabilities()
        .addPushableFunctions(FunctionId.FUNCTION_ID_STARTS_WITH)
        .addPushableFunctions(FunctionId.FUNCTION_ID_ENDS_WITH);
  }

  private static Planned plan(DialectProfile profile, String sql) {
    return plan(TestCatalogs.withRemote("db", withAffixes().build(), profile), sql);
  }

  private static Planned plan(CatalogContext catalog, String sql) {
    RegisteredCatalog registered = RegisteredCatalog.of(catalog);
    try (PlannerPipeline pipeline = PlannerPipeline.create(registered, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, true);
      RelNode physical = result.physical();
      Plan plan =
          new RelToIr(
                  new TypeMapper(physical.getCluster().getTypeFactory()),
                  physical.getCluster().getRexBuilder(),
                  physical.getCluster().getMetadataQuery(),
                  IrVersionGate.current())
              .toPlan(physical, result.parameterRowType(), "test", 1L);
      List<RemoteQuery> queries = new ArrayList<>();
      collect(plan.getRoot(), queries);
      return new Planned(result.physicalPlanText(), queries);
    } catch (RuntimeException failure) {
      throw failure;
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

  // ------------------------------------------------------------------ the gate

  @Test
  void a_declared_boolean_function_is_sent_as_the_whole_filter() {
    Planned planned =
        plan(
            TestCatalogs.duckDbProfile(),
            "SELECT c_custkey FROM db.customer WHERE STARTS_WITH(c_name, 'Customer#0000000')");

    assertThat(planned.filterStayedLocal()).isFalse();
    assertThat(planned.sql()).contains("WHERE STARTS_WITH(\"c_name\", 'Customer#0000000')");
  }

  @Test
  void an_undeclared_one_stays_in_chalk() {
    CatalogContext catalog =
        TestCatalogs.withRemote(
            "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.duckDbProfile());
    Planned planned =
        plan(catalog, "SELECT c_custkey FROM db.customer WHERE STARTS_WITH(c_name, 'Customer')");

    assertThat(planned.filterStayedLocal()).isTrue();
    assertThat(planned.sql()).doesNotContain("STARTS_WITH");
  }

  @Test
  void one_under_not_and_or_goes_with_them() {
    Planned planned =
        plan(
            TestCatalogs.duckDbProfile(),
            "SELECT c_custkey FROM db.customer"
                + " WHERE NOT ENDS_WITH(c_name, '1') OR c_custkey < 5");

    assertThat(planned.filterStayedLocal()).isFalse();
    assertThat(planned.sql()).contains("ENDS_WITH(\"c_name\", '1')");
  }

  @Test
  void one_beside_a_condition_the_source_cannot_take_is_sent_alone() {
    // A session function never leaves Chalk (D89); the conjunct beside it still goes.
    Planned planned =
        plan(
            TestCatalogs.duckDbProfile(),
            "SELECT o_orderkey FROM db.orders"
                + " WHERE STARTS_WITH(o_orderpriority, '1-') AND o_orderdate > CURRENT_DATE");

    assertThat(planned.filterStayedLocal()).isTrue();
    assertThat(planned.sql()).contains("STARTS_WITH(\"o_orderpriority\", '1-')");
  }

  /**
   * A host's native function that answers a boolean was refused as a filter's whole condition: the
   * gate kept the filter in Chalk, where nothing can call it. It is sent, as it always was in a
   * select list.
   */
  @Test
  void a_native_boolean_function_as_the_whole_filter_is_sent_rather_than_refused() {
    chalk.ir.v1.FunctionDescriptor hasPrefix =
        chalk.ir.v1.FunctionDescriptor.newBuilder()
            .setName("has_prefix")
            .setKind(chalk.ir.v1.FunctionKind.FUNCTION_KIND_SCALAR)
            .setReturnType(TestCatalogs.nullable(TypeKind.TYPE_KIND_BOOL))
            .setStrict(true)
            .addParameters(
                chalk.ir.v1.Parameter.newBuilder()
                    .setName("s")
                    .setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_STRING)))
            .addParameters(
                chalk.ir.v1.Parameter.newBuilder()
                    .setName("p")
                    .setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_STRING)))
            .setNative(chalk.ir.v1.NativeBody.newBuilder().setDialectName("starts_with"))
            .build();
    CatalogContext base =
        TestCatalogs.withRemote(
            "duck",
            TestCatalogs.fullSqlCapabilities().addNativeFunctions("has_prefix").build(),
            TestCatalogs.duckDbProfile());
    CatalogContext.Builder catalog = base.toBuilder();
    for (int i = 0; i < catalog.getSchemasCount(); i++) {
      if (catalog.getSchemas(i).getName().equals("duck")) {
        catalog.setSchemas(i, catalog.getSchemas(i).toBuilder().addFunctions(hasPrefix));
      }
    }

    Planned planned =
        plan(
            catalog.build(),
            "SELECT c_custkey FROM duck.customer WHERE duck.has_prefix(c_name, 'Customer')");

    assertThat(planned.filterStayedLocal()).isFalse();
    assertThat(planned.sql()).contains("WHERE starts_with(\"c_name\", 'Customer')");
  }

  // ------------------------------------------------------------------ the spellings

  @Test
  void duckdb_is_handed_its_own_functions() {
    assertThat(
            plan(
                    TestCatalogs.duckDbProfile(),
                    "SELECT c_custkey FROM db.customer WHERE ENDS_WITH(c_name, 'a%b_c')")
                .sql())
        .contains("WHERE ENDS_WITH(\"c_name\", 'a%b_c')");
  }

  @Test
  void sqlite_is_handed_a_glob_with_its_wildcards_bracketed() {
    DialectProfile sqlite = TestCatalogs.sqliteProfile();

    assertThat(
            plan(sqlite, "SELECT c_custkey FROM db.customer WHERE STARTS_WITH(c_name, 'a*b?c[d]%_')")
                .sql())
        .contains("WHERE (\"c_name\" GLOB 'a[*]b[?]c[[]d]%_*')");
    assertThat(
            plan(sqlite, "SELECT c_custkey FROM db.customer WHERE ENDS_WITH(c_name, '*1')").sql())
        .contains("WHERE (\"c_name\" GLOB '*[*]1')");
  }

  /**
   * A prefix that is not a literal is a range in SQLite, which SQLite answers from an index where it
   * reads the whole table for a GLOB over a computed pattern. The bound past it is the prefix and the
   * byte FF, which UTF-8 never uses, so the range is exact for UTF-8 text; the prefix is written,
   * and bound, twice.
   */
  @Test
  void sqlite_answers_a_parameter_prefix_with_a_range_an_index_can_seek() {
    Planned planned =
        plan(
            TestCatalogs.sqliteProfile(),
            "SELECT c_custkey FROM db.customer WHERE STARTS_WITH(c_name, CAST(? AS VARCHAR))");

    assertThat(planned.filterStayedLocal()).isFalse();
    assertThat(planned.sql())
        .contains(
            "(\"c_name\" >= CAST(? AS VARCHAR) AND \"c_name\" < CAST(? AS VARCHAR)"
                + " || CAST(X'FF' AS VARCHAR))")
        .doesNotContain("GLOB");
    assertThat(planned.queries().get(0).getParametersCount()).isEqualTo(2);
  }

  @Test
  void sqlite_brackets_a_parameter_suffixs_wildcards_in_the_sql() {
    Planned planned =
        plan(
            TestCatalogs.sqliteProfile(),
            "SELECT c_custkey FROM db.customer WHERE ENDS_WITH(c_name, CAST(? AS VARCHAR))");

    assertThat(planned.filterStayedLocal()).isFalse();
    assertThat(planned.sql())
        .contains(
            "(\"c_name\" GLOB '*' || REPLACE(REPLACE(REPLACE(CAST(? AS VARCHAR), '[', '[[]'),"
                + " '*', '[*]'), '?', '[?]'))");
    assertThat(planned.queries().get(0).getParametersCount()).isEqualTo(1);
  }

  @Test
  void postgresql_is_handed_a_like_escaped_with_an_exclamation_mark() {
    DialectProfile postgres = TestCatalogs.postgresProfile();

    assertThat(
            plan(
                    postgres,
                    "SELECT c_custkey FROM db.customer WHERE STARTS_WITH(c_name, 'a!b%c_d\\e*')")
                .sql())
        .contains("WHERE (\"c_name\" LIKE 'a!!b!%c!_d\\e*%' ESCAPE '!')");
    assertThat(
            plan(postgres, "SELECT c_custkey FROM db.customer WHERE ENDS_WITH(c_name, '_1')")
                .sql())
        .contains("WHERE (\"c_name\" LIKE '%!_1' ESCAPE '!')");
  }

  @Test
  void postgresql_escapes_a_parameter_in_the_sql() {
    Planned planned =
        plan(
            TestCatalogs.postgresProfile(),
            "SELECT c_custkey FROM db.customer WHERE ENDS_WITH(c_name, CAST(? AS VARCHAR))");

    assertThat(planned.filterStayedLocal()).isFalse();
    assertThat(planned.sql())
        .contains(
            "(\"c_name\" LIKE '%' || REPLACE(REPLACE(REPLACE(CAST(? AS VARCHAR), '!', '!!'),"
                + " '%', '!%'), '_', '!_') ESCAPE '!')");
  }

  @Test
  void a_spelled_test_in_a_select_list_is_bracketed_where_it_stands() {
    assertThat(
            plan(
                    TestCatalogs.sqliteProfile(),
                    "SELECT c_custkey, NOT STARTS_WITH(c_name, 'C') AS other FROM db.customer")
                .sql())
        .contains("NOT (\"c_name\" GLOB 'C*')");
  }
}
