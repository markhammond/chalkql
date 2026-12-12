package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import java.util.List;
import java.util.regex.Pattern;
import org.junit.jupiter.api.Test;

/**
 * The SQL ChalkQL writes for a database, for statements EF Core's Northwind suites write, over the
 * Northwind tables in one SQLite database: each a shape ChalkQL once wrote as SQL the database
 * refused. The answers are run against SQLite and DuckDB in the integration suite's {@code
 * DatabaseSqlTests}; these name the property of the text that went wrong.
 */
class DatabaseSqlTest {

  private static final Pattern GROUP_BY_LITERAL = Pattern.compile("GROUP BY (\\d|'|.*, \\d)");
  private static final Pattern TWO_ALIASES = Pattern.compile("AS \"[^\"]+\" AS \"");
  private static final Pattern QUALIFIED_ITEM =
      Pattern.compile("\"[^\"]+\"\\.\"[^\"]+\"( AS \"[^\"]+\")?");

  private static final String CONSTANT_KEY =
      "SELECT COALESCE(SUM(\"o0\".\"OrderID\"), 0) AS \"Sum\" FROM (SELECT \"o\".\"OrderID\","
          + " 2 AS \"Key\" FROM \"Orders\" AS \"o\") AS \"o0\" GROUP BY \"o0\".\"Key\"";

  /**
   * A constant grouping key is not written as a literal, which SQLite and DuckDB read as a column
   * position (F316): {@code GROUP BY 2} grouped by the {@code SUM}.
   */
  @Test
  void a_constant_grouping_key_is_not_written_as_a_literal() {
    for (chalk.ir.v1.DialectProfile profile :
        List.of(TestCatalogs.sqliteProfile(), TestCatalogs.duckDbProfile())) {
      assertNoGroupByLiteral(NorthwindDatabase.pushed(profile, CONSTANT_KEY));
    }
  }

  /** Nor one a filter fixes to a single value (F316): {@code GROUP BY 10248}. */
  @Test
  void a_grouping_key_a_filter_fixes_is_not_written_as_a_literal() {
    assertNoGroupByLiteral(
        NorthwindDatabase.pushed(
            "SELECT \"o\".\"OrderID\" FROM \"Orders\" AS \"o\" INNER JOIN \"Order Details\" AS"
                + " \"o0\" ON \"o\".\"OrderID\" = \"o0\".\"OrderID\" WHERE \"o\".\"OrderID\" = 10248"
                + " GROUP BY \"o\".\"OrderID\""));
  }

  /**
   * A semi-join over a sub-query that already has an alias keeps that one alias (F317): a second
   * was put on it, {@code AS "t" AS "t1"}, as an {@code EXISTS} and as a {@code NOT EXISTS}.
   */
  @Test
  void a_semi_join_over_an_aliased_sub_query_keeps_one_alias() {
    for (String sql :
        List.of(
            "SELECT \"c\".\"CustomerID\" AS \"Id1\", \"c0\".\"CustomerID\" AS \"Id2\" FROM"
                + " \"Customers\" AS \"c\" CROSS JOIN \"Customers\" AS \"c0\" WHERE \"c\".\"CustomerID\""
                + " = 'ALFKI' AND \"c0\".\"CustomerID\" = 'ALFKI' AND \"c\".\"CustomerID\" ="
                + " \"c0\".\"CustomerID\"",
            "SELECT \"c\".\"CustomerID\" FROM \"Customers\" AS \"c\" WHERE \"c\".\"ContactTitle\" ="
                + " 'Owner' EXCEPT SELECT \"c0\".\"CustomerID\" FROM \"Customers\" AS \"c0\" WHERE"
                + " \"c0\".\"City\" = 'Mexico'",
            "SELECT \"o\".\"OrderID\", \"o\".\"CustomerID\", \"o\".\"EmployeeID\","
                + " \"o\".\"OrderDate\" FROM \"Orders\" AS \"o\" LEFT JOIN \"Customers\" AS \"c\" ON"
                + " \"o\".\"CustomerID\" = \"c\".\"CustomerID\" WHERE \"c\".\"CustomerID\" = 'ALFKI'",
            "SELECT \"o\".\"OrderID\", \"o\".\"CustomerID\" FROM \"Orders\" AS \"o\" WHERE"
                + " \"o\".\"OrderID\" > 11000 AND \"o\".\"OrderID\" IN (SELECT \"o0\".\"OrderID\" FROM"
                + " \"Order Details\" AS \"o0\" INNER JOIN \"Products\" AS \"p\" ON \"o0\".\"ProductID\""
                + " = \"p\".\"ProductID\" WHERE \"p\".\"ProductName\" = 'Chai')")) {
      NorthwindDatabase.Pushed pushed = NorthwindDatabase.pushed(sql);
      assertThat(pushed.queries()).as(pushed.planText()).hasSize(1);
      String written = pushed.queries().get(0);
      assertThat(written).containsPattern("EXISTS").doesNotContainPattern(TWO_ALIASES);
      assertThat(unbound(written)).as(written).isEmpty();
    }
  }

