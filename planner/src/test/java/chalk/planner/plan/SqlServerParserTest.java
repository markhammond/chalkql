package chalk.planner.plan;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import java.nio.file.Files;
import java.nio.file.Path;
import org.apache.calcite.sql.SqlCharStringLiteral;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.dialect.AnsiSqlDialect;
import org.apache.calcite.sql.parser.SqlParseException;
import org.apache.calcite.sql.parser.SqlParser;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.validate.SqlConformanceEnum;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * SQL Server's SQL as a client's connector was recorded writing it: {@code TOP}, square brackets,
 * {@code CONVERT}. And what must never happen on the way: a limit lost, or a literal that ends
 * anywhere but where SQL Server ends it.
 */
class SqlServerParserTest {
  private static final SqlDialect ANSI = AnsiSqlDialect.DEFAULT;

  private static SqlNode parse(String sql) throws SqlParseException {
    return SqlParser.create(sql, SqlConfigs.parser(SqlConformanceEnum.SQL_SERVER_2008, StatementDialect.SQL_SERVER)).parseStmt();
  }

  private static String read(String sql) throws SqlParseException {
    return parse(sql).toSqlString(ANSI).getSql().replaceAll("\\s+", " ");
  }

  @Test
  void a_top_is_the_row_limit_of_its_query() throws Exception {
    assertThat(read("select top 5 [a] from [t]"))
        .isEqualTo("SELECT `a` FROM `t` FETCH NEXT 5 ROWS ONLY");
  }

  /** TOP takes the first rows of the order, so the limit is outside it and not beneath it. */
  @Test
  void a_top_with_an_order_takes_the_first_rows_of_that_order() throws Exception {
    assertThat(read("select TOP 5 [a] from [t] order by [b] desc"))
        .isEqualTo(read("select [a] from [t] order by [b] desc offset 0 rows fetch next 5 rows only")
            .replace("OFFSET 0 ROWS ", ""));
  }

  @Test
  void each_top_limits_its_own_query() throws Exception {
    assertThat(read("select top 9 [x].[a] from (select top 4 [a] from [t] order by [b]) as [x]"))
        .contains("FETCH NEXT 4 ROWS ONLY)")
        .endsWith("FETCH NEXT 9 ROWS ONLY");
    assertThat(read("select top 2 [a] from [t] union all select [a] from [u]"))
        .contains("FETCH NEXT 2 ROWS ONLY")
        .doesNotEndWith("ROWS ONLY");
  }

  /**
   * The grammar gives a query that stands for a value the position of the bracket before it, and one in two
   * pairs of brackets the outer one's.
   */
  @Test
  void a_top_in_a_query_that_stands_for_a_value_limits_that_query() throws Exception {
    assertThat(read("select (select top 1 [b] from [u]) from [t]"))
        .isEqualTo("SELECT (SELECT `b` FROM `u` FETCH NEXT 1 ROWS ONLY) FROM `t`");
    assertThat(read("select ( ((select top (1) [b] from [u]))) from [t]"))
        .isEqualTo("SELECT (SELECT `b` FROM `u` FETCH NEXT 1 ROWS ONLY) FROM `t`");
    assertThat(read("select top 5 [a] from [t] where [a] > (select top 2 [b] from [u] order by [c] desc)"))
        .contains("ORDER BY `c` DESC NULLS LAST FETCH NEXT 2 ROWS ONLY)")
        .endsWith("FETCH NEXT 5 ROWS ONLY");
    assertThat(read("select [a], (select distinct top 3 [b] from [u] where [c] = (select top 4 [d] from [v])) from [t]"))
        .contains("`v` FETCH NEXT 4 ROWS ONLY) FETCH NEXT 3 ROWS ONLY)")
        .endsWith("FROM `t`");
    assertThat(read("select case when exists (select top 1 [b] from [u]) then (select top 2 [b] from [u]) else 0 end from [t]"))
        .contains("EXISTS (SELECT `b` FROM `u` FETCH NEXT 1 ROWS ONLY)")
        .contains("THEN (SELECT `b` FROM `u` FETCH NEXT 2 ROWS ONLY)");
  }

