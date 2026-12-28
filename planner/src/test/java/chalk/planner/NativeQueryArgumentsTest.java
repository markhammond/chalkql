package chalk.planner;

import static chalk.planner.TestCatalogs.column;
import static chalk.planner.TestCatalogs.nullable;
import static chalk.planner.TestCatalogs.type;
import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Expr;
import chalk.ir.v1.ForeignKey;
import chalk.ir.v1.NativeQuery;
import chalk.ir.v1.NativeQueryValue;
import chalk.ir.v1.Parameter;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.ir.v1.Schema;
import chalk.ir.v1.Table;
import chalk.ir.v1.TableEntitlement;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.InvalidCatalogException;
import chalk.planner.entitlement.BoundContext;
import chalk.planner.entitlement.PolicyOptions;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.rpc.v1.RequestContext;
import java.util.ArrayList;
import java.util.List;
import java.util.function.UnaryOperator;
import org.junit.jupiter.api.Test;

/**
 * Native queries whose text takes values: the arguments a statement calls one with, and the caller's
 * own. What the plan sends is the text with a placeholder where each value goes, and the values beside
 * it in the order the text has them.
 */
class NativeQueryArgumentsTest {
  private static final String NOTES =
      "(SELECT id, org_id FROM n WHERE id > ? AND org_id IN (?) AND by = ? AND id <> ?\n) AS \"notes\"";

  /** {@code notes(least)}, which also reads the caller's organisations and user. */
  private static final Table CALLED =
      Table.newBuilder()
          .setName("notes")
          .setRowCount(-1)
          .addColumns(column("id", type(TypeKind.TYPE_KIND_I32)))
          .addColumns(column("org_id", type(TypeKind.TYPE_KIND_I32)))
          .setNativeQuery(
              NativeQuery.newBuilder()
                  .addAllText(
                      List.of(
                          "SELECT id, org_id FROM n WHERE id > ",
                          " AND org_id IN (",
                          ") AND by = ",
                          " AND id <> ",
                          ""))
                  .addValues(passed(0))
                  .addValues(
                      NativeQueryValue.newBuilder()
                          .setContextList("manager_orgs")
                          .setType(nullable(TypeKind.TYPE_KIND_I32)))
                  .addValues(
                      NativeQueryValue.newBuilder()
                          .setContextScalar("user")
                          .setType(nullable(TypeKind.TYPE_KIND_I64)))
                  .addValues(passed(0))
                  .addParameters(parameter("least")))
          .build();

  private static NativeQueryValue.Builder passed(int parameter) {
    return NativeQueryValue.newBuilder()
        .setParameter(parameter)
        .setType(nullable(TypeKind.TYPE_KIND_I32));
  }

  private static Parameter parameter(String name) {
    return Parameter.newBuilder().setName(name).setType(nullable(TypeKind.TYPE_KIND_I32)).build();
  }

  private static CatalogContext catalog(Table... tables) {
    return CatalogContext.newBuilder()
        .setContextId("notes")
        .setEpoch(1L)
        .addSchemas(
            Schema.newBuilder()
                .setSourceId("db")
                .setName("main")
                .setKind(chalk.ir.v1.SourceKind.SOURCE_KIND_REMOTE)
                .setDialect("duckdb")
                .setCapabilities(TestCatalogs.fullSqlCapabilities())
                .setDialectProfile(TestCatalogs.duckDbProfile())
                .addAllTables(List.of(tables)))
        .build();
  }

  private static Table governed(String predicate) {
    return CALLED.toBuilder()
        .setEntitlement(
            TableEntitlement.newBuilder()
                .setRowPredicate(predicate)
                .setDescriptorHash("00112233445566770011223344556677"))
        .build();
  }

  private record Planned(List<RemoteQuery> queries, long digest) {}

