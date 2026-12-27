package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.entitlement.BoundContext;
import chalk.planner.entitlement.PolicyOptions;
import chalk.planner.plan.JoinPolicy;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.StatementDialect;
import java.util.List;
import org.apache.calcite.sql.fun.SqlLibrary;
import org.apache.calcite.sql.validate.SqlConformanceEnum;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;

/**
 * A statement written in SQL Server's SQL is planned as the same statement in ChalkQL's is, under the
 * same policy: the dialect says how the statement's text is read and nothing else.
 */
class SqlServerStatementTest {
  private static final CorpusPlanner CORPUS = new CorpusPlanner();

  private static String plan(
      RegisteredCatalog catalog, String sql, StatementDialect dialect, chalk.planner.rpc.v1.RequestContext context)
      throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            catalog,
            PushdownPolicy.full(),
            SqlConformanceEnum.SQL_SERVER_2008,
            dialect,
            List.of(SqlLibrary.MSSQL),
            JoinPolicy.DEFAULT,
            context == null ? BoundContext.EMPTY : BoundContext.of(context),
            PolicyOptions.DEFAULTS)) {
      // Less each node's number, which counts what the search made and says nothing of the plan.
      return pipeline.plan(sql, true).physicalPlanText().replaceAll(", id = \\d+", "");
    }
  }

  private static void same(String sqlServer, String chalkql) throws Exception {
    assertThat(plan(CORPUS.catalog(), sqlServer, StatementDialect.SQL_SERVER, null))
        .isEqualTo(plan(CORPUS.catalog(), chalkql, StatementDialect.CHALKQL, null));
  }

  @Test
  void a_top_plans_as_a_row_limit() throws Exception {
    same(
        "select top 5 [$Ordered].[o_orderkey] from [orders] as [$Ordered] order by [$Ordered].[o_orderkey]",
        "SELECT o.o_orderkey FROM orders AS o ORDER BY o.o_orderkey FETCH FIRST 5 ROWS ONLY");
  }

  /** The shape Excel gives a filter: a table within the query, its values written in, the limit outside. */
  @Test
  void a_filter_as_excel_writes_one_plans_as_the_filter_it_is() throws Exception {
    same(
        "select top 4096 [$Ordered].[o_orderkey] from (select [_].[o_orderkey] from [orders] as [_]"
            + " where ([_].[o_custkey] > 500 and [_].[o_orderstatus] = 'O')"
            + " and [_].[o_orderdate] >= convert(date, '1995-03-15')) as [$Ordered]"
            + " order by [$Ordered].[o_orderkey]",
        "SELECT t.o_orderkey FROM (SELECT o.o_orderkey FROM orders AS o"
            + " WHERE (o.o_custkey > 500 AND o.o_orderstatus = 'O')"
            + " AND o.o_orderdate >= CAST('1995-03-15' AS DATE)) AS t"
            + " ORDER BY t.o_orderkey FETCH FIRST 4096 ROWS ONLY");
  }

  /** A name SQL reserves is quoted as the statement's own dialect quotes one, in the retry and in the advice. */
  /** SQL Server's functions are ChalkQL's under other names, or a few of them together. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          left([o_clerk], 3) ; SUBSTRING(o_clerk, 1, 3)
          right([o_clerk], 3) ; SUBSTRING(o_clerk, GREATEST(CHAR_LENGTH(o_clerk) - 3 + 1, 1), 3)
          len([o_clerk]) ; CHAR_LENGTH(RTRIM(o_clerk))
          datepart("yyyy", [o_orderdate]) ; EXTRACT(YEAR FROM o_orderdate)
          datepart(MM, [o_orderdate]) ; EXTRACT(MONTH FROM o_orderdate)
          datepart(dayofyear, [o_orderdate]) ; EXTRACT(DOY FROM o_orderdate)
          dateadd("d", 7, [o_orderdate]) ; TIMESTAMPADD(DAY, 7, o_orderdate)
          dateadd(dy, 7, [o_orderdate]) ; TIMESTAMPADD(DAY, 7, o_orderdate)
          dateadd("m", 1, [o_orderdate]) ; o_orderdate + INTERVAL '1' MONTH
          dateadd("qq", -1, [o_orderdate]) ; TIMESTAMPADD(QUARTER, -1, o_orderdate)
          dateadd("yyyy", [o_orderkey], [o_orderdate]) ; TIMESTAMPADD(YEAR, o_orderkey, o_orderdate)
          datefromparts(datepart("yyyy", [o_orderdate]), datepart("m", [o_orderdate]), 1) ; CAST(FLOOR(o_orderdate TO MONTH) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), 3 * datepart("qq", [o_orderdate]) - 2, 1) ; CAST(FLOOR(o_orderdate TO QUARTER) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), 1, 1) ; CAST(FLOOR(o_orderdate TO YEAR) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), 12, 31) ; CAST(TIMESTAMPADD(MONTH, 11, TIMESTAMPADD(DAY, 30, FLOOR(o_orderdate TO YEAR))) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), datepart("m", [o_orderdate]), day(eomonth([o_orderdate]))) ; CAST(TIMESTAMPADD(MONTH, EXTRACT(MONTH FROM o_orderdate) - 1, TIMESTAMPADD(DAY, 30, FLOOR(o_orderdate TO YEAR))) AS DATE)
          convert(datetime2, [o_orderdate]) ; CAST(o_orderdate AS TIMESTAMP(7))
          convert(nvarchar(max), [o_orderkey]) ; CAST(o_orderkey AS VARCHAR)
          [o_clerk] + '-' + [o_comment] ; o_clerk || '-' || o_comment
          [o_orderkey] + 1 + [o_custkey] ; o_orderkey + 1 + o_custkey
          [o_orderkey] % 7 ; MOD(o_orderkey, 7)
          trim(concat(nchar(32), nchar(9)) from [o_comment]) ; TRIM(BOTH ' \t' FROM o_comment)
          concat([o_comment], 'x') ; COALESCE(CAST(o_comment AS VARCHAR), '') || COALESCE(CAST('x' AS VARCHAR), '')
          """)
  void a_function_plans_as_chalkqls_own(String sqlServer, String chalkql) throws Exception {
    same("select " + sqlServer + " as [v] from [orders]", "SELECT " + chalkql.replace("\\t", "\t") + " AS v FROM orders");
  }

  @Test
  void a_big_count_is_a_count() throws Exception {
    same(
        "select [o_clerk], count_big(1) as [n], count_big(distinct [o_custkey]) as [d] from [orders] group by [o_clerk]",
        "SELECT o_clerk, COUNT(1) AS n, COUNT(DISTINCT o_custkey) AS d FROM orders GROUP BY o_clerk");
  }

  /** What {@code +} means is settled by the types on each side of it, in whichever clause it stands. */
  @Test
  void a_plus_joins_texts_in_every_clause() throws Exception {
    same(
        "select [o_clerk] + 'x' as [c], count(1) as [n] from [orders] where [o_clerk] + 'y' <> 'zy'"
            + " group by [o_clerk] + 'x' having max([o_clerk] + 'w') > 'a' order by [o_clerk] + 'x'",
        "SELECT o_clerk || 'x' AS c, COUNT(1) AS n FROM orders WHERE o_clerk || 'y' <> 'zy'"
            + " GROUP BY o_clerk || 'x' HAVING MAX(o_clerk || 'w') > 'a' ORDER BY o_clerk || 'x'");
  }

  /** SQL Server names a pivot's values as the columns they become, and names what is pivoted. */
  @Test
  void a_pivot_plans_as_chalkqls_own() throws Exception {
    same(
        "select [p].[o_custkey], [p].[F], [p].[O] from (select [o_custkey], [o_orderstatus], [o_orderkey] from [orders])"
            + " [$Pivot] pivot (sum([o_orderkey]) for [o_orderstatus] in ([F], [O])) as [p]",
        "SELECT p.o_custkey, p.\"F\", p.\"O\" FROM (SELECT o_custkey, o_orderstatus, o_orderkey FROM orders)"
            + " PIVOT (SUM(o_orderkey) FOR o_orderstatus IN ('F' AS \"F\", 'O' AS \"O\")) AS p");
  }

  @Test
  void an_unpivot_plans_as_chalkqls_own() throws Exception {
    same(
        "select [u].[o_orderkey], [u].[k], [u].[v] from (select [o_orderkey], [o_clerk], [o_comment] from [orders])"
            + " [$Pivot] unpivot ([v] for [k] in ([o_clerk], [o_comment])) as [u]",
        "SELECT u.o_orderkey, u.k, u.v FROM (SELECT o_orderkey, o_clerk, o_comment FROM orders)"
            + " UNPIVOT (v FOR k IN (o_clerk, o_comment)) AS u");
  }

  /**
   * A reserved word given after {@code AS} is that name wherever the statement uses it, once quoted in
   * brackets as in double quotes, and an apostrophe within brackets starts no text.
   */
  @Test
  void a_reserved_word_given_as_a_name_is_that_name() throws Exception {
    same(
        "select o_orderkey as [it's], o_custkey as value from orders order by value",
        "SELECT o_orderkey AS \"it's\", o_custkey AS \"value\" FROM orders ORDER BY \"value\"");
  }

  /** The advice about a name that could be a function quotes it as the statement's own SQL does. */
  @Test
  void a_name_that_could_be_a_function_is_to_be_quoted_in_brackets() {
    assertThatThrownBy(
            () ->
                plan(
                    CORPUS.catalog(),
                    "select o_orderdate as current_date from orders order by current_date",
                    StatementDialect.SQL_SERVER,
                    null))
        .hasStackTraceContaining("quote it as [current_date] to read the name");
  }

  @Test
  void a_reserved_word_is_quoted_with_brackets() throws Exception {
    chalk.ir.v1.CatalogContext catalog = withColumnCalled("Day");
    RegisteredCatalog registered = new CatalogRegistry().register(catalog);

    assertThat(plan(registered, "select Day from [orders] where Day is not null", StatementDialect.SQL_SERVER, null))
        .isEqualTo(plan(registered, "select [Day] from [orders] where [Day] is not null", StatementDialect.SQL_SERVER, null));
    assertThatThrownBy(() -> plan(registered, "select Minute from [orders]", StatementDialect.SQL_SERVER, null))
        .hasStackTraceContaining("is a reserved word: to use it as a name, quote it as [");
  }

  /** The corpus's orders table with its date column renamed. */
  private static CatalogContext withColumnCalled(String name) {
    CatalogContext.Builder catalog = CORPUS.catalog().descriptor().toBuilder();
    for (int s = 0; s < catalog.getSchemasCount(); s++) {
      for (int t = 0; t < catalog.getSchemas(s).getTablesCount(); t++) {
        chalk.ir.v1.Table.Builder table = catalog.getSchemasBuilder(s).getTablesBuilder(t);
        for (int c = 0; table.getName().equals("orders") && c < table.getColumnsCount(); c++) {
          if (table.getColumns(c).getName().equals("o_orderdate")) {
            table.getColumnsBuilder(c).setName(name);
          }
        }
      }
    }
    return catalog.build();
  }

  /** ChalkQL's own statements are read as they always were: a bracket is not a quote there. */
  @Test
  void a_statement_that_names_no_dialect_is_chalkqls() throws Exception {
    assertThatThrownBy(
            () -> plan(CORPUS.catalog(), "select [o_orderkey] from [orders]", StatementDialect.CHALKQL, null))
        .isInstanceOf(Exception.class);
    // A double quote is one in both, as it is in SQL Server.
    for (StatementDialect dialect : StatementDialect.values()) {
      assertThat(plan(CORPUS.catalog(), "select \"o_orderkey\" from orders", dialect, null)).contains("ChalkTableScan");
    }
    assertThatThrownBy(() -> StatementDialect.named("sql_server")).hasMessageContaining("SQL_SERVER");
    assertThat(StatementDialect.named("")).isEqualTo(StatementDialect.CHALKQL);
  }

  /**
   * A policy is the host's text, in ChalkQL's SQL. Its double quotes quote names whatever the
   * statement is written in, so one policy withholds the same rows from every caller.
   */
  @Test
  void a_policy_is_read_as_chalkqls_whatever_the_statement_is_written_in() throws Exception {
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(withRowPredicate("\"org_id\" IN (@ctx.manager_orgs) AND \"postcode\" <> 'x]y'"));

    String sqlServer =
        plan(catalog, "select [id] from [remote].[members]", StatementDialect.SQL_SERVER, TenancyCatalogs.manager(1, 2));

    assertThat(sqlServer).contains("x]y").contains("1").contains("2");
    assertThat(sqlServer)
        .isEqualTo(
            plan(catalog, "SELECT id FROM remote.members", StatementDialect.CHALKQL, TenancyCatalogs.manager(1, 2)));
  }

  /**
   * So is the SQL a function's author wrote. There {@code tags[2]} is the second of a list; in SQL
   * Server's SQL it would be the whole list, under the name 2.
   */
  @Test
  void a_table_functions_body_is_read_as_chalkqls_whatever_calls_it() throws Exception {
    CatalogContext corpus = TestCatalogs.corpus();
    chalk.ir.v1.Type text = TestCatalogs.nullable(chalk.ir.v1.TypeKind.TYPE_KIND_STRING);
    chalk.ir.v1.FunctionDescriptor second =
        chalk.ir.v1.FunctionDescriptor.newBuilder()
            .setName("second_tags")
            .setKind(chalk.ir.v1.FunctionKind.FUNCTION_KIND_TABLE)
            .setVolatility(chalk.ir.v1.Volatility.VOLATILITY_IMMUTABLE)
            .setReturnsTable(
                chalk.ir.v1.RowType.newBuilder()
                    .addFields(chalk.ir.v1.Field.newBuilder().setName("tag").setType(text)))
            .addParameters(chalk.ir.v1.Parameter.newBuilder().setName("of").setType(text))
            .setSql(
                chalk.ir.v1.SqlBody.newBuilder()
                    .setText("SELECT tags[2] AS tag FROM symbols WHERE base = \"of\""))
            .build();
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(
                corpus.toBuilder()
                    .setSchemas(0, corpus.getSchemas(0).toBuilder().addFunctions(second))
                    .build());

    String sqlServer =
        plan(catalog, "select [tag] from table([second_tags]('BTC'))", StatementDialect.SQL_SERVER, null);

    assertThat(sqlServer).contains("ITEM").contains("BTC");
    assertThat(sqlServer)
        .isEqualTo(
            plan(catalog, "SELECT tag FROM TABLE(second_tags('BTC'))", StatementDialect.CHALKQL, null));
  }

  private static CatalogContext withRowPredicate(String predicate) {
    CatalogContext catalog = TenancyCatalogs.remote();
    chalk.ir.v1.Schema remote = catalog.getSchemas(1);
    for (int i = 0; i < remote.getTablesCount(); i++) {
      chalk.ir.v1.Table table = remote.getTables(i);
      if (table.getName().equals("members")) {
        remote =
            remote.toBuilder()
                .setTables(
                    i,
                    table.toBuilder()
                        .setEntitlement(table.getEntitlement().toBuilder().setRowPredicate(predicate)))
                .build();
      }
    }
    return catalog.toBuilder().setSchemas(1, remote).build();
  }
}