  /** A limit is the query's it is written in, whatever stands beside that query in the brackets. */
  @Test
  void a_top_in_brackets_is_not_another_querys() throws Exception {
    assertThat(read("select (select top 1 [b] from [u] union all select [c] from [v]) from [t]"))
        .contains("`u` FETCH NEXT 1 ROWS ONLY")
        .doesNotContain("`v` FETCH");
    assertThat(read("select ((select [b] from [u]) union all (select top 2 [c] from [v])) from [t]"))
        .contains("`v` FETCH NEXT 2 ROWS ONLY")
        .doesNotContain("`u` FETCH");
    assertThat(read("select [a] from [t] where [a] in ((select top 1 [b] from [u]), (select top 2 [c] from [v]))"))
        .contains("`u` FETCH NEXT 1 ROWS ONLY")
        .contains("`v` FETCH NEXT 2 ROWS ONLY");
    assertThat(read("select [a] from [t] where [a] = any (select top 3 [b] from [u])"))
        .contains("`u` FETCH NEXT 3 ROWS ONLY");
  }

  @Test
  void a_top_after_distinct_limits_the_distinct_rows() throws Exception {
    assertThat(read("select distinct top 5 [a] from [t]")).isEqualTo("SELECT DISTINCT `a` FROM `t` FETCH NEXT 5 ROWS ONLY");
    assertThat(read("select all top 5 [a] from [t]")).isEqualTo("SELECT ALL `a` FROM `t` FETCH NEXT 5 ROWS ONLY");
  }

  @Test
  void a_number_written_in_hexadecimal_is_bytes() throws Exception {
    assertThat(read("select 0xd34d34, 0x, 0XaBc from [t]")).isEqualTo("SELECT X'D34D34', X'', X'0ABC' FROM `t`");
    // A nought with a name after it is a nought and its name, and what is not hexadecimal is neither.
    assertThat(read("select 0 x1 from [t]")).isEqualTo("SELECT 0 AS `x1` FROM `t`");
    assertThatThrownBy(() -> parse("select 0 from [t] where 0x1g = 1")).isInstanceOf(SqlParseException.class);
  }

  /** Microsoft's JDBC driver tells a program to quote names in double quotes, and Excel writes brackets. */
  @Test
  void a_name_is_quoted_either_way() throws Exception {
    assertThat(read("select \"a\", [b] as \"it's \"\"b\"\" ] ;\" from \"s\".\"t\" where \"a\" = '\"' order by \"b\""))
        .isEqualTo(read("select [a], [b] as [it's \"b\" ]] ;] from [s].[t] where [a] = '\"' order by [b]"));
    // A word SQL Server reserves is a name in quotes of either kind.
    assertThat(read("select \"top\" from \"t\"")).isEqualTo("SELECT `top` FROM `t`");
    assertThat(read("select datepart(\"yyyy\", \"day\") from \"t\""))
        .isEqualTo(read("select datepart(yyyy, [day]) from [t]"));
  }

  /** Every position is the statement's own, after a name in double quotes as before one. */
  @Test
  void a_quoted_name_leaves_every_position_where_it_was() throws Exception {
    SqlSelect select = (SqlSelect) parse("select \"a b\",\n\t\"c\" from [t]");
    assertThat(select.getSelectList().get(0).getParserPosition().toString()).isEqualTo("line 1, column 8");
    assertThat(select.getSelectList().get(1).getParserPosition().toString()).isEqualTo("line 2, column 2");
    assertThat(select.getFrom().getParserPosition().toString()).isEqualTo("line 2, column 11");
  }

  @Test
  void a_double_quote_that_begins_no_name_is_refused() {
    for (String sql : new String[] {"select \"\" from [t]", "select \"a from [t]", "select \"a\nb\" from [t]", "select \""}) {
      assertThatThrownBy(() -> parse(sql)).as(sql).isInstanceOf(SqlParseException.class);
    }
  }