  private static Planned plan(CatalogContext catalog, String sql, RequestContext context)
      throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            new CatalogRegistry().register(catalog),
            PushdownPolicy.full(),
            chalk.planner.plan.SqlConfigs.DEFAULT_CONFORMANCE,
            List.of(),
            chalk.planner.plan.JoinPolicy.DEFAULT,
            BoundContext.of(context),
            PolicyOptions.DEFAULTS)) {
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
      return new Planned(found, result.logicalDigest());
    }
  }

  private static void collect(Rel rel, List<RemoteQuery> into) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      into.add(rel.getRemoteQuery());
      return;
    }
    IrNodes.inputs(rel).forEach(input -> collect(input, into));
  }

  /** What a placeholder is given, short enough to list. */
  private static String given(Expr value) {
    return switch (value.getKindCase()) {
      case LITERAL -> String.valueOf(value.getLiteral().getI32Value());
      case PARAM ->
          value.getParam().getBoundKey().isEmpty()
              ? "?" + value.getParam().getIndex()
              : "@" + value.getParam().getBoundKey() + ":" + kind(value.getType());
      case CONTEXT_LIST -> "@" + value.getContextList().getName() + "[]";
      default -> value.getKindCase().toString();
    };
  }

  private static String kind(Type type) {
    return type.getKind().name().replace("TYPE_KIND_", "");
  }

  private static RequestContext caller() {
    return ExecuteTimeBindingCatalogs.shape();
  }

  @Test
  void a_calls_values_are_sent_in_the_order_the_text_has_them() throws Exception {
    Planned one = plan(catalog(CALLED), "SELECT * FROM notes(5) WHERE org_id < 9", caller());

    assertThat(one.queries()).hasSize(1);
    assertThat(one.queries().get(0).getQueryText())
        .isEqualTo("SELECT \"id\", \"org_id\" FROM " + NOTES + " WHERE \"org_id\" < 9");
    assertThat(one.queries().get(0).getParametersList())
        .extracting(NativeQueryArgumentsTest::given)
        .containsExactly("5", "@manager_orgs[]", "@user:I64", "5");
  }

  @Test
  void each_call_of_a_join_keeps_its_own_values_and_the_statements_go_between() throws Exception {
    Planned both =
        plan(
            catalog(CALLED),
            "SELECT a.id FROM notes(?) a JOIN notes(7) b ON a.id = b.id WHERE a.org_id < ? AND b.org_id > ?",
            caller());

    assertThat(both.queries()).hasSize(1);
    RemoteQuery sent = both.queries().get(0);
    // Whichever side is written first, a placeholder and its value stay at one position.
    List<String> values = sent.getParametersList().stream().map(NativeQueryArgumentsTest::given).toList();
    assertThat(sent.getQueryText().chars().filter(c -> c == '?').count()).isEqualTo(values.size());
    assertThat(values).as(sent.getQueryText()).contains("?0", "7", "?1", "?2");
    int first = values.indexOf("?0");
    int second = values.indexOf("7");
    assertThat(values.subList(first, first + 4)).containsExactly("?0", "@manager_orgs[]", "@user:I64", "?0");
    assertThat(values.subList(second, second + 4)).containsExactly("7", "@manager_orgs[]", "@user:I64", "7");
    assertThat(values.indexOf("?1")).isBetween(first + 4, first < second ? second - 1 : values.size());
    assertThat(values.indexOf("?2")).isGreaterThanOrEqualTo(second + 4);
  }

  @Test
  void a_call_with_anything_but_values_is_refused() {
    CatalogContext catalog = catalog(CALLED);
    for (String[] wrong :
        new String[][] {
          {"SELECT * FROM notes", "takes arguments, and this statement reads it without any. Call it: FROM main.notes(@least)."},
          {"SELECT * FROM notes(1) a, LATERAL TABLE(notes(a.id)) b", "a column or a sub-query as 'least'"},
          {"SELECT * FROM notes((SELECT MAX(id) FROM notes(1)))", "a column or a sub-query as 'least'"},
        }) {
      assertThatThrownBy(() -> plan(catalog, wrong[0], caller()))
          .as(wrong[0])
          .hasMessageContaining(wrong[1]);
    }
    for (String wrong : List.of("notes()", "notes(1, 2)", "notes(DATE '2026-01-01')")) {
      assertThatThrownBy(() -> plan(catalog, "SELECT * FROM " + wrong, caller())).as(wrong).isNotNull();
    }
  }

  @Test
  void a_callers_values_are_there_and_of_the_kind_the_text_wants() {
    RequestContext caller = caller();
    RequestContext listAsScalar =
        caller.toBuilder()
            .clearRelations()
            .addScalars(caller.getScalars(0).toBuilder().setName("manager_orgs"))
            .build();
    RequestContext scalarAsList =
        caller.toBuilder()
            .clearScalars()
            .addRelations(caller.getRelations(0).toBuilder().setName("user"))
            .build();
    Object[][] wrong = {
      {RequestContext.getDefaultInstance(), ErrorCode.CONTEXT_REQUIRED, "prepared with no context"},
      {caller.toBuilder().clearScalars().build(), ErrorCode.CONTEXT_REQUIRED, "reads @ctx.user"},
      {caller.toBuilder().clearRelations().build(), ErrorCode.CONTEXT_REQUIRED, "reads @ctx.manager_orgs"},
      {listAsScalar, ErrorCode.INVALID_CONTEXT, "@ctx.manager_orgs as a list of one column"},
      {scalarAsList, ErrorCode.INVALID_CONTEXT, "@ctx.user as a single value"},
    };
    for (Object[] row : wrong) {
      assertThatThrownBy(() -> plan(catalog(CALLED), "SELECT * FROM notes(1)", (RequestContext) row[0]))
          .isInstanceOf(InvalidArgumentException.class)
          .hasMessageContaining((String) row[2])
          .extracting(failure -> ((InvalidArgumentException) failure).code())
          .isEqualTo(row[1]);
    }
  }

  @Test
  void every_call_is_read_under_the_querys_policy() throws Exception {
    CatalogContext catalog = catalog(governed("org_id IN (@ctx.manager_orgs) AND id < @ctx.user"));
    for (String sql :
        List.of(
            "SELECT id FROM notes(1)",
            "SELECT COUNT(*) FROM notes(?)",
            "SELECT id FROM notes(1) WHERE id IN (SELECT id FROM notes(2))",
            "SELECT a.id FROM notes(1) a JOIN notes(2) b ON a.id = b.id")) {
      Planned planned = plan(catalog, sql, TenancyLike.caller());
      long reads = 0;
      long filtered = 0;
      for (RemoteQuery query : planned.queries()) {
        reads += count(query.getQueryText(), NOTES);
        filtered += count(query.getQueryText(), "\"id\" < 40");
        assertThat(query.getQueryText()).as(sql).doesNotContain(ReservedNames.CALL);
      }
      assertThat(filtered).as(sql).isEqualTo(reads).isPositive();
    }
  }

  @Test
  void a_policy_cannot_read_a_query_that_takes_arguments() {
    CatalogContext catalog = catalog(CALLED, governed("id IN (SELECT id FROM notes)").toBuilder().setName("other").build());

    assertThatThrownBy(() -> plan(catalog, "SELECT * FROM other(1)", caller()))
        .hasMessageContaining("notes");
  }

  @Test
  void a_statement_is_the_same_only_with_the_same_arguments() throws Exception {
    CatalogContext catalog = catalog(CALLED);
    long one = plan(catalog, "SELECT id FROM notes(1)", caller()).digest();

    assertThat(plan(catalog, "SELECT id FROM notes(1)", caller()).digest()).isEqualTo(one);
    assertThat(plan(catalog, "SELECT id FROM notes(2)", caller()).digest()).isNotEqualTo(one);
    assertThat(plan(catalog, "SELECT id FROM notes(?)", caller()).digest()).isNotEqualTo(one);
  }

  @Test
  void values_that_do_not_fit_the_text_are_refused_at_registration() {
    NativeQuery query = CALLED.getNativeQuery();
    List<Object[]> wrong =
        List.of(
            new Object[] {with(q -> q.addText("more")), "pieces"},
            new Object[] {with(q -> q.setValues(0, passed(1))), "parameter 1 of 1"},
            new Object[] {with(q -> q.addParameters(parameter("other"))), "doesn't use its parameter 'other'"},
            new Object[] {with(q -> q.addParameters(parameter("LEAST"))), "no name, or another's"},
            new Object[] {
              with(q -> q.setValues(2, query.getValues(2).toBuilder().setContextScalar(" "))),
              "names nothing in the context"
            },
            new Object[] {
              with(q -> q.setValues(2, NativeQueryValue.newBuilder().setType(query.getValues(2).getType()))),
              "nothing of where it comes from"
            },
            new Object[] {
              with(q -> q.setValues(1, query.getValues(1).toBuilder().setType(TestCatalogs.list(type(TypeKind.TYPE_KIND_I32))))),
              "each is a single value"
            });
    for (Object[] row : wrong) {
      assertThatThrownBy(() -> new CatalogRegistry().register(catalog((Table) row[0])))
          .isInstanceOf(InvalidCatalogException.class)
          .hasMessageContaining((String) row[1])
          .extracting(failure -> ((InvalidCatalogException) failure).code())
          .isEqualTo(ErrorCode.INVALID_NATIVE_QUERY);
    }

    CatalogContext.Builder none = catalog(CALLED).toBuilder();
    none.getSchemasBuilder(0).getCapabilitiesBuilder().setSupportsParameters(false);
    assertThatThrownBy(() -> new CatalogRegistry().register(none.build()))
        .hasMessageContaining("its source takes no parameters");
  }

  @Test
  void a_foreign_key_cannot_point_at_rows_that_depend_on_a_call() {
    Table child =
        TestCatalogs.region().toBuilder()
            .setName("child")
            .addForeignKeys(ForeignKey.newBuilder().addColumns(0).setParentTable("notes").addParentColumns(0))
            .build();

    assertThatThrownBy(() -> new CatalogRegistry().register(catalog(CALLED, child)))
        .isInstanceOf(InvalidCatalogException.class)
        .hasMessageContaining("depends on the call")
        .extracting(failure -> ((InvalidCatalogException) failure).code())
        .isEqualTo(ErrorCode.INVALID_FOREIGN_KEY);
  }

  private static Table with(UnaryOperator<NativeQuery.Builder> change) {
    return CALLED.toBuilder().setNativeQuery(change.apply(CALLED.getNativeQuery().toBuilder())).build();
  }

  private static long count(String text, String part) {
    return (text.length() - text.replace(part, "").length()) / part.length();
  }

  /** A caller whose values are bound: user 40, of organisations 1 and 2. */
  private static final class TenancyLike {
    static RequestContext caller() {
      RequestContext lists = ExecuteTimeBindingCatalogs.partial(TypeKind.TYPE_KIND_I32, 1, 2);
      return lists.toBuilder()
          .setScalars(
              0,
              lists.getScalars(0).toBuilder()
                  .setShape(false)
                  .setValue(
                      Expr.newBuilder()
                          .setType(type(TypeKind.TYPE_KIND_I32))
                          .setLiteral(chalk.ir.v1.Literal.newBuilder().setI32Value(40))))
          .build();
    }
  }
}