  /**
   * The qualifiers a statement uses that nothing in it binds: every {@code "x"."y"} whose {@code
   * "x"} is neither an alias ({@code AS "x"}) nor a table it reads without one ({@code FROM "x"}).
   */
  private static java.util.Set<String> unbound(String sql) {
    java.util.Set<String> bound = new java.util.HashSet<>();
    // A table read under an alias is bound by the alias alone: `FROM "x" AS "t"` binds "t".
    java.util.regex.Matcher alias =
        Pattern.compile("AS \"([^\"]+)\"|(?:FROM|JOIN) \"([^\"]+)\"(?! AS \")").matcher(sql);
    while (alias.find()) {
      bound.add(alias.group(1) != null ? alias.group(1) : alias.group(2));
    }
    java.util.Set<String> used = new java.util.TreeSet<>();
    java.util.regex.Matcher qualified = Pattern.compile("\"([^\"]+)\"\\.\"").matcher(sql);
    while (qualified.find()) {
      used.add(qualified.group(1));
    }
    used.removeAll(bound);
    return used;
  }

  /**
   * A semi-join over a join selects each column from its own side (F318): they were written bare,
   * under the planner's names, {@code SELECT "CustomerID", "CustomerID0", "OrderID"}.
   */
  @Test
  void a_semi_join_over_a_join_selects_each_column_from_its_side() {
    NorthwindDatabase.Pushed pushed =
        NorthwindDatabase.pushed(
            "SELECT \"c\".\"CustomerID\", \"o0\".\"CustomerID\", \"o0\".\"OrderID\" FROM \"Customers\""
                + " AS \"c\" LEFT JOIN \"Orders\" AS \"o0\" ON \"c\".\"CustomerID\" ="
                + " \"o0\".\"CustomerID\" WHERE 'ALFKI' IN (SELECT \"o\".\"CustomerID\" FROM"
                + " \"Orders\" AS \"o\" WHERE \"o\".\"CustomerID\" = \"c\".\"CustomerID\") ORDER BY"
                + " \"c\".\"CustomerID\"");
    assertThat(pushed.queries()).as(pushed.planText()).hasSize(1);
    assertThat(pushed.queries().get(0)).contains(" LEFT JOIN ").contains("EXISTS");
    assertThat(outerItems(pushed.queries().get(0)))
        .allSatisfy(item -> assertThat(item).matches(QUALIFIED_ITEM));
  }

  /**
   * Over a join nested inside another, every column the statement returns is named (F319): SQLite
   * reads the parenthesised join as a sub-query and named the second {@code ProductID} in it
   * {@code ProductID:1}, which an unnamed column read back took.
   */
  @Test
  void every_column_over_a_nested_join_is_named() {
    NorthwindDatabase.Pushed pushed =
        NorthwindDatabase.pushed(
            "SELECT \"o\".\"OrderID\", \"o\".\"ProductID\", \"o0\".\"OrderID\", \"p\".\"ProductID\","
                + " \"p\".\"UnitPrice\", \"o\".\"UnitPrice\" FROM \"Order Details\" AS \"o\" INNER JOIN"
                + " \"Orders\" AS \"o0\" ON \"o\".\"OrderID\" = \"o0\".\"OrderID\" INNER JOIN"
                + " \"Products\" AS \"p\" ON \"o\".\"ProductID\" = \"p\".\"ProductID\"");
    assertThat(pushed.queries()).as(pushed.planText()).hasSize(1);
    String sql = pushed.queries().get(0);
    assertThat(sql).as("a nested join").containsPattern("JOIN \\(\\(");
    assertThat(outerItems(sql)).allSatisfy(item -> assertThat(item).contains(" AS \""));
  }