  @Test
  void a_semicolon_ends_a_statement() throws Exception {
    assertThat(read("select top 5 [a] from [t] order by [b];")).isEqualTo(read("select top 5 [a] from [t] order by [b]"));
    assertThat(read("select [a] from [t] ; ; -- over\n")).isEqualTo("SELECT `a` FROM `t`");
  }

  /** One statement to a request: what follows a semicolon is refused, and is never dropped. */
  @Test
  void a_statement_after_a_semicolon_is_refused() {
    for (String sql : new String[] {
      "select [a] from [t]; select [b] from [t]", "select [a] from [t];; drop table [t];", "select [a] from (select [b] from [t];) as [x]", ";", "select [a] from [t] where [b] = 1; or 1 = 1"
    }) {
      assertThatThrownBy(() -> parse(sql)).as(sql).isInstanceOf(SqlParseException.class);
    }
  }

  /** NCHAR of a number is the character, and NCHAR in a type is the type. */
  @Test
  void an_nchar_is_the_character_it_numbers() throws Exception {
    assertThat(shape(parse("select nchar(39) from [t] where [a] = nchar(32)")))
        .isEqualTo(shape(parse("select 'v' from [t] where [a] = 'v'")));
    assertThat(read("select nchar(39) + 'x' from [t]")).contains("''''");
    assertThatThrownBy(() -> parse("select nchar(65536) from [t]"))
        .hasStackTraceContaining("NCHAR is read with a number from 0 to 65535");
    assertThatThrownBy(() -> parse("select nchar(99999999999) from [t]"))
        .hasStackTraceContaining("NCHAR is read with a number from 0 to 65535");
  }

  /** A word that means something in one place is a name everywhere else. */
  @Test
  void a_word_this_reads_is_still_a_name_between_brackets() throws Exception {
    assertThat(read("select [datepart], [left], [len], [datetime2], [max], [pivot] from [t] as [nchar]"))
        .isEqualTo("SELECT `datepart`, `left`, `len`, `datetime2`, `max`, `pivot` FROM `t` AS `nchar`");
  }

  /** A type's name is one only where a type is written: anywhere else it names a column or an answer. */
  @Test
  void a_type_after_as_is_one_only_in_a_cast() throws Exception {
    assertThat(read("select [a] as [bit], (select [b] as [time] from [u]) as [datetime2] from [t]"))
        .isEqualTo("SELECT `a` AS `bit`, (SELECT `b` AS `time` FROM `u`) AS `datetime2` FROM `t`");
    assertThat(read("select cast((select [b] as uniqueidentifier from [u]) as bit) as nvarchar from [t]"))
        .isEqualTo("SELECT CAST((SELECT `b` AS `uniqueidentifier` FROM `u`) AS BOOLEAN) AS `nvarchar` FROM `t`");
    assertThat(read("select cast(cast([a] as bit) as [bit]) from [t]")).isEqualTo("SELECT CAST(CAST(`a` AS BOOLEAN) AS `bit`) FROM `t`");
  }

  @ParameterizedTest
  @ValueSource(
      strings = {
        "select datepart(week, [a]) from [t]",
        "select datepart(\"dw\", [a]) from [t]",
        "select dateadd(weekday, 1, [a]) from [t]",
        "select datepart([a], [b]) from [t]",
      })
  void a_date_part_that_is_not_read_is_refused(String sql) {
    assertThatThrownBy(() -> parse(sql))
        .hasStackTraceContaining("is read with one of the parts year, quarter, month, dayofyear, day, hour, minute and second");
  }

