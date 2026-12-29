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
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.fun.SqlLibrary;
import org.apache.calcite.sql.parser.SqlParseException;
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

  /** One table with a column of every type. */
  private static final RegisteredCatalog TYPES = new CatalogRegistry().register(TestCatalogs.allTypes());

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
    same(CORPUS.catalog(), sqlServer, chalkql);
  }

  private static void same(RegisteredCatalog catalog, String sqlServer, String chalkql) throws Exception {
    assertThat(plan(catalog, sqlServer, StatementDialect.SQL_SERVER, null))
        .isEqualTo(plan(catalog, chalkql, StatementDialect.CHALKQL, null));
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
          datepart("yyyy", [o_orderdate]) ; CAST(EXTRACT(YEAR FROM o_orderdate) AS INTEGER)
          datepart(MM, [o_orderdate]) ; CAST(EXTRACT(MONTH FROM o_orderdate) AS INTEGER)
          datepart(dayofyear, [o_orderdate]) ; CAST(EXTRACT(DOY FROM o_orderdate) AS INTEGER)
          dateadd("d", 7, [o_orderdate]) ; TIMESTAMPADD(DAY, 7, o_orderdate)
          dateadd(dy, 7, [o_orderdate]) ; TIMESTAMPADD(DAY, 7, o_orderdate)
          dateadd("m", 1, [o_orderdate]) ; o_orderdate + INTERVAL '1' MONTH
          dateadd("qq", -1, [o_orderdate]) ; TIMESTAMPADD(QUARTER, -1, o_orderdate)
          dateadd("yyyy", [o_orderkey], [o_orderdate]) ; TIMESTAMPADD(YEAR, o_orderkey, o_orderdate)
          datefromparts(datepart("yyyy", [o_orderdate]), datepart("m", [o_orderdate]), 1) ; CAST(FLOOR(o_orderdate TO MONTH) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), 3 * datepart("qq", [o_orderdate]) - 2, 1) ; CAST(FLOOR(o_orderdate TO QUARTER) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), 1, 1) ; CAST(FLOOR(o_orderdate TO YEAR) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), 12, 31) ; CAST(TIMESTAMPADD(MONTH, 11, TIMESTAMPADD(DAY, 30, FLOOR(o_orderdate TO YEAR))) AS DATE)
          datefromparts(datepart("yyyy", [o_orderdate]), datepart("m", [o_orderdate]), day(eomonth([o_orderdate]))) ; CAST(TIMESTAMPADD(MONTH, CAST(EXTRACT(MONTH FROM o_orderdate) AS INTEGER) - 1, TIMESTAMPADD(DAY, 30, FLOOR(o_orderdate TO YEAR))) AS DATE)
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

  /** {@code [} begins a set of characters in SQL Server's patterns, and is a character in ChalkQL's. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          [o_clerk] like 'J[AO]%' ; o_clerk LIKE 'JA%' OR o_clerk LIKE 'JO%'
          [o_clerk] not like 'J[AO]%' ; NOT (o_clerk LIKE 'JA%' OR o_clerk LIKE 'JO%')
          [o_clerk] ilike '[JG]%' ; o_clerk ILIKE 'G%' OR o_clerk ILIKE 'J%'
          [o_clerk] not ilike '[^A]%' ; NOT (o_clerk ILIKE '_%' AND NOT o_clerk ILIKE 'A%')
          [o_clerk] like '[A-C]' ; o_clerk LIKE 'A' OR o_clerk LIKE 'B' OR o_clerk LIKE 'C'
          [o_clerk] like '[AB][XY]' ; o_clerk LIKE 'AX' OR o_clerk LIKE 'AY' OR o_clerk LIKE 'BX' OR o_clerk LIKE 'BY'
          [o_clerk] like 'J[^AO]Y' ; o_clerk LIKE 'J_Y' AND NOT (o_clerk LIKE 'JAY' OR o_clerk LIKE 'JOY')
          [o_clerk] like '%[^X]' ; o_clerk LIKE '%_' AND NOT o_clerk LIKE '%X'
          [o_clerk] like '%[%]%' ; o_clerk LIKE '%!%%' ESCAPE '!'
          [o_clerk] like 'a[_]b!%' ; o_clerk LIKE 'a!_b!!%' ESCAPE '!'
          [o_clerk] like '[[]x]%' ; o_clerk LIKE '[x]%'
          [o_clerk] like '[-a]' ; o_clerk LIKE '-' OR o_clerk LIKE 'a'
          [o_clerk] like 'a^b]%' ; o_clerk LIKE 'a^b]%'
          [o_clerk] like 'a\\[b\\%%' escape '\\' ; o_clerk LIKE 'a[b!%%' ESCAPE '!'
          [o_clerk] like 'a!%%' escape '!' ; o_clerk LIKE 'a!%%' ESCAPE '!'
          [o_clerk] like '%' + '[JG]' ; o_clerk LIKE '%G' OR o_clerk LIKE '%J'
          [o_clerk] like N'[JG]%' ; o_clerk LIKE 'G%' OR o_clerk LIKE 'J%'
          [o_clerk] + 'x' like '[JG]%' ; o_clerk || 'x' LIKE 'G%' OR o_clerk || 'x' LIKE 'J%'
          """)
  void a_set_of_characters_plans_as_the_patterns_it_stands_for(String sqlServer, String chalkql) throws Exception {
    same("select [o_orderkey] from [orders] where " + sqlServer, "SELECT o_orderkey FROM orders WHERE " + chalkql);
  }

  /** A number loses its fraction on the way to a whole one, and is rounded on the way to any other. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          cast([o_totalprice] as int) ; CAST(TRUNCATE(o_totalprice) AS INTEGER)
          convert(bigint, [o_totalprice]) ; CAST(TRUNCATE(o_totalprice) AS BIGINT)
          cast([o_totalprice] / 3E0 as smallint) ; CAST(TRUNCATE(o_totalprice / 3E0) AS SMALLINT)
          {fn convert([o_totalprice], SQL_INTEGER)} ; CAST(TRUNCATE(o_totalprice) AS INTEGER)
          {fn convert([o_totalprice] + 1, SQL_BIGINT)} ; CAST(TRUNCATE(o_totalprice + 1) AS BIGINT)
          {fn convert([o_orderkey], SQL_VARCHAR)} ; CAST(o_orderkey AS VARCHAR)
          cast([o_orderkey] as int) ; CAST(o_orderkey AS INTEGER)
          cast([o_clerk] as int) ; CAST(o_clerk AS INTEGER)
          cast([o_totalprice] as decimal(10, 1)) ; CAST(o_totalprice AS DECIMAL(10, 1))
          """)
  void a_cast_to_a_whole_number_plans_as_a_cast_of_what_is_left(String sqlServer, String chalkql) throws Exception {
    same("select " + sqlServer + " as [v] from [orders]", "SELECT " + chalkql + " AS v FROM orders");
  }

  /** Which conversions lose a fraction is a matter of the type converted. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          cast([c_fp32] as int) ; CAST(TRUNCATE(c_fp32) AS INTEGER)
          cast([c_fp64] as tinyint) ; CAST(TRUNCATE(c_fp64) AS TINYINT)
          cast([c_decimal] as bigint) ; CAST(TRUNCATE(c_decimal) AS BIGINT)
          try_cast([c_fp64] as int) ; TRY_CAST(TRUNCATE(c_fp64) AS INTEGER)
          cast([c_nullable_string] as int) ; CAST(c_nullable_string AS INTEGER)
          cast([c_fp64] as decimal(10, 2)) ; CAST(c_fp64 AS DECIMAL(10, 2))
          cast(-[c_decimal] as int) ; CAST(TRUNCATE(-c_decimal) AS INTEGER)
          """)
  void a_whole_number_is_what_is_left_of_a_number(String sqlServer, String chalkql) throws Exception {
    same(TYPES, "select " + sqlServer + " as [v] from [all_types]", "SELECT " + chalkql + " AS v FROM all_types");
  }

  @Test
  void a_cast_to_a_whole_number_is_one_expression_in_every_clause() throws Exception {
    same(
        "select cast([o_totalprice] as int) as [v], count(1) as [n] from [orders] where cast([o_totalprice] as int) > 3"
            + " group by cast([o_totalprice] as int) having max(cast([o_totalprice] as int)) > 4"
            + " order by cast([o_totalprice] as int)",
        "SELECT CAST(TRUNCATE(o_totalprice) AS INTEGER) AS v, CAST(COUNT(1) AS INTEGER) AS n FROM orders"
            + " WHERE CAST(TRUNCATE(o_totalprice) AS INTEGER) > 3 GROUP BY CAST(TRUNCATE(o_totalprice) AS INTEGER)"
            + " HAVING MAX(CAST(TRUNCATE(o_totalprice) AS INTEGER)) > 4"
            + " ORDER BY CAST(TRUNCATE(o_totalprice) AS INTEGER)");
  }

  /** The styles that write a date in digits, and those that write a time with it or alone. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          convert(varchar(10), [o_orderdate], 101) ; CAST(SUBSTRING(D, 6, 2) || '/' || SUBSTRING(D, 9, 2) || '/' || SUBSTRING(D, 1, 4) AS VARCHAR(10))
          convert(varchar(10), [o_orderdate], 104) ; CAST(SUBSTRING(D, 9, 2) || '.' || SUBSTRING(D, 6, 2) || '.' || SUBSTRING(D, 1, 4) AS VARCHAR(10))
          convert(varchar(8), [o_orderdate], 112) ; CAST(SUBSTRING(D, 1, 4) || SUBSTRING(D, 6, 2) || SUBSTRING(D, 9, 2) AS VARCHAR(8))
          convert(nvarchar(max), [o_orderdate], 23) ; CAST(SUBSTRING(D, 1, 4) || '-' || SUBSTRING(D, 6, 2) || '-' || SUBSTRING(D, 9, 2) AS VARCHAR)
          convert(varchar(10), [o_orderdate], 120) ; CAST(D AS VARCHAR(10))
          convert(varchar(10), [o_orderdate], 0) ; CAST(o_orderdate AS VARCHAR(10))
          convert(date, [o_orderdate], 103) ; CAST(o_orderdate AS DATE)
          convert(date, [o_clerk], 103) ; CAST(SUBSTRING(o_clerk, 7, 4) || '-' || SUBSTRING(o_clerk, 4, 2) || '-' || SUBSTRING(o_clerk, 1, 2) || SUBSTRING(o_clerk, 11) AS DATE)
          """)
  void a_style_plans_as_the_text_it_writes(String sqlServer, String chalkql) throws Exception {
    same(
        "select " + sqlServer + " as [v] from [orders]",
        "SELECT " + chalkql.replace("D", "CAST(o_orderdate AS VARCHAR)").replace("CAST(o_orderdate AS VARCHAR)ATE", "DATE")
            + " AS v FROM orders");
  }

  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          convert(varchar(10), [c_timestamp], 101) ; CAST(SUBSTRING(T, 6, 2) || '/' || SUBSTRING(T, 9, 2) || '/' || SUBSTRING(T, 1, 4) AS VARCHAR(10))
          convert(varchar(19), [c_timestamp], 120) ; CAST(SUBSTRING(T, 1, 19) AS VARCHAR(19))
          convert(varchar(5), [c_timestamp], 108) ; CAST(SUBSTRING(T, 12, 8) AS VARCHAR(5))
          convert(varchar(27), [c_timestamp], 121) ; CAST(SUBSTRING(T || CASE WHEN CHAR_LENGTH(T) = 19 THEN '.' ELSE '' END || '0000000', 1, 27) AS VARCHAR(27))
          convert(varchar(27), [c_timestamp], 126) ; CAST(CASE WHEN CHAR_LENGTH(T) = 19 THEN SUBSTRING(T, 1, 10) || 'T' || SUBSTRING(T, 12, 8) ELSE SUBSTRING(T, 1, 10) || 'T' || SUBSTRING(T || CASE WHEN CHAR_LENGTH(T) = 19 THEN '.' ELSE '' END || '0000000', 12, 16) END AS VARCHAR(27))
          convert(varchar(8), [c_time], 108) ; CAST(SUBSTRING(CAST(c_time AS VARCHAR), 1, 8) AS VARCHAR(8))
          convert(date, [c_timestamp], 101) ; CAST(c_timestamp AS DATE)
          convert(int, [c_decimal], 101) ; CAST(TRUNCATE(c_decimal) AS INTEGER)
          """)
  void a_style_of_a_time_plans_as_the_text_it_writes(String sqlServer, String chalkql) throws Exception {
    same(
        TYPES,
        "select " + sqlServer + " as [v] from [all_types]",
        "SELECT " + chalkql.replaceAll("\\bT\\b(?!')", "CAST(c_timestamp AS VARCHAR)") + " AS v FROM all_types");
  }

  /** What is not read is refused by name, where it stands, and never read as something near it. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          select 1 as [v] from [all_types] where [c_string] like '%[^0-9]%' ; [^ between two % signs
          select 1 as [v] from [all_types] where [c_string] like 'a[bc' ; a [ with no ] after it
          select 1 as [v] from [all_types] where [c_string] like 'a[]' ; a set of no characters
          select 1 as [v] from [all_types] where [c_string] like 'a[^]' ; a set of no characters
          select 1 as [v] from [all_types] where [c_string] like '[z-a]%' ; a range of characters that does not run
          select 1 as [v] from [all_types] where [c_string] like '[a-]%' ; a range of characters that does not run
          select 1 as [v] from [all_types] where [c_string] like '[!-~]%' ; ranges of up to 64 characters
          select 1 as [v] from [all_types] where [c_string] like '[A-Z][0-9]%' ; sets that stand for up to 64 patterns
          select 1 as [v] from [all_types] where [c_string] like '[a!%]' escape '!' ; its escape character within a set
          select 1 as [v] from [all_types] where [c_string] like 'a[b]!' escape '!' ; ends with its escape character
          select 1 as [v] from [all_types] where [c_string] like [c_nullable_string] ; what a row or another function gives
          select 1 as [v] from [all_types] where [c_string] like '%' + [c_nullable_string] ; what a row or another function gives
          select 1 as [v] from [all_types] where [c_string] like '%[' + ? + ']%' ; only where the whole pattern is written out
          select convert(varchar(10), [c_date], 100) as [v] from [all_types] ; not with the style 100
          select convert(varchar(10), [c_date], null) as [v] from [all_types] ; each written out as a number
          select convert(varchar(10), [c_date], 108) as [v] from [all_types] ; converts DATE as a text with the style 108
          select convert(varchar(10), [c_i32], 101) as [v] from [all_types] ; converts INTEGER as a text with the style 101
          select convert(date, [c_string], 126) as [v] from [all_types] ; converts a text as DATE with the style 126
          select cast([c_time] as time(8)) as [v] from [all_types] ; time has at most 7 digits of a second
          select convert(datetime2(9), [c_timestamp]) as [v] from [all_types] ; datetime2 has at most 7 digits of a second
          select cast([c_uuid] as varchar(35)) as [v] from [all_types] ; A uniqueidentifier as text takes 36 characters
          select round([c_decimal], 1, [c_i32]) as [v] from [all_types] ; third argument of ROUND is read only as a whole number, written out
          select cast([c_i32] as money) as [v] from [all_types] ; Unknown identifier 'money'
          select 1 & [c_string] | 1.5 as [v] from [all_types] ; Cannot apply 'BITOR'
          select [c_i32] @ 3 as [v] from [all_types] ; @ is not read where this statement has it
          select [c_i32] @ [c_i32] as [v] from [all_types] ; @ is not read where this statement has it
          select @4.5 as [v] from [all_types] ; @ is not read where this statement has it
          select @0x0F as [v] from [all_types] ; Cannot apply 'BITNOT'
          """)
  void what_is_not_read_is_refused_by_name(String sql, String because) {
    // The list is quoted by a character that one statement has, so it has another in its place.
    assertThatThrownBy(() -> plan(TYPES, sql.replace('@', '~'), StatementDialect.SQL_SERVER, null))
        .hasStackTraceContaining(because.replace("@", "~"))
        .satisfies(refusal -> assertThat(column(refusal)).isGreaterThan(1));
  }

  /** A statement that changes something is refused as one, and not for the first word the grammar has no use for. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      textBlock =
          """
          drop table [all_types] ; The DROP statement is not supported
          DROP TABLE nowhere.at_all ; The DROP statement is not supported
          alter table [all_types] add [extra] int null ; The ALTER statement is not supported
          create table [copies] ([id] int not null) ; The CREATE statement is not supported
          create unique index [i] on [all_types] ([id]) ; The CREATE statement is not supported
          truncate table [all_types] ; The TRUNCATE statement is not supported
          insert into [all_types] ([c_i32]) values (1) ; The INSERT statement is not supported
          update [all_types] set [c_i32] = 1 ; The UPDATE statement is not supported
          delete from [all_types] ; The DELETE statement is not supported
          select * into [copies] from [all_types] ; SELECT … INTO makes a table, and ChalkQL runs queries and never changes data
          """)
  void a_change_is_refused_as_one(String sql, String because) {
    assertThatThrownBy(() -> plan(TYPES, sql, StatementDialect.SQL_SERVER, null)).hasStackTraceContaining(because);
  }

  /** The same words name columns and tables where they are quoted, and a function where it is one. */
  @Test
  void a_word_that_begins_a_change_is_still_a_name() throws Exception {
    same(
        TYPES,
        "select [drop].[c_i32] as [create], truncate([drop].[c_decimal]) as [into] from [all_types] as [drop]",
        "SELECT c_i32 AS \"create\", TRUNCATE(c_decimal) AS \"into\" FROM all_types");
  }

  /** The column a refusal points at, or 0. */
  private static int column(Throwable refusal) {
    for (Throwable cause = refusal; cause != null; cause = cause.getCause()) {
      if (cause instanceof SqlParseException parse && parse.getPos() != null) {
        return parse.getPos().getColumnNum();
      }
      if (cause instanceof CalciteContextException positioned) {
        return positioned.getPosColumn();
      }
    }
    return 0;
  }

  /** The parameters a statement makes its own patterns of are named, and no others. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          select 1 as [v] from [all_types] where [c_i32] = ? and [c_string] like ? ; [1]
          select 1 as [v] from [all_types] where [c_string] not like '%' + ? + upper(concat(?, 'x')) and [c_i32] = ? ; [0, 1]
          select 1 as [v] from [all_types] where [c_string] + ? like 'x%' ; []
          select 1 as [v] from (select [c_string] from [all_types] where [c_string] like ?) as [t] where [t].[c_string] = ? ; [0]
          """)
  void the_parameters_a_pattern_is_made_of_are_named(String sql, String expected) throws Exception {
    for (StatementDialect dialect : StatementDialect.values()) {
      try (PlannerPipeline pipeline =
          PlannerPipeline.create(
              TYPES,
              PushdownPolicy.full(),
              SqlConformanceEnum.SQL_SERVER_2008,
              dialect,
              List.of(SqlLibrary.MSSQL),
              JoinPolicy.DEFAULT,
              BoundContext.EMPTY,
              PolicyOptions.DEFAULTS)) {
        String written = dialect == StatementDialect.SQL_SERVER ? sql : sql.replaceAll("[\\[\\]]", "").replace("+", "||");
        assertThat(pipeline.front(written).setPatternParameters())
            .hasToString(dialect == StatementDialect.SQL_SERVER ? expected : "[]");
      }
    }
  }

  /** The type a parameter was sent as counts where it is itself made a whole number, and nowhere else. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          select cast(? as int) as [v] ; DECIMAL(38, 1)
          select convert(bigint, ?) as [v] ; DECIMAL(38, 1)
          select try_cast(? as smallint) as [v] ; DECIMAL(38, 1)
          select {fn convert(?, SQL_INTEGER)} as [v] ; DECIMAL(38, 1)
          select 1 as [v] from [all_types] where [c_i32] = cast(? as int) ; DECIMAL(38, 1)
          select 1 as [v] from [all_types] where [c_i32] = ? ; INTEGER
          select cast(? as decimal(10, 2)) as [v] ; DECIMAL(10, 2)
          select cast(? as varchar(5)) as [v] ; VARCHAR(5)
          """)
  void a_parameter_made_whole_has_the_type_it_was_sent_as(String sql, String expected) throws Exception {
    chalk.ir.v1.Type sent =
        chalk.ir.v1.Type.newBuilder()
            .setKind(chalk.ir.v1.TypeKind.TYPE_KIND_DECIMAL)
            .setPrecision(38)
            .setScale(1)
            .setNullable(true)
            .build();
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            TYPES,
            PushdownPolicy.full(),
            SqlConformanceEnum.SQL_SERVER_2008,
            StatementDialect.SQL_SERVER,
            List.of(SqlLibrary.MSSQL),
            JoinPolicy.DEFAULT,
            BoundContext.EMPTY,
            PolicyOptions.DEFAULTS)) {
      assertThat(pipeline.front(sql, List.of(sent)).parameterRowType().getFieldList().get(0).getType())
          .hasToString(expected);
    }
  }

  /** NULL is the lowest value to SQL Server and the highest to ChalkQL. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          select [c_i32] from [all_types] order by [c_nullable_string], [c_string] desc ; SELECT c_i32 FROM all_types ORDER BY c_nullable_string NULLS FIRST, c_string DESC
          select [c_nullable_string] as [c] from [all_types] order by 1 desc ; SELECT c_nullable_string AS c FROM all_types ORDER BY 1 DESC NULLS LAST
          select [c_nullable_string] as [c] from [all_types] order by [c] ; SELECT c_nullable_string AS c FROM all_types ORDER BY c NULLS FIRST
          select top 3 [c_i32] from [all_types] order by [c_nullable_string] ; SELECT c_i32 FROM all_types ORDER BY c_nullable_string NULLS FIRST LIMIT 3
          select distinct [c_nullable_string] from [all_types] order by [c_nullable_string] ; SELECT DISTINCT c_nullable_string FROM all_types ORDER BY c_nullable_string NULLS FIRST
          select [c_nullable_string] from [all_types] union select [c_string] from [all_types] order by 1 ; SELECT c_nullable_string FROM all_types UNION SELECT c_string FROM all_types ORDER BY 1 NULLS FIRST
          select row_number() over (partition by [c_string] order by [c_nullable_string] desc) as [n] from [all_types] ; SELECT ROW_NUMBER() OVER (PARTITION BY c_string ORDER BY c_nullable_string DESC NULLS LAST) AS n FROM all_types
          select row_number() over [w] as [n] from [all_types] window [w] as (order by [c_nullable_string]) ; SELECT ROW_NUMBER() OVER w AS n FROM all_types WINDOW w AS (ORDER BY c_nullable_string NULLS FIRST)
          select [c_i32] from [all_types] order by [c_nullable_string] nulls last ; SELECT c_i32 FROM all_types ORDER BY c_nullable_string NULLS LAST
          """)
  void an_order_plans_with_null_as_its_lowest_value(String sqlServer, String chalkql) throws Exception {
    same(TYPES, sqlServer, chalkql);
  }

  /** Where a key is never NULL the order is the one an index and a table's own order have, and is read off them. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          select [o_orderkey] from [orders] order by [o_orderkey] ; SELECT o_orderkey FROM orders ORDER BY o_orderkey
          select [o_orderkey] from [orders] order by [o_custkey] desc ; SELECT o_orderkey FROM orders ORDER BY o_custkey DESC
          select row_number() over (order by [o_orderkey]) as [n] from [orders] ; SELECT ROW_NUMBER() OVER (ORDER BY o_orderkey) AS n FROM orders
          select [o_orderkey] from [orders] where [o_custkey] in (select top 3 [c_custkey] from [customer] order by [c_custkey]) ; SELECT o_orderkey FROM orders WHERE o_custkey IN (SELECT c_custkey FROM customer ORDER BY c_custkey LIMIT 3)
          """)
  void an_order_by_a_key_that_is_never_null_plans_as_chalkqls_own(String sqlServer, String chalkql) throws Exception {
    same(sqlServer, chalkql);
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
        "SELECT o_clerk || 'x' AS c, CAST(COUNT(1) AS INTEGER) AS n FROM orders WHERE o_clerk || 'y' <> 'zy'"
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

  /** SQL Server's functions, each as what ChalkQL writes for it. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          isnull([c_nullable_string], 'none') ; COALESCE(c_nullable_string, CAST('none' AS VARCHAR))
          isnull([c_i32], 2.7) ; COALESCE(c_i32, CAST(TRUNCATE(2.7) AS INTEGER))
          isnull(null, 2.7) ; COALESCE(NULL, 2.7)
          iif([c_i32] > 1, 'more', 'not') ; CASE WHEN c_i32 > 1 THEN 'more' ELSE 'not' END
          charindex('a', [c_string]) ; POSITION('a' IN c_string)
          charindex([c_string], 'abc') ; CASE WHEN CHAR_LENGTH(c_string) = 0 AND 'abc' IS NOT NULL THEN 0 ELSE POSITION(c_string IN 'abc') END
          year([c_date]) ; CAST(EXTRACT(YEAR FROM c_date) AS INTEGER)
          month([c_timestamp]) ; CAST(EXTRACT(MONTH FROM c_timestamp) AS INTEGER)
          day([c_date]) ; CAST(EXTRACT(DAY FROM c_date) AS INTEGER)
          datepart(ms, [c_timestamp]) ; CAST(TIMESTAMPDIFF(MILLISECOND, FLOOR(c_timestamp TO SECOND), c_timestamp) AS INTEGER)
          datepart(microsecond, [c_timestamp]) ; CAST(TIMESTAMPDIFF(MICROSECOND, FLOOR(c_timestamp TO SECOND), c_timestamp) AS INTEGER)
          round([c_decimal], 2) ; ROUND(c_decimal, 2)
          round([c_decimal], 2, 0) ; ROUND(c_decimal, 2)
          round([c_decimal], 2, 1) ; TRUNCATE(c_decimal, 2)
          concat([c_bool], [c_uuid]) ; COALESCE(FLAG(c_bool), '') || COALESCE(UPPER(CAST(c_uuid AS VARCHAR)), '')
          datediff(day, [c_date], '2026-12-02') ; CAST(TIMESTAMPDIFF(DAY, CAST(c_date AS DATE), CAST(CAST('2026-12-02' AS TIMESTAMP(7)) AS DATE)) AS INTEGER)
          datediff(month, [c_date], [c_timestamp]) ; CAST(TIMESTAMPDIFF(MONTH, FLOOR(CAST(c_date AS DATE) TO MONTH), FLOOR(CAST(c_timestamp AS DATE) TO MONTH)) AS INTEGER)
          datediff(hh, [c_timestamp], [c_timestamp]) ; CAST(TIMESTAMPDIFF(HOUR, FLOOR(CAST(c_timestamp AS TIMESTAMP(7)) TO HOUR), FLOOR(CAST(c_timestamp AS TIMESTAMP(7)) TO HOUR)) AS INTEGER)
          getdate() ; LOCALTIMESTAMP(3)
          getutcdate() ; LOCALTIMESTAMP(3)
          sysdatetime() ; LOCALTIMESTAMP(7)
          try_convert(int, [c_string]) ; TRY_CAST(c_string AS INTEGER)
          try_convert(int, [c_decimal]) ; TRY_CAST(TRUNCATE(c_decimal) AS INTEGER)
          """)
  void a_function_of_sql_servers_plans_as_what_it_means(String sqlServer, String chalkql) throws Exception {
    same(TYPES, "select " + sqlServer + " as [v] from [all_types]", "SELECT " + chalkql.replaceAll("FLAG\\((.*?)\\)", FLAG_AS_TEXT) + " AS v FROM all_types");
  }

  /** A flag as SQL Server writes one: 1, 0, or NULL where it is NULL. */
  private static final String FLAG_AS_TEXT = "CAST(CASE WHEN $1 THEN '1' WHEN NOT $1 THEN '0' END AS VARCHAR)";

  /** The types the grammar has no name for, in each of the four ways to convert. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          [c_i32] ; bit ; c_i32 <> 0 ; BOOLEAN
          [c_decimal] ; BIT ; c_decimal <> 0 ; BOOLEAN
          [c_bool] ; bit ; c_bool ; BOOLEAN
          [c_i32] ; nvarchar(max) ; c_i32 ; VARCHAR
          [c_i32] ; nvarchar ; c_i32 ; VARCHAR
          [c_string] ; nvarchar(5) ; c_string ; VARCHAR(5)
          [c_string] ; nvarchar ( 5 ) ; c_string ; VARCHAR(5)
          [c_i32] ; varchar(MAX) ; c_i32 ; VARCHAR
          [c_string] ; nchar(5) ; c_string ; CHAR(5)
          [c_binary] ; varbinary(max) ; c_binary ; VARBINARY
          [c_timestamp] ; datetime2 ; c_timestamp ; TIMESTAMP(7)
          [c_timestamp] ; datetime2(3) ; c_timestamp ; TIMESTAMP(3)
          [c_timestamp] ; time ; c_timestamp ; TIME(7)
          [c_timestamp] ; time(2) ; c_timestamp ; TIME(2)
          [c_timestamp] ; datetimeoffset(3) ; c_timestamp ; TIMESTAMP(3) WITH LOCAL TIME ZONE
          [c_string] ; uniqueidentifier ; c_string ; UUID
          [c_bool] ; int ; CASE WHEN c_bool THEN 1 WHEN NOT c_bool THEN 0 END ; INTEGER
          [c_bool] ; decimal(3, 1) ; CASE WHEN c_bool THEN 1 WHEN NOT c_bool THEN 0 END ; DECIMAL(3, 1)
          [c_bool] ; varchar(1) ; CASE WHEN c_bool THEN '1' WHEN NOT c_bool THEN '0' END ; VARCHAR(1)
          """)
  void a_type_of_sql_servers_is_chalkqls(String value, String type, String read, String chalkql) throws Exception {
    String expected = "SELECT %s(" + read + " AS " + chalkql + ") AS v FROM all_types";
    same(TYPES, "select cast(" + value + " as " + type + ") as [v] from [all_types]", expected.formatted("CAST"));
    same(TYPES, "select convert(" + type + ", " + value + ") as [v] from [all_types]", expected.formatted("CAST"));
    same(TYPES, "select try_cast(" + value + " as " + type + ") as [v] from [all_types]", expected.formatted("TRY_CAST"));
    same(TYPES, "select try_convert(" + type + ", " + value + ") as [v] from [all_types]", expected.formatted("TRY_CAST"));
  }

  /** A flag written out is that flag, so that a filter by one is the filter it is in ChalkQL. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          [c_bool] = cast(1 as bit) ; c_bool = TRUE
          [c_bool] = cast(0 as bit) ; c_bool = FALSE
          [c_bool] <> convert(bit, 1) ; c_bool <> TRUE
          cast(1 as bit) = cast(0 as bit) ; TRUE = FALSE
          @[c_bool] = cast(1 as bit) ; NOT c_bool = TRUE
          [c_i32] & 4 = 4 ; BITAND(c_i32, 4) = 4
          [c_i32] & 4 <> 0 and [c_i32] | 1 > 3 ; BITAND(c_i32, 4) <> 0 AND BITOR(c_i32, 1) > 3
          """)
  void a_filter_on_bits_plans_as_chalkqls_own(String sqlServer, String chalkql) throws Exception {
    same(TYPES, "select [c_i32] from [all_types] where " + sqlServer.replace('@', '~'), "SELECT c_i32 FROM all_types WHERE " + chalkql);
  }

  /** SQL Server takes these with + and -, from left to right and after * and /, and ~ before them all. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      quoteCharacter = '~',
      textBlock =
          """
          [c_i32] & 6 ; BITAND(c_i32, 6)
          [c_i64] | [c_i16] ; BITOR(c_i64, c_i16)
          [c_i32] ^ 6 ; BITXOR(c_i32, 6)
          @[c_i32] ; BITNOT(c_i32)
          1 | 3 & [c_i32] ; BITAND(BITOR(1, 3), c_i32)
          [c_i32] + 1 & 3 ; BITAND(c_i32 + 1, 3)
          [c_i32] & 3 + 1 ; BITAND(c_i32, 3) + 1
          [c_i32] & 3 * 2 ; BITAND(c_i32, 3 * 2)
          [c_i32] ^ 1 - 2 | 4 ; BITOR(BITXOR(c_i32, 1) - 2, 4)
          @[c_i32] & @[c_i64] ; BITAND(BITNOT(c_i32), BITNOT(c_i64))
          [c_i32] + @[c_i32] ; c_i32 + BITNOT(c_i32)
          @@[c_i32] ; BITNOT(BITNOT(c_i32))
          [c_i32] & @4 ; BITAND(c_i32, BITNOT(4))
          @4 | @@1 ; BITOR(BITNOT(4), BITNOT(BITNOT(1)))
          case when [c_bool] = 1 then @1 else (@2) end ; CASE WHEN c_bool = 1 THEN BITNOT(1) ELSE BITNOT(2) END
          -@[c_i32] ; -BITNOT(c_i32)
          @([c_i32] | 1) * 2 ; BITNOT(BITOR(c_i32, 1)) * 2
          [c_i32] & (([c_i64]) + 1) ; BITAND(c_i32, c_i64 + 1)
          [c_i32] & ((1 | [c_i64])) ; BITAND(c_i32, BITOR(1, c_i64))
          [c_i32] & (select 1) ; BITAND(c_i32, (SELECT 1))
          [c_i32] & cast([c_string] as int) ; BITAND(c_i32, CAST(c_string AS INTEGER))
          [c_i32] & case when [c_bool] = 1 then 2 else 3 end ; BITAND(c_i32, CASE WHEN c_bool = 1 THEN 2 ELSE 3 END)
          [c_string] + '@&|^' + /* @ & */ 'x' ; c_string || '@&|^' || 'x'
          @[c_bool] ; NOT c_bool
          [c_bool] ^ cast(1 as bit) ; c_bool <> TRUE
          [c_bool] & [c_i32] ; BITAND(CASE WHEN c_bool THEN 1 WHEN NOT c_bool THEN 0 END, c_i32)
          """)
  void an_operator_on_bits_plans_as_chalkqls_function(String sqlServer, String chalkql) throws Exception {
    // The list is quoted by the character it is about, so it has another in its place.
    same(
        TYPES,
        "select " + sqlServer.replace('@', '~') + " as [v] from [all_types]",
        "SELECT " + chalkql.replace('@', '~') + " AS v FROM all_types");
  }

  /** A count is an int and a big one a bigint, in every clause and over a window, and one expression throughout. */
  @Test
  void a_count_is_an_int() throws Exception {
    same(
        "select [o_clerk], count(*) as [n], count(distinct [o_custkey]) + 1 as [d], count_big(*) as [b] from [orders]"
            + " group by [o_clerk] having count(*) > 5 order by count(*) desc, [o_clerk]",
        "SELECT o_clerk, CAST(COUNT(*) AS INTEGER) AS n, CAST(COUNT(DISTINCT o_custkey) AS INTEGER) + 1 AS d, COUNT(*) AS b"
            + " FROM orders GROUP BY o_clerk HAVING CAST(COUNT(*) AS INTEGER) > 5 ORDER BY CAST(COUNT(*) AS INTEGER) DESC, o_clerk");
    same(
        "select distinct count(*) as [n] from [orders] group by [o_clerk] order by count(*)",
        "SELECT DISTINCT CAST(COUNT(*) AS INTEGER) AS n FROM orders GROUP BY o_clerk ORDER BY CAST(COUNT(*) AS INTEGER)");
    same(
        "select [o_orderkey], count(*) over (partition by [o_custkey]) as [n], count_big([o_clerk]) over (order by [o_orderkey]) as [b] from [orders]",
        "SELECT o_orderkey, CAST(COUNT(*) OVER (PARTITION BY o_custkey) AS INTEGER) AS n, COUNT(o_clerk) OVER (ORDER BY o_orderkey) AS b FROM orders");
  }

  /** A pivot takes an aggregate and nothing around it, so its count is a bigint. */
  @Test
  void a_count_in_a_pivot_is_a_bigint() throws Exception {
    same(
        "select [p].[F], [p].[O] from (select [o_orderstatus], [o_orderkey] from [orders])"
            + " [$Pivot] pivot (count([o_orderkey]) for [o_orderstatus] in ([F], [O])) as [p]",
        "SELECT p.\"F\", p.\"O\" FROM (SELECT o_orderstatus, o_orderkey FROM orders)"
            + " PIVOT (COUNT(o_orderkey) FOR o_orderstatus IN ('F' AS \"F\", 'O' AS \"O\")) AS p");
  }

  /** What is made an int or a flag here is still filtered on in the database that has it. */
  @Test
  void a_database_is_still_sent_the_filter() throws Exception {
    RegisteredCatalog remote =
        new CatalogRegistry()
            .register(TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.postgresProfile()));

    assertThat(
            plan(
                remote,
                "select [o_custkey], count(*) as [n] from [db].[orders] where [o_custkey] > 7 group by [o_custkey] having count(*) > 5",
                StatementDialect.SQL_SERVER,
                null))
        .startsWith("SourceToLocalConverter")
        .contains("SourceFilter(condition=[>(CAST($1):INTEGER NOT NULL, 5)])", "SourceAggregate")
        .doesNotContain("Chalk");
  }

  /** A row limit from a parameter is that parameter's, wherever the others are. */
  @Test
  void a_top_from_a_parameter_plans_as_the_limit_it_is() throws Exception {
    assertThat(plan(TYPES, "select top (?) [c_i32] from [all_types] where [c_string] = ? and [c_i32] > ? order by [c_i32]", StatementDialect.SQL_SERVER, null))
        .isEqualTo(
            plan(TYPES, "SELECT c_i32 FROM all_types WHERE c_string = ? AND c_i32 > ? ORDER BY c_i32 LIMIT ?", StatementDialect.CHALKQL, null)
                .replace("?0", "?a").replace("?1", "?2").replace("?a", "?1")
                .replaceAll("fetch=\\[\\?2]", "fetch=[?0]"));
  }

  /** NULL is the lowest value in a list's order too, and the order of a key that is never NULL says nothing of it. */
  @Test
  void a_list_has_null_where_sql_server_puts_it() throws Exception {
    same(
        TYPES,
        "select string_agg([c_string], ',') within group (order by [c_nullable_string]) as [v] from [all_types]",
        "SELECT LISTAGG(c_string, ',') WITHIN GROUP (ORDER BY c_nullable_string NULLS FIRST) AS v FROM all_types");
    same(
        TYPES,
        "select string_agg([c_string], ',') within group (order by [c_nullable_string] desc) as [v] from [all_types]",
        "SELECT LISTAGG(c_string, ',') WITHIN GROUP (ORDER BY c_nullable_string DESC NULLS LAST) AS v FROM all_types");
    same(
        TYPES,
        "select string_agg([c_string], ',') within group (order by [c_i32] desc) as [v] from [all_types]",
        "SELECT LISTAGG(c_string, ',') WITHIN GROUP (ORDER BY c_i32 DESC) AS v FROM all_types");
    same(
        TYPES,
        "select string_agg([c_string], ',') within group (order by [c_i32]) as [v] from [all_types]",
        "SELECT LISTAGG(c_string, ',') WITHIN GROUP (ORDER BY c_i32) AS v FROM all_types");
  }

  private static String inDatabase(String database, String sql) throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            CORPUS.catalog(),
            PushdownPolicy.full(),
            SqlConformanceEnum.SQL_SERVER_2008,
            StatementDialect.SQL_SERVER,
            List.of(SqlLibrary.MSSQL),
            JoinPolicy.DEFAULT,
            BoundContext.EMPTY,
            PolicyOptions.DEFAULTS)) {
      pipeline.statementDatabase(database);
      return pipeline.plan(sql, true).physicalPlanText().replaceAll(", id = \\d+", "");
    }
  }

  /** The database a client is connected to may come before a schema, and no other may. */
  @Test
  void a_name_may_begin_with_the_database_it_is_in() throws Exception {
    String schema = CORPUS.catalog().descriptor().getSchemas(0).getName();
    String plain =
        inDatabase("", "select [o].[o_orderkey] from [" + schema + "].[orders] as [o] where [o].[o_custkey] in (select [c_custkey] from [" + schema + "].[customer])");
    String named =
        "select [o].[o_orderkey] from [Desk].[" + schema + "].[orders] as [o] where [o].[o_custkey] in (select [c_custkey] from [desk].[" + schema + "].[customer])";

    assertThat(inDatabase("desk", named)).isEqualTo(plain);
    assertThat(inDatabase("desk", "select [desk].[" + schema + "].[orders].[o_orderkey] from [desk].[" + schema + "].[orders]"))
        .isEqualTo(inDatabase("", "select [orders].[o_orderkey] from [" + schema + "].[orders]"));
    // A database called what the schema is: one part is taken off, and not both.
    assertThat(inDatabase(schema, "select [o_orderkey] from [" + schema + "].[" + schema + "].[orders]"))
        .isEqualTo(inDatabase("", "select [o_orderkey] from [" + schema + "].[orders]"));
    assertThatThrownBy(() -> inDatabase("other", named)).hasStackTraceContaining("not found");
    assertThatThrownBy(() -> inDatabase("", named)).hasStackTraceContaining("not found");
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