  /**
   * A semi-join over a sub-query with a limit filters after the limit, not before it (F321): its
   * {@code WHERE EXISTS} went into the select that carried the {@code LIMIT}/{@code OFFSET}, so the
   * filter ran first, over DuckDB with an order and over SQLite without one.
   */
  @Test
  void a_semi_join_over_a_limited_sub_query_filters_after_the_limit() {
    String ordered =
        "SELECT \"o1\".\"OrderID\" FROM (SELECT \"o\".\"OrderID\", \"o\".\"CustomerID\" FROM"
            + " \"Orders\" AS \"o\" ORDER BY \"o\".\"OrderID\" OFFSET 4 ROWS FETCH NEXT 3 ROWS ONLY)"
            + " AS \"o1\" WHERE EXISTS (SELECT 1 FROM \"Customers\" AS \"c\" WHERE"
            + " \"c\".\"CustomerID\" = \"o1\".\"CustomerID\")";
    assertFiltersAfter(NorthwindDatabase.pushed(TestCatalogs.duckDbProfile(), ordered), "OFFSET 4");

    String unordered =
        "SELECT \"o1\".\"OrderID\" FROM (SELECT \"o\".\"OrderID\", \"o\".\"CustomerID\" FROM"
            + " \"Orders\" AS \"o\" FETCH FIRST 3 ROWS ONLY) AS \"o1\" WHERE EXISTS (SELECT 1 FROM"
            + " \"Customers\" AS \"c\" WHERE \"c\".\"CustomerID\" = \"o1\".\"CustomerID\")";
    assertFiltersAfter(NorthwindDatabase.pushed(unordered), "LIMIT 3");
  }

  /**
   * Two semi-joins stacked over a bare table, every column of it read, name every column by
   * something the statement binds (F322): the inner one qualified by the table's own name, and the
   * outer one then aliased it.
   */
  @Test
  void stacked_semi_joins_over_a_table_read_every_column_under_a_bound_name() {
    // SQLite with the NULLS clause, so both sorts are sent and both semi-joins with them.
    NorthwindDatabase.Pushed pushed =
        NorthwindDatabase.pushed(
            TestCatalogs.sqliteProfile().toBuilder().setSupportsNullOrderingClause(true).build(),
            "SELECT \"o\".\"OrderID\", \"o\".\"ProductID\", \"o\".\"UnitPrice\", \"o\".\"Quantity\","
                + " \"o\".\"Discount\" FROM \"Order Details\" AS \"o\" WHERE \"o\".\"ProductID\" IN"
                + " (SELECT \"p\".\"ProductID\" FROM \"Products\" AS \"p\" ORDER BY"
                + " \"p\".\"ProductID\" FETCH FIRST 20 ROWS ONLY) AND \"o\".\"OrderID\" IN (SELECT"
                + " \"o0\".\"OrderID\" FROM \"Orders\" AS \"o0\" ORDER BY \"o0\".\"OrderID\" FETCH"
                + " FIRST 10 ROWS ONLY)");
    assertThat(pushed.queries()).as(pushed.planText()).hasSize(1);
    String written = pushed.queries().get(0);
    assertThat(written).doesNotContainPattern(TWO_ALIASES);
    assertThat(unbound(written)).as(written).isEmpty();
  }

  /** The semi-join's {@code EXISTS} comes after the clause that limits its outer rows. */
  private static void assertFiltersAfter(NorthwindDatabase.Pushed pushed, String limit) {
    assertThat(pushed.queries()).as(pushed.planText()).hasSize(1);
    String written = pushed.queries().get(0);
    assertThat(written).contains(limit).contains("EXISTS");
    assertThat(written.indexOf("EXISTS")).as(written).isGreaterThan(written.indexOf(limit));
  }

  private static void assertNoGroupByLiteral(NorthwindDatabase.Pushed pushed) {
    assertThat(pushed.queries()).as(pushed.planText()).hasSize(1);
    assertThat(pushed.queries().get(0))
        .contains("GROUP BY")
        .doesNotContainPattern(GROUP_BY_LITERAL);
  }

  /** The outermost select list's items, split on the commas between them. */
  private static List<String> outerItems(String sql) {
    String list = sql.substring("SELECT ".length(), sql.indexOf(" FROM "));
    return List.of(list.split(", "));
  }
}