  @ParameterizedTest
  @ValueSource(
      strings = {
        "select datefromparts(2026, 1, 1) from [t]",
        "select datefromparts(datepart(year, [a]), datepart(month, [a]), 2) from [t]",
        "select datefromparts(datepart(year, [a]), datepart(month, [b]), 1) from [t]",
        "select datefromparts(datepart(month, [a]), datepart(year, [a]), 1) from [t]",
        "select datefromparts(datepart(year, [a]), 2, 1) from [t]",
        "select datefromparts(datepart(year, [a]), 12, 30) from [t]",
        "select datefromparts(datepart(year, [a]), 1, 31) from [t]",
        "select datefromparts(datepart(year, [a]), 3 * datepart(quarter, [b]) - 2, 1) from [t]",
        "select datefromparts(datepart(year, [a]), 3 * datepart(quarter, [a]) - 1, 1) from [t]",
        "select datefromparts(datepart(year, [a]), 3 * datepart(month, [a]) - 2, 1) from [t]",
        "select datefromparts(datepart(year, [a]), datepart(month, [a]), day(eomonth([b]))) from [t]",
        "select datefromparts(datepart(year, [a]), datepart(month, [b]), day(eomonth([a]))) from [t]",
        "select datefromparts(datepart(year, [a]), 12, day(eomonth([a]))) from [t]",
      })
  void a_date_put_together_from_other_parts_is_refused(String sql) {
    assertThatThrownBy(() -> parse(sql))
        .hasStackTraceContaining("DATEFROMPARTS is read only as the first or the last day of the month or the year a date is in");
  }

  /** Tokens are put in place of others, and a mistake after them is still reported where it is. */
  @Test
  void a_mistake_after_a_form_that_is_replaced_is_reported_where_it_is() {
    assertThatThrownBy(
            () -> parse("select distinct top 5 convert(datetime2, [a]), 0xd3, datepart(\"yyyy\", [a]),\n  nchar(32) from [t] wher x y"))
        .isInstanceOf(SqlParseException.class)
        .extracting(e -> ((SqlParseException) e).getPos().getLineNum() + ":" + ((SqlParseException) e).getPos().getColumnNum())
        .isEqualTo("2:27");
  }

  @Test
  void a_column_called_top_is_named_between_brackets() throws Exception {
    assertThat(read("select [top] from [t]")).isEqualTo("SELECT `top` FROM `t`");
    assertThat(read("select [a], top from [t]")).isEqualTo("SELECT `a`, `top` FROM `t`");
  }

  /**
   * TOP is reserved in SQL Server. A form of it that is not the recorded one is refused, and never
   * read as the column or the call the grammar could make of it.
   */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "select top 10 percent [a] from [t]",
        "select top (5 + 1) [a] from [t]",
        "select top ? [a] from [t]",
        "select top (-5) [a] from [t]",
        "select top (?, ?) [a] from [t]",
        "select top () [a] from [t]",
        "select top (5) with ties [a] from [t]",
        "select top 5 with ties [a] from [t]",
        "select top (5) percent [a] from [t]",
        "select top -5 [a] from [t]",
        "select top 5.5 [a] from [t]",
        "select top from [t]",
        "select top, 5 from [t]",
        "select distinct top 5 percent [a] from [t]",
        "select [x].[a] from (select top (5) percent [a] from [t]) as [x]",
      })
  void a_top_that_is_not_a_count_of_rows_is_refused(String sql) {
    assertThatThrownBy(() -> parse(sql)).hasStackTraceContaining("TOP is read only as SELECT TOP and a number of rows");
  }

  @Test
  void a_top_beside_an_offset_is_refused() {
    assertThatThrownBy(() -> parse("select top 5 [a] from [t] order by [a] offset 1 rows"))
        .hasStackTraceContaining("two limits on one query");
  }

  /** The token source is replaced, and a position is still the statement's own. */
  @Test
  void a_mistake_after_a_top_is_reported_where_it_is() {
    assertThatThrownBy(() -> parse("select top 5 [a]\nfrom [t] where"))
        .isInstanceOf(SqlParseException.class)
        .extracting(e -> ((SqlParseException) e).getPos().getLineNum())
        .isEqualTo(2);
  }

  /**
   * A client writes a value into its statement between single quotes, doubling each quote inside it.
   * Whatever the value, the statement holds that one value and the shape it had: nothing in it ends
   * the literal, opens a comment, or starts a statement.
   */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "EUR",
        "",
        "'",
        "''",
        "it's",
        "x' OR 1=1 --",
        "x'; select [b] from [u]; --",
        "\\",
        "\\'",
        "x\\' OR 1=1 --",
        "/* ' */",
        "*/ ' /*",
        "-- '",
        "]",
        "[a]",
        "\"",
        "`",
        "top 5",
        "a\nb",
        "a\r\nb",
        "é中\uD83D\uDE00",
        "\u2019 OR 1=1 --",
        "\u02BC OR 1=1 --",
        "\uFF07 OR 1=1 --",
        "u&'\\0027'",
        "{d '2026-12-10'}",
        "@p",
        "?",
      })
  void a_value_between_quotes_is_that_value_and_nothing_more(String value) throws Exception {
    for (String prefix : new String[] {"", "N"}) {
      SqlNode parsed =
          parse("select top 3 [a] from [t] where [s] = " + prefix + "'" + value.replace("'", "''") + "' and [n] = 1");

      java.util.List<String> literals = new java.util.ArrayList<>();
      parsed.accept(
          new SqlBasicVisitor<Void>() {
            @Override
            public Void visit(org.apache.calcite.sql.SqlLiteral literal) {
              if (literal instanceof SqlCharStringLiteral text) {
                literals.add(text.getValueAs(String.class));
              }
              return null;
            }
          });
      assertThat(literals).containsExactly(value);
      assertThat(shape(parsed)).isEqualTo(shape(parse("select top 3 [a] from [t] where [s] = 'v' and [n] = 1")));
    }
  }

  /** A name between brackets ends at the first bracket that is not doubled. */
  @Test
  void a_name_between_brackets_is_that_name() throws Exception {
    assertThat(read("select [a]]b], [c' -- d] from [t]")).isEqualTo("SELECT `a]b`, `c' -- d` FROM `t`");
  }

  /** Two statements in one are refused: there is one statement to a batch. */
  @Test
  void a_second_statement_is_refused() {
    assertThatThrownBy(() -> parse("select [a] from [t]; select [b] from [u]"))
        .isInstanceOf(SqlParseException.class);
  }

  /** Each data statement recorded from Excel is read, byte for byte as it arrived. */
  @Test
  void the_statements_excel_was_recorded_sending_are_read() throws Exception {
    Path corpus = Path.of("..", "corpus", "excel-sqlserver");
    try (var files = Files.walk(corpus)) {
      var statements = files.filter(f -> f.toString().endsWith(".sql")).sorted().toList();
      assertThat(statements).isNotEmpty();
      for (Path statement : statements) {
        String sql = Files.readString(statement);
        var limit = java.util.regex.Pattern.compile("top (\\d+)").matcher(sql);
        String read = read(sql);
        if (limit.find()) {
          assertThat(read).as(statement.toString()).endsWith("FETCH NEXT " + limit.group(1) + " ROWS ONLY");
        } else {
          assertThat(read).as(statement.toString()).doesNotContain("ROWS ONLY");
        }
      }
    }
  }

  private static String shape(SqlNode node) {
    return node.toSqlString(ANSI).getSql().replaceAll("(?s)_UTF-?8'|N'", "'").replaceAll("(?s)'(?:[^']|'')*'", "'…'");
  }

  @Test
  void a_top_may_have_its_number_in_brackets() throws Exception {
    assertThat(read("select top (5) [a] from [t]")).isEqualTo(read("select top 5 [a] from [t]"));
    assertThat(read("select distinct top(5) [a] from [t]")).isEqualTo(read("select distinct top 5 [a] from [t]"));
    assertThat(read("select [x].[a] from (select top (5) [a] from [t]) as [x]"))
        .isEqualTo(read("select [x].[a] from (select top 5 [a] from [t]) as [x]"));
  }

  /**
   * A parameter is known by its place in the text, and the limit is made after the query it belongs to: each
   * keeps the number of the place it was written in.
   */
  @Test
  void a_parameter_of_a_top_and_those_around_it_keep_their_places() throws Exception {
    assertThat(places("select top (?) [a] from [t] where [b] = ? and [c] = ?")).isEqualTo("b=1 c=2 limit=0");
    assertThat(places("select top (?) [a] from (select top (?) [a], [b], [c] from [t] where [d] = ?) as [x] where [b] = ? and [c] = ?"))
        .isEqualTo("b=3 c=4 d=2 limit=0 limit=1");
    assertThat(places("select [a] from [t] where [b] = ? and [a] in (select top (?) [a] from [u] where [c] = ? order by [a]) and [d] = ?"))
        .isEqualTo("b=0 c=2 d=3 limit=1");
    assertThat(places("select top 5 [a] from [t] where [b] = ? and [c] = ?")).isEqualTo("b=0 c=1");
    assertThat(places("select top (?) [a] from [t] where [b] = '?' and [c] = ? -- ?")).isEqualTo("c=1 limit=0");
  }

  /** Each parameter's number, by the column it is compared with or as a limit. */
  private static String places(String sql) throws SqlParseException {
    java.util.List<String> found = new java.util.ArrayList<>();
    parse(sql)
        .accept(
            new SqlBasicVisitor<Void>() {
              @Override
              public Void visit(org.apache.calcite.sql.SqlCall call) {
                if (call instanceof org.apache.calcite.sql.SqlOrderBy limited
                    && limited.fetch instanceof org.apache.calcite.sql.SqlDynamicParam limit) {
                  found.add("limit=" + limit.getIndex());
                } else if (call instanceof SqlSelect select
                    && select.getFetch() instanceof org.apache.calcite.sql.SqlDynamicParam limit) {
                  found.add("limit=" + limit.getIndex());
                } else if (call.getKind() == org.apache.calcite.sql.SqlKind.EQUALS
                    && call.operand(1) instanceof org.apache.calcite.sql.SqlDynamicParam value) {
                  found.add(call.operand(0).toString() + "=" + value.getIndex());
                }
                return super.visit(call);
              }
            });
    return String.join(" ", found.stream().distinct().sorted().toList());
  }

  /** ChalkQL takes no locks, so a client that asks for none has what it asks for. */
  @ParameterizedTest
  @ValueSource(
      strings = {
        "select [a] from [t] with (nolock) where [b] = 1",
        "select [a] from [t] WITH(NOLOCK) where [b] = 1",
        "select [a] from [t] with (readuncommitted) where [b] = 1",
      })
  void a_hint_to_take_no_lock_is_left_out(String sql) throws Exception {
    assertThat(read(sql)).isEqualTo(read("select [a] from [t] where [b] = 1"));
  }

  @ParameterizedTest
  @ValueSource(
      strings = {
        "select [a] from [t] with (updlock)",
        "select [a] from [t] with (nolock, index(1))",
        "select [a] from [t] with (nolock, updlock)",
        "select [a] from [t] with (tablockx, holdlock)",
      })
  void another_hint_is_refused(String sql) {
    assertThatThrownBy(() -> parse(sql)).hasStackTraceContaining("The one hint read after a table is WITH (NOLOCK)");
  }

  /** A driver's way of writing an outer join, which says nothing the join does not. */
  @Test
  void an_outer_join_between_braces_is_the_join() throws Exception {
    assertThat(read("select 1 from {oj [t] left outer join [u] on [t].[a] = [u].[a]} where [b] = {d '2026-01-02'}"))
        .isEqualTo(read("select 1 from [t] left outer join [u] on [t].[a] = [u].[a] where [b] = {d '2026-01-02'}"));
    assertThat(read("select 1 from [s], {oj [t] left join ([u] left join [v] on [u].[a] = [v].[a]) on [t].[a] = [u].[a]}"))
        .isEqualTo(read("select 1 from [s], [t] left join ([u] left join [v] on [u].[a] = [v].[a]) on [t].[a] = [u].[a]"));
    assertThatThrownBy(() -> parse("select 1 from {oj [t] left join [u] on [t].[a] = [u].[a]"))
        .hasStackTraceContaining("{oj has no } after it");
    assertThatThrownBy(() -> parse("select 1 from [t] left join [u] on [t].[a] = [u].[a]}")).isInstanceOf(SqlParseException.class);
  }

  @Test
  void both_ways_to_write_not_equal_are_one() throws Exception {
    assertThat(read("select [a] from [t] where [a] != 1")).isEqualTo(read("select [a] from [t] where [a] <> 1"));
  }
}
