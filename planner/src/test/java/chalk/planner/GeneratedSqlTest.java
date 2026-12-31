package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.DecimalPushdown;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.ir.v1.SourceCapabilities;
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
 * The SQL a pushed subtree becomes, per dialect (§2). The corpus records the same text as golden
 * files; this checks the properties that must hold whatever the query is, where a failure names the
 * reason rather than a diff.
 */
class GeneratedSqlTest {

  private static RemoteQuery remoteQuery(DialectProfile profile, String sql) {
    return remoteQuery(TestCatalogs.fullSqlCapabilities().build(), profile, sql);
  }

  private static RemoteQuery remoteQuery(
      SourceCapabilities capabilities, DialectProfile profile, String sql) {
    RegisteredCatalog catalog =
        new CatalogRegistry().register(TestCatalogs.withRemote("db", capabilities, profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<RemoteQuery> found = new ArrayList<>();
      collect(plan.getRoot(), found);
      assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
      return found.get(0);
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  /**
   * Every {@code RemoteQuery} a plan holds, with the physical plan text beside them. A query whose
   * branches are pushed separately — a {@code UNION ALL}, a partitioned scan — has more than one,
   * and what stayed local is exactly what the plan text says.
   */
  private record Pushed(List<RemoteQuery> queries, String planText) {}

  private static Pushed pushed(DialectProfile profile, String sql) {
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, true);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<RemoteQuery> found = new ArrayList<>();
      collect(plan.getRoot(), found);
      return new Pushed(found, result.physicalPlanText());
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static void collect(Rel rel, List<RemoteQuery> into) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      into.add(rel.getRemoteQuery());
      return;
    }
    for (Rel input : chalk.planner.IrNodes.inputs(rel)) {
      collect(input, into);
    }
  }

  /** D84: both flavours travel for a SQL source, so step 24 can reverse the query text. */
  @Test
  void a_sql_source_carries_both_the_query_text_and_the_pushed_plan() {
    RemoteQuery query =
        remoteQuery(
            TestCatalogs.duckDbProfile(),
            "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10");

    assertThat(query.getSourceId()).isEqualTo("db");
    assertThat(query.getDialect()).isEqualTo("duckdb");
    assertThat(query.getQueryText()).isNotBlank();
    assertThat(query.hasPushedPlan()).isTrue();
  }

  /** An IR source never generates SQL: the subtree itself is what it is handed. */
  @Test
  void an_ir_source_carries_only_the_pushed_plan() {
    SourceCapabilities ir =
        TestCatalogs.fullSqlCapabilities()
            .setQueryLanguage(chalk.ir.v1.QueryLanguage.QUERY_LANGUAGE_IR)
            .build();
    RemoteQuery query =
        remoteQuery(
            ir,
            TestCatalogs.duckDbProfile(),
            "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10");

    assertThat(query.getQueryText()).isEmpty();
    assertThat(query.hasPushedPlan()).isTrue();
  }

  /** Identifiers are quoted the way the profile says, and the table is named as the source knows it. */
  @Test
  void identifiers_are_quoted_and_the_table_is_not_schema_qualified() {
    String sql =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10")
            .getQueryText();

    assertThat(sql).contains("\"lineitem\"");
    assertThat(sql).doesNotContain("\"db\".");
    assertThat(sql).contains("\"l_orderkey\"");
  }

  /**
   * A native query is sent as written, in one pair of brackets, its lines kept: joined into one, its
   * comment would swallow the rest. The SQL around it is what a table's would be.
   */
  @Test
  void a_native_query_is_sent_as_written() {
    String text = "SELECT * -- isn't it?\nFROM trades WHERE note = 'a  ?\n b' -- all of it";
    for (String sql :
        List.of(
            "SELECT ts FROM db.bars WHERE symbol = 'A'",
            "SELECT * FROM db.bars",
            "SELECT * FROM db.bars WHERE volume > 1 AND symbol LIKE 'a%' LIMIT 3",
            "SELECT symbol, COUNT(*) AS n FROM db.bars GROUP BY symbol")) {
      String table = remoteQuery(TestCatalogs.duckDbProfile(), sql).getQueryText();
      assertThat(nativeQuery(text, sql))
          .contains(text)
          .isEqualTo(
              table
                  .replace("\"bars\" AS ", "(" + text + "\n) AS ")
                  .replaceAll("(FROM|JOIN) \"bars\"(?! AS)", "$1 " + java.util.regex.Matcher.quoteReplacement("(" + text + "\n) AS \"bars\"")));
    }
  }

  private static String nativeQuery(String text, String sql) {
    chalk.ir.v1.CatalogContext.Builder context =
        TestCatalogs.withRemote(
                "db", TestCatalogs.fullSqlCapabilities().build(), TestCatalogs.duckDbProfile())
            .toBuilder();
    chalk.ir.v1.Schema.Builder db =
        context.getSchemasBuilderList().stream()
            .filter(schema -> schema.getName().equals("db"))
            .findFirst()
            .orElseThrow();
    db.getTablesBuilderList().stream()
        .filter(table -> table.getName().equals("bars"))
        .forEach(table -> table.setNativeQuery(chalk.ir.v1.NativeQuery.newBuilder().addText(text)));
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(new CatalogRegistry().register(context.build()), PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<RemoteQuery> found = new ArrayList<>();
      collect(plan.getRoot(), found);
      assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
      return found.get(0).getQueryText();
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  /** The two dialects spell a fetch differently, which is the whole point of a per-source dialect. */
  @Test
  void sqlite_and_duckdb_spell_limit_the_same_way_and_neither_uses_fetch() {
    String sqlite =
        remoteQuery(
                TestCatalogs.sqliteProfile(),
                "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 LIMIT 5")
            .getQueryText();
    String duck =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 LIMIT 5")
            .getQueryText();

    assertThat(sqlite).containsIgnoringCase("LIMIT 5").doesNotContainIgnoringCase("FETCH");
    assertThat(duck).containsIgnoringCase("LIMIT 5").doesNotContainIgnoringCase("FETCH");
  }

  // ------------------------------------------------------------ a copied limit, per branch (D276)

  /**
   * D276 §3 and §4: a bound above a {@code UNION ALL} is copied into every branch, and a branch that
   * is one source's subtree carries it away as that source's own {@code ORDER BY … LIMIT}. The copy
   * carries {@code offset + fetch} and <b>no</b> {@code OFFSET}: each branch must offer its first
   * {@code o + n} candidates and the global sort applies the offset once, so a source never needs
   * {@code supports_offset} for a copy.
   */
  @Test
  void a_copied_bound_becomes_each_remote_branchs_own_order_by_and_limit() {
    Pushed pushed =
        pushed(
            TestCatalogs.duckDbProfile(),
            "SELECT symbol, volume FROM db.bars WHERE volume > 1"
                + " UNION ALL SELECT symbol, volume FROM db.bars WHERE volume > 2"
                + " ORDER BY symbol OFFSET 2 ROWS FETCH NEXT 3 ROWS ONLY");

    assertThat(pushed.queries()).hasSize(2);
    for (RemoteQuery branch : pushed.queries()) {
      assertThat(branch.getQueryText())
          .containsIgnoringCase("ORDER BY")
          .containsIgnoringCase("LIMIT 5")
          .doesNotContainIgnoringCase("OFFSET");
    }
  }

  /**
   * And where the gate refuses the collation the copy still pays: it stays a local top-N over the
   * branch rather than being pushed or abandoned, so the global node still picks from at most
   * {@code branches × (o + n)} rows. SQLite's profile caps a timestamp at millisecond precision, and
   * {@code bars.ts} is a nanosecond one, so sorting there would not be sorting by the same key.
   */
  @Test
  void a_branch_whose_collation_the_gate_refuses_keeps_its_bound_locally() {
    Pushed pushed =
        pushed(
            TestCatalogs.sqliteProfile(),
            "SELECT symbol, ts FROM db.bars WHERE volume > 1"
                + " UNION ALL SELECT symbol, ts FROM db.bars WHERE volume > 2"
                + " ORDER BY ts LIMIT 5");

    assertThat(pushed.queries()).hasSize(2);
    for (RemoteQuery branch : pushed.queries()) {
      assertThat(branch.getQueryText())
          .doesNotContainIgnoringCase("ORDER BY")
          .doesNotContainIgnoringCase("LIMIT");
    }

    // The global bound and one per branch.
    assertThat(pushed.planText().lines().filter(line -> line.contains("ChalkTopN(")).count())
        .isEqualTo(3);
  }

  // -------------------------------------------------------- any Calcite product is a preset (D249)

  /**
   * D249: a source whose profile names a plain Calcite {@code DatabaseProduct} — not one of the
   * tuned presets — renders in that product's own spelling, over the same per-profile quoting the
   * tuned ones get. Db2 spells a fetch {@code FETCH … ROWS ONLY} rather than SQLite's and DuckDB's
   * {@code LIMIT n}, which is enough to show the dialect took.
   */
  @Test
  void an_untuned_product_dialect_renders_in_its_own_spelling() {
    DialectProfile db2 =
        DialectProfile.newBuilder()
            .setDialect("db2")
            .setQuoting(chalk.ir.v1.IdentifierQuoting.IDENTIFIER_QUOTING_DOUBLE_QUOTE)
            .setQuotedCasing(chalk.ir.v1.IdentifierCasing.IDENTIFIER_CASING_UNCHANGED)
            .setCaseSensitiveIdentifiers(true)
            .build();

    String sql =
        remoteQuery(db2, "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 LIMIT 5")
            .getQueryText();

    assertThat(sql).containsIgnoringCase("5 ROWS ONLY").doesNotContainIgnoringCase("LIMIT");
    assertThat(sql).contains("\"l_orderkey\"").contains("\"lineitem\"");
  }

  // -------------------------------------------------------- Oracle (design 93, D402)

  /**
   * Oracle is sent {@code LENGTH} for {@code CHAR_LENGTH}, which it doesn't have (ORA-00904), and
   * casts in its own types (F393): a string as {@code VARCHAR2(4000)}, past which Calcite's
   * {@code VARCHAR(65536)} failed (ORA-00910), and a double as {@code BINARY_DOUBLE}, Oracle's IEEE
   * type, where the stock dialect's {@code DOUBLE PRECISION} is a decimal {@code FLOAT(126)}.
   */
  @Test
  void oracle_is_sent_length_and_its_own_cast_types() {
    SourceCapabilities lengths =
        TestCatalogs.fullSqlCapabilities().addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_CHAR_LENGTH).build();
    String length =
        remoteQuery(lengths, TestCatalogs.oracleProfile(23), "SELECT symbol FROM db.bars WHERE CHAR_LENGTH(symbol) = 7")
            .getQueryText();
    String casts =
        remoteQuery(
                TestCatalogs.oracleProfile(23),
                "SELECT symbol, CAST(volume AS DOUBLE) AS d, CAST(volume AS VARCHAR) AS v FROM db.bars")
            .getQueryText();

    assertThat(length).contains("LENGTH(\"symbol\") = 7").doesNotContain("CHAR_LENGTH");
    assertThat(casts)
        .contains("AS BINARY_DOUBLE")
        .contains("AS VARCHAR2(4000)")
        .doesNotContain("DOUBLE PRECISION")
        .doesNotContain("VARCHAR(65536)");
  }

  /**
   * The profile's server version reaches Calcite's Oracle dialect, which writes by it: a row limit
   * as {@code FETCH NEXT} on 18c as on 23, and a table alias without {@code AS} on both.
   */
  @Test
  void oracle_writes_a_fetch_and_bare_aliases_from_18c() {
    for (int version : new int[] {18, 23}) {
      String sql =
          remoteQuery(
                  TestCatalogs.oracleProfile(version),
                  "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 ORDER BY l_orderkey LIMIT 5")
              .getQueryText();

      assertThat(sql).as("Oracle %d", version).contains("FETCH NEXT 5 ROWS ONLY").doesNotContain(" AS \"t\"");
    }
  }

  /**
   * F391: Oracle divides two integers exactly, so it is sent {@code TRUNC(a / b)}, which cuts towards
   * zero as Chalk does, in a select list and in a predicate; a decimal quotient is not cut.
   */
  @Test
  void oracle_is_sent_an_integer_division_as_trunc_of_the_quotient() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    assertThat(inDialect(oracle, "SELECT volume / 3 AS v, (volume + 1) / 2 * 2 AS w FROM db.bars WHERE volume / 3 = 2"))
        .contains("TRUNC(\"volume\" / 3)")
        .contains("TRUNC((\"volume\" + 1) / 2) * 2")
        .contains("WHERE TRUNC(\"volume\" / 3) = 2");
    assertThat(inDialect(oracle, "SELECT vwap / 3 AS q FROM db.bars")).doesNotContain("TRUNC");
  }

  /**
   * F392: a DECIMAL quotient is sent cast into its scale, which Oracle rounds half away from zero as
   * Chalk does; Oracle divides to 38 digits, so the quotient it rounds is exact, and no DIV is needed.
   * An average is the same form over its sum and count.
   */
  @Test
  void oracle_is_sent_a_decimal_quotient_cast_into_its_scale() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    String byThree = "CAST(\"vwap\" / 3 AS DECIMAL(38, 20))";
    assertThat(inDialect(oracle, "SELECT vwap / 3 AS q FROM db.bars WHERE vwap / 3 > 2"))
        .contains(byThree)
        .contains("WHERE " + byThree + " > 2")
        .doesNotContain("DIV(");
    assertThat(inDialect(oracle, "SELECT symbol, AVG(vwap) AS a FROM db.bars GROUP BY symbol"))
        .contains("CAST(SUM(\"vwap\") / COUNT(\"vwap\") AS DECIMAL(38, 10))")
        .doesNotContain("CAST(CAST(");
  }

  /**
   * Design 93, decision e: a double cast to an integer is sent over {@code ROUND(TO_BINARY_DOUBLE(x))},
   * Oracle's half-to-even rounding of a binary double, which matched Chalk on every one of 25,054
   * doubles; a decimal's cast is sent as written, since Oracle rounds a NUMBER half away from zero as
   * Chalk does.
   */
  @Test
  void oracle_casts_a_double_to_an_integer_over_round_of_a_binary_double() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    String sql = inDialect(oracle, "SELECT CAST(high AS BIGINT) AS h, CAST(vwap AS INTEGER) AS v FROM db.bars WHERE CAST(high AS INTEGER) = 3");
    assertThat(sql)
        .contains("CAST(ROUND(TO_BINARY_DOUBLE(\"high\")) AS NUMBER(19))")
        .contains("WHERE CAST(ROUND(TO_BINARY_DOUBLE(\"high\")) AS NUMBER(10)) = 3")
        .contains("CAST(\"vwap\" AS NUMBER(10))")
        .doesNotContain("ROUND(TO_BINARY_DOUBLE(\"vwap\"))");
  }

  /** Oracle is sent TRUNCATE as TRUNC over a decimal; a double's stays with Chalk, unmeasured. */
  @Test
  void oracle_is_sent_trunc_of_a_decimal_and_keeps_a_doubles() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    assertThat(remoteQuery(truncating(), oracle, "SELECT TRUNCATE(vwap, 2) AS a, TRUNCATE(vwap) AS b FROM db.bars").getQueryText())
        .contains("TRUNC(\"vwap\", 2)")
        .contains("TRUNC(\"vwap\")")
        .doesNotContain("TRUNCATE");
    assertThat(remoteQuery(truncating(), oracle, "SELECT TRUNCATE(high) AS h FROM db.bars").getQueryText())
        .doesNotContainPattern("(?i)TRUNC");
  }

  /**
   * F348 for Oracle: a NUMBER divided by zero raises ORA-01476, as Chalk raises, so a division by a
   * column is sent; Oracle's {@code MOD(x, 0)} is x where Chalk raises, so a MOD by one stays.
   */
  @Test
  void oracle_is_sent_a_division_by_a_column_but_not_a_mod_by_one() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    SourceCapabilities modulus =
        TestCatalogs.fullSqlCapabilities().addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_MODULUS).build();
    assertThat(remoteQuery(modulus, oracle, "SELECT volume / trade_count AS q FROM db.bars").getQueryText())
        .contains("TRUNC(\"volume\" / \"trade_count\")");
    assertThat(remoteQuery(modulus, oracle, "SELECT MOD(volume, trade_count) AS m FROM db.bars").getQueryText())
        .doesNotContain("MOD(");
    assertThat(remoteQuery(modulus, oracle, "SELECT MOD(volume, 3) AS m FROM db.bars").getQueryText())
        .contains("MOD(\"volume\", 3)");
  }

  /**
   * SQLite's {@code %} cuts both of its operands to integers, so {@code 7 % 2.5} is 1 there and
   * {@code 7 % 0.75} is NULL. It is sent a remainder of integers and the column for any other, inside
   * an aggregate too, whatever DECIMAL arithmetic its host accepts.
   */
  @Test
  void sqlite_is_not_sent_a_remainder_of_decimals() {
    SourceCapabilities modulus =
        TestCatalogs.fullSqlCapabilities().addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_MODULUS).build();
    for (chalk.ir.v1.DecimalPushdown accepted :
        List.of(
            chalk.ir.v1.DecimalPushdown.DECIMAL_PUSHDOWN_STRICT,
            chalk.ir.v1.DecimalPushdown.DECIMAL_PUSHDOWN_AGGREGATES,
            chalk.ir.v1.DecimalPushdown.DECIMAL_PUSHDOWN_ALL)) {
      DialectProfile sqlite =
          TestCatalogs.sqliteProfile().toBuilder().setDecimalPushdown(accepted).build();
      for (String remainder : List.of("MOD(volume, 2.5)", "volume % 0.75", "MOD(2.5, trade_count)")) {
        assertThat(remoteQuery(modulus, sqlite, "SELECT " + remainder + " AS m FROM db.bars").getQueryText())
            .as(remainder)
            .doesNotContain("%");
        assertThat(remoteQuery(modulus, sqlite, "SELECT SUM(" + remainder + ") AS m FROM db.bars").getQueryText())
            .as(remainder)
            .doesNotContain("%");
      }
      assertThat(remoteQuery(modulus, sqlite, "SELECT MOD(volume, 3) AS m FROM db.bars").getQueryText())
          .contains("(\"volume\" % 3)");
    }
    assertThat(
            remoteQuery(modulus, TestCatalogs.postgresProfile(), "SELECT MOD(volume, 2.5) AS m FROM db.bars")
                .getQueryText())
        .contains("2.5");
  }

  /**
   * DuckDB gives a choice of two sums the type with their whole digits, and rounds the places. The type
   * it has here is written out, so that each database gives the digits the executors do.
   */
  @Test
  void a_database_is_told_the_places_a_choice_keeps() {
    for (chalk.ir.v1.DialectProfile profile :
        List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(
              remoteQuery(
                      TestCatalogs.fullSqlCapabilities().build(),
                      profile,
                      "SELECT CASE WHEN o_custkey = 1 THEN SUM(o_totalprice) ELSE SUM(CAST(o_totalprice AS DECIMAL(15, 4))) END AS v FROM db.orders GROUP BY o_custkey")
                  .getQueryText())
          .contains("THEN CAST(SUM(\"o_totalprice\") AS DECIMAL(38, 4)) ELSE SUM(");
    }
  }

  /**
   * SQLite's driver sends a DECIMAL parameter as text, which SQLite reads as a number beside a column and
   * nowhere else, so each is written in the type it stands for. PostgreSQL's driver sends a number.
   */
  @Test
  void sqlite_is_told_that_a_decimal_parameter_is_a_number() {
    SourceCapabilities capabilities =
        TestCatalogs.fullSqlCapabilities()
            .addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_MULTIPLY)
            .addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_ABS)
            .build();
    for (List<String> each :
        List.of(
            List.of("o_totalprice > ?", "\"o_totalprice\" > CAST(? AS DECIMAL(15, 2))"),
            List.of("ABS(o_totalprice) > ?", "ABS(\"o_totalprice\") > CAST(? AS DECIMAL(15, 2))"),
            List.of("o_totalprice IN (?, ?)", "\"o_totalprice\" IN (CAST(? AS DECIMAL(15, 2)), CAST(? AS DECIMAL(15, 2)))"),
            List.of("ABS(o_totalprice) > CAST(? AS DECIMAL(9, 1))", "ABS(\"o_totalprice\") > CAST(? AS DECIMAL(15, 2))"),
            List.of("o_orderkey > ?", "\"o_orderkey\" > ?"))) {
      String sql = "SELECT o_custkey FROM db.orders WHERE " + each.get(0);
      assertThat(remoteQuery(capabilities, TestCatalogs.sqliteProfile(), sql).getQueryText())
          .as(each.get(0))
          .contains(each.get(1));
      if (!each.get(0).contains("CAST")) {
        assertThat(remoteQuery(capabilities, TestCatalogs.postgresProfile(), sql).getQueryText())
            .as(each.get(0))
            .doesNotContain("CAST");
      }
    }
  }

  /**
   * Design 93: Oracle stores {@code ''} as NULL, so a comparison with an empty literal is written as
   * the comparison of the column with itself that answers as Chalk does — {@code x = x} is unknown
   * where {@code x} is NULL and true elsewhere — and an IN list holding one is written out first.
   */
  @Test
  void oracle_is_sent_a_comparison_with_an_empty_string_as_one_that_answers_as_chalk() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    assertThat(inDialect(oracle, "SELECT symbol FROM db.bars WHERE symbol <> ''"))
        .contains("\"symbol\" = \"symbol\"")
        .doesNotContain("''");
    assertThat(inDialect(oracle, "SELECT symbol FROM db.bars WHERE symbol = '' OR volume > 5"))
        .contains("\"symbol\" <> \"symbol\"")
        .doesNotContain("''");
    assertThat(inDialect(oracle, "SELECT symbol FROM db.bars WHERE symbol IN ('', 'BTCUSDT')"))
        .contains("\"symbol\" <> \"symbol\"")
        .contains("'BTCUSDT'")
        .doesNotContain("''");
  }

  /**
   * Design 93: a string parameter, which may be {@code ''}, is compared beside a flag Chalk binds, 1
   * when it is: {@code x <> ?} becomes {@code x <> ? OR (f = 1 AND x IS NOT NULL)} and {@code NOT (x LIKE
   * ?)} becomes {@code NOT (x LIKE ? AND (f = 0 OR x IS NULL))}. The flag is listed among the
   * parameters as the expression Chalk computes, over the parameter it reads.
   */
  @Test
  void oracle_is_sent_a_string_parameter_beside_its_empty_string_flag() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    RemoteQuery other = remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE symbol <> ?");
    assertThat(other.getQueryText())
        .contains("\"symbol\" <> ? OR ? = 1 AND \"symbol\" IS NOT NULL");
    assertThat(other.getParametersList()).hasSize(2);
    assertThat(other.getParameters(0).getKindCase()).isEqualTo(chalk.ir.v1.Expr.KindCase.PARAM);
    assertThat(other.getParameters(1).getKindCase()).isNotEqualTo(chalk.ir.v1.Expr.KindCase.PARAM);

    RemoteQuery unlike = remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE NOT (symbol LIKE ?)");
    assertThat(unlike.getQueryText()).contains("? = 0 OR \"symbol\" IS NULL");
    assertThat(unlike.getParametersList()).hasSize(2);

    // As a value, false and unknown are two answers.
    RemoteQuery selected = remoteQuery(oracle, "SELECT symbol = ? AS same FROM db.bars");
    assertThat(selected.getQueryText()).contains("? = 0 OR \"symbol\" IS NULL");
  }

  /**
   * F442: in a filter or a join, through {@code AND} and {@code OR}, a comparison that {@code ''} makes
   * unknown in Oracle and false in Chalk drops the row either way, so it is sent with no flag.
   */
  @Test
  void oracle_is_sent_no_flag_where_it_would_change_no_row() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    for (String condition :
        List.of(
            "symbol = ?", "? = symbol", "symbol < ?", "symbol <= ?", "symbol LIKE ?", "symbol = ? AND volume > 5",
            "symbol = ? OR volume > 5", "volume > 5 AND (volume < 9 OR symbol = ?)", "UPPER(symbol) = ?")) {
      RemoteQuery sent = remoteQuery(oracle, "SELECT ts FROM db.bars WHERE " + condition);
      assertThat(sent.getQueryText()).as(condition).contains("?").doesNotContain("? = 0").doesNotContain("IS NULL");
      assertThat(sent.getParametersList()).as(condition).hasSize(1);
    }
  }

  /** F442: a list of strings is one list, as a list of numbers is, unless a literal in it is {@code ''}. */
  @Test
  void oracle_is_sent_a_list_of_strings_as_one() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    assertThat(remoteQuery(oracle, "SELECT ts FROM db.bars WHERE symbol IN (?, ?, ?)").getQueryText())
        .contains("\"symbol\" IN (?, ?, ?)");
    assertThat(remoteQuery(oracle, "SELECT ts FROM db.bars WHERE volume > 5 OR symbol IN (?, ?, ?)").getQueryText())
        .contains("\"symbol\" IN (?, ?, ?)");
    assertThat(inDialect(oracle, "SELECT ts FROM db.bars WHERE symbol IN ('A', 'B', 'C')"))
        .contains("\"symbol\" IN ('A', 'B', 'C')");
    assertThat(inDialect(oracle, "SELECT ts FROM db.bars WHERE symbol NOT IN ('A', 'B', 'C')"))
        .contains("\"symbol\" NOT IN ('A', 'B', 'C')");
    assertThat(inDialect(oracle, "SELECT ts FROM db.bars WHERE symbol NOT IN ('A', '', 'C')")).doesNotContain("''");

    // An empty string is not in the list for any row, and Oracle would answer NOT IN with no row.
    assertThat(remoteQuery(oracle, "SELECT ts FROM db.bars WHERE symbol NOT IN (?, ?)").getParametersList()).hasSize(4);
  }

  /**
   * Design 93, at the owner's direction ("push down key set paging if at all possible"): a keyset page
   * over a string cursor is sent whole, its comparisons beside their flags, its order and its fetch.
   */
  @Test
  void oracle_is_sent_a_keyset_page_over_a_string_cursor_whole() {
    String sql =
        inDialect(
            TestCatalogs.oracleProfile(23),
            "SELECT symbol, ts FROM db.bars WHERE (symbol, ts) > (?, ?) ORDER BY symbol, ts LIMIT 10");
    assertThat(sql)
        .contains("\"symbol\" > ? OR ? = 1 AND \"symbol\" IS NOT NULL")
        .contains("ORDER BY")
        .contains("FETCH NEXT 10 ROWS ONLY");
    // Design 95 (F412): the page's leading bound stands alone, so it is written to drive the index.
    assertThat(sql)
        .contains("\"symbol\" >= NVL(?, CASE WHEN ? = 1 THEN CHR(0) ELSE NULL END)")
        .doesNotContain("\"symbol\" >= ? OR");
  }

  /**
   * Design 95 (F412): a top-level {@code x >= ?} over a string parameter is written {@code x >= NVL(?,
   * CASE WHEN f = 1 THEN CHR(0) END)}, which Oracle seeks with and which answers as Chalk does for a
   * value, for {@code ''} and for NULL. {@code x > ?} is that bound and {@code (x <> ? OR f = 1)}
   * (F445). Anywhere else the comparison keeps its flag.
   */
  @Test
  void oracle_is_sent_a_top_level_string_bound_it_can_seek_with() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    RemoteQuery alone = remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE symbol >= ?");
    assertThat(alone.getQueryText())
        .contains("\"symbol\" >= NVL(?, CASE WHEN ? = 1 THEN CHR(0) ELSE NULL END)");
    assertThat(alone.getParametersList()).hasSize(2);
    assertThat(alone.getParameters(0).getKindCase()).isEqualTo(chalk.ir.v1.Expr.KindCase.PARAM);
    assertThat(alone.getParameters(1).getKindCase()).isNotEqualTo(chalk.ir.v1.Expr.KindCase.PARAM);

    // Mirrored: the parameter on the left is put on the right first.
    assertThat(remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE ? <= symbol").getQueryText())
        .contains("\"symbol\" >= NVL(?, CASE WHEN ? = 1 THEN CHR(0) ELSE NULL END)");

    assertThat(remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE symbol >= ? OR symbol = 'X'").getQueryText())
        .contains("\"symbol\" >= ? OR ? = 1 AND \"symbol\" IS NOT NULL")
        .doesNotContain("NVL");
    assertThat(remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE symbol > ?").getQueryText())
        .contains(
            "\"symbol\" >= NVL(?, CASE WHEN ? = 1 THEN CHR(0) ELSE NULL END) AND (\"symbol\" <> ? OR ? = 1)");
    assertThat(remoteQuery(oracle, "SELECT symbol FROM db.bars WHERE symbol > ? OR symbol = 'X'").getQueryText())
        .contains("\"symbol\" > ? OR ? = 1 AND \"symbol\" IS NOT NULL")
        .doesNotContain("NVL");
  }

  /**
   * F443: a condition over the parameters alone is computed as they are bound and sent as its answer, so
   * an optional filter over a string is Oracle's to answer. Any other database is sent it as written.
   */
  @Test
  void oracle_is_sent_an_optional_filter_with_its_switch_computed() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    for (String off :
        List.of(
            "? IS NULL", "? = ''", "COALESCE(CAST(? AS VARCHAR), '') = ''", "CHAR_LENGTH(CAST(? AS VARCHAR)) = 0", "TRIM(CAST(? AS VARCHAR)) = ''", "? = 'any'",
            "CAST(? AS VARCHAR) IN ('', 'any')")) {
      RemoteQuery sent = remoteQuery(oracle, "SELECT ts FROM db.bars WHERE " + off + " OR symbol = ?");
      assertThat(sent.getQueryText()).as(off).contains("? = 1 OR \"symbol\" = ?");
      assertThat(sent.getParametersList()).as(off).hasSize(2);
      assertThat(sent.getParameters(0).getKindCase()).as(off).isNotEqualTo(chalk.ir.v1.Expr.KindCase.PARAM);
      assertThat(sent.getParameters(1).getKindCase()).as(off).isEqualTo(chalk.ir.v1.Expr.KindCase.PARAM);
    }

    RemoteQuery two =
        remoteQuery(oracle, "SELECT ts FROM db.bars WHERE (? IS NULL OR symbol = ?) AND (? = '' OR symbol < ?)");
    assertThat(two.getQueryText()).contains("(? = 1 OR \"symbol\" = ?) AND (? = 1 OR \"symbol\" < ?)");
    assertThat(two.getParametersList()).hasSize(4);

    // A cast that can fail is not computed ahead: beside the OR it might never have been evaluated.
    assertThat(inDialect(oracle, "SELECT ts FROM db.bars WHERE CAST(CAST(? AS VARCHAR) AS INTEGER) = 1 OR symbol = 'X'"))
        .doesNotContain("?");
    assertThat(inDialect(TestCatalogs.postgresProfile(), "SELECT ts FROM db.bars WHERE ? IS NULL OR symbol = ?"))
        .contains("IS NULL OR");
  }

  /**
   * Design 93: what would answer NULL in Oracle where Chalk answers {@code ''} stays with Chalk: an
   * empty string or a string parameter as a value, and the functions that can produce one.
   */
  @Test
  void oracle_keeps_what_could_produce_an_empty_string() {
    DialectProfile oracle = TestCatalogs.oracleProfile(23);
    assertThat(inDialect(oracle, "SELECT symbol, COALESCE(symbol, '') AS c FROM db.bars")).doesNotContain("COALESCE");
    assertThat(inDialect(oracle, "SELECT symbol FROM db.bars WHERE UPPER(CAST(? AS VARCHAR)) = symbol")).doesNotContain("?");
    assertThat(inDialect(oracle, "SELECT TRIM(symbol) AS t FROM db.bars")).doesNotContain("TRIM");
  }

  /**
   * Design 93: before 23, Oracle's SQL has no boolean value, so a condition in a select list — a
   * comparison, or {@code TRUE}, which Calcite writes {@code (1 = 1)} there — stays with Chalk; from
   * 23 it is sent.
   */
  @Test
  void oracle_before_23_keeps_a_condition_out_of_the_select_list() {
    String compared = "SELECT symbol, volume > 5 AS big FROM db.bars";
    String literal = "SELECT symbol, TRUE AS t FROM db.bars";
    assertThat(inDialect(TestCatalogs.oracleProfile(21), compared)).doesNotContain("> 5");
    assertThat(inDialect(TestCatalogs.oracleProfile(21), literal)).doesNotContain("1 = 1");
    assertThat(inDialect(TestCatalogs.oracleProfile(23), compared)).contains("\"volume\" > 5");
    assertThat(inDialect(TestCatalogs.oracleProfile(23), literal)).contains("TRUE");
  }

  // -------------------------------------------------------- integer division (F27, ADR 0027)

  /**
   * F27: {@code /} over two integers is real division in DuckDB and integer division everywhere
   * else Chalk pushes to, so an integer-typed {@code DIVIDE} is spelled {@code //} there and
   * {@code /} in the other two dialects.
   *
   * <p>Measured on 2026-09-11: DuckDB 1.5.1 answers {@code -7 / 3} as {@code -2.3333333333333335}
   * (DOUBLE) and {@code -7 // 3} as {@code -2} (INTEGER); PostgreSQL 16 and SQLite 3.53.3 answer
   * {@code -2} for {@code /}, and PostgreSQL has no {@code //} operator at all. The projection and
   * the predicate are in the same query on purpose: the projection's DOUBLE would have failed the
   * scan contract loudly, and the predicate's would have been a silent wrong answer.
   */
  /**
   * A dialect that sums an integer into a wider type answers with a column the scan contract cannot
   * read as the plan's own (F57): DuckDB's {@code SUM(BIGINT)} is a {@code HUGEINT}. The writer casts
   * the measure back to the type the plan declares; SQLite keeps the argument's type and gets no cast.
   */
  @Test
  void an_integer_sum_is_cast_back_to_its_own_type_where_the_dialect_widens_it() {
    String sql = "SELECT symbol, SUM(volume) AS v FROM db.bars GROUP BY symbol";
    assertThat(remoteQuery(TestCatalogs.duckDbProfile(), sql).getQueryText())
        .contains("CAST(SUM(\"volume\") AS BIGINT) AS \"v\"");
    assertThat(remoteQuery(TestCatalogs.sqliteProfile(), sql).getQueryText())
        .contains("SUM(\"volume\") AS \"v\"")
        .doesNotContain("CAST(SUM");
  }

  /**
   * F338: MySQL sums an exact integer into a {@code DECIMAL}, so its sum is cast back too, and,
   * since its cast clamps a value past {@code BIGINT} where Chalk's sum fails, the cast is guarded:
   * the added term is 0 in range and overflows {@code BIGINT} past it, which MySQL refuses. An
   * {@code AVG} is sent as a {@code SUM} and a {@code COUNT}, so it is the same sum.
   */
  @Test
  void mysql_casts_an_integer_sum_back_and_fails_past_bigint() {
    String sql =
        remoteQuery(mysqlProfile(), "SELECT symbol, SUM(volume) AS v FROM db.bars GROUP BY symbol")
            .getQueryText();
    assertThat(sql)
        .contains("CAST(SUM(\"volume\") AS SIGNED) + CASE WHEN SUM(\"volume\") > 9223372036854775807")
        .contains("WHEN SUM(\"volume\") < -9223372036854775808")
        .contains("ELSE 0 END AS \"v\"");
    assertThat(remoteQuery(mysqlProfile(), "SELECT AVG(volume) AS a FROM db.bars").getQueryText())
        .contains("CAST(SUM(\"volume\") AS SIGNED) + CASE WHEN SUM(\"volume\")")
        .contains("COUNT(");
    assertThat(remoteQuery(TestCatalogs.duckDbProfile(), "SELECT SUM(volume) AS v FROM db.bars").getQueryText())
        .as("a dialect whose cast fails on overflow gets no guard")
        .doesNotContain("CASE WHEN");
  }

  /**
   * F327: a {@code SUM} is sent as it is written. The planner rewrites {@code AVG} as {@code SUM}
   * and {@code COUNT} (A12) and leaves {@code SUM} alone, so a database is sent {@code SUM(x)}, not
   * {@code CASE WHEN COUNT(x) = 0 THEN NULL ELSE COALESCE(SUM(x), 0) END}: a grouped sum, a sum
   * over a whole filtered table and a pivot's sums read as a person would write them.
   */
  @Test
  void a_sum_is_sent_as_written() {
    for (DialectProfile profile :
        List.of(
            TestCatalogs.sqliteProfile(),
            TestCatalogs.duckDbProfile(),
            TestCatalogs.postgresProfile())) {
      String grouped =
          inDialect(profile, "SELECT volume, SUM(trade_count) AS n FROM db.bars GROUP BY volume");
      String whole =
          inDialect(profile, "SELECT SUM(trade_count) AS n FROM db.bars WHERE volume > 10");
      String pivot =
          inDialect(
              profile,
              "SELECT * FROM (SELECT volume, trade_count FROM db.bars)"
                  + " PIVOT (SUM(trade_count) AS n, COUNT(*) AS c FOR volume IN (1 AS lot_a, 2 AS lot_b))");
      String dialect = profile.getDialect();
      for (String sql : List.of(grouped, whole, pivot)) {
        assertThat(sql)
            .as("%s: %s", dialect, sql)
            .contains("SUM(\"trade_count\")")
            .doesNotContain("COALESCE")
            .doesNotContain("CASE WHEN");
      }
      assertThat(whole).as(dialect).doesNotContain("COUNT(");
      assertThat(pivot)
          .as(dialect)
          .contains("SUM(\"trade_count\") FILTER (WHERE \"volume\" = 1)")
          .contains("COUNT(*) FILTER (WHERE \"volume\" = 1)");
    }
  }

  /**
   * A sort pushed to SQLite says where its NULLs go (D384): SQLite holds them low, first ascending
   * and last descending, and ChalkQL high, so the two disagree either way and the clause is written.
   */
  @Test
  void a_sort_sent_to_sqlite_says_where_its_nulls_go() {
    assertThat(
            inDialect(TestCatalogs.sqliteProfile(), "SELECT c_name FROM db.customer ORDER BY c_name"))
        .contains("ORDER BY \"c_name\" NULLS LAST");
    assertThat(
            inDialect(
                TestCatalogs.sqliteProfile(), "SELECT c_name FROM db.customer ORDER BY c_name DESC"))
        .contains("ORDER BY \"c_name\" DESC NULLS FIRST");
  }

  /**
   * MySQL and SQL Server have no {@code NULLS LAST}, and are sent another way to say it. A key that is
   * never NULL needs none, there or in a database with neither, such as SQLite before 3.30.
   */
  @Test
  void a_sort_puts_nulls_in_their_place_without_the_clause() {
    DialectProfile mysql = withoutTheClause(mysqlProfile());
    DialectProfile sqlServer = withoutTheClause(sqlServerProfile());
    String nullable = "SELECT trade_count FROM db.bars ORDER BY trade_count";

    assertThat(inDialect(mysql, nullable + " LIMIT 10"))
        .contains("ORDER BY \"trade_count\" IS NULL, \"trade_count\" LIMIT 10");
    assertThat(inDialect(mysql, nullable + " DESC"))
        .contains("ORDER BY \"trade_count\" IS NULL DESC, \"trade_count\" DESC");
    assertThat(inDialect(sqlServer, nullable + " LIMIT 10"))
        .contains("SELECT TOP (10) \"trade_count\"")
        .contains("ORDER BY CASE WHEN \"trade_count\" IS NULL THEN 1 ELSE 0 END, \"trade_count\"");
    assertThat(inDialect(sqlServer, nullable + " DESC"))
        .contains("ORDER BY CASE WHEN \"trade_count\" IS NULL THEN 0 ELSE 1 END, \"trade_count\" DESC");

    for (DialectProfile profile :
        List.of(mysql, sqlServer, withoutTheClause(TestCatalogs.sqliteProfile()))) {
      assertThat(inDialect(profile, nullable + " NULLS FIRST")).endsWith("ORDER BY \"trade_count\"");
      assertThat(inDialect(profile, nullable + " DESC NULLS LAST"))
          .endsWith("ORDER BY \"trade_count\" DESC");
      assertThat(inDialect(profile, "SELECT c_nationkey FROM db.customer ORDER BY c_nationkey"))
          .endsWith("ORDER BY \"c_nationkey\"");
      assertThat(inDialect(profile, "SELECT c_nationkey FROM db.customer ORDER BY c_nationkey DESC"))
          .endsWith("ORDER BY \"c_nationkey\" DESC");
    }
    // The clause where it is to be had, though the column is never NULL: nothing else is known to read it.
    assertThat(
            inDialect(
                TestCatalogs.sqliteProfile(),
                "SELECT c_nationkey FROM db.customer ORDER BY c_nationkey"))
        .contains("ORDER BY \"c_nationkey\" NULLS LAST");
  }

  /** Nothing is written without knowing where the database's own order puts NULL. */
  @Test
  void a_sort_stays_here_where_the_source_cannot_be_told_of_nulls() {
    String nullable = "SELECT trade_count FROM db.bars ORDER BY trade_count";
    DialectProfile unsaid =
        withoutTheClause(mysqlProfile()).toBuilder().clearDefaultNullCollation().build();

    assertThat(inDialect(unsaid, nullable)).doesNotContain("ORDER BY");
    assertThat(inDialect(withoutTheClause(TestCatalogs.sqliteProfile()), nullable))
        .doesNotContain("ORDER BY");
  }

  /** The profile of a database with no {@code NULLS FIRST}, which holds NULL the lowest value. */
  private static DialectProfile withoutTheClause(DialectProfile profile) {
    return profile.toBuilder()
        .setSupportsNullOrderingClause(false)
        .setDefaultNullCollation(chalk.ir.v1.NullCollation.NULL_COLLATION_LOW)
        .build();
  }

  /**
   * An {@code ORDER BY} finds a new column before the table's own, so a key that a new column has the
   * name of, in any case, is written with its table. One that it does not is written as before.
   * Calcite writes a position instead for a dialect it knows to do so, which MySQL's is.
   */
  @Test
  void a_sort_key_that_a_new_column_hides_is_written_with_its_table() {
    String of = "SELECT c_nationkey AS c_acctbal, c_acctbal AS k FROM db.customer AS c ";
    for (DialectProfile profile :
        List.of(
            TestCatalogs.duckDbProfile(),
            TestCatalogs.sqliteProfile(),
            TestCatalogs.postgresProfile())) {
      assertThat(inDialect(profile, of + "ORDER BY c.c_acctbal"))
          .contains("ORDER BY \"customer\".\"c_acctbal\"");
      assertThat(inDialect(profile, of.replace("AS c_acctbal,", "AS C_ACCTBAL,") + "ORDER BY c.c_acctbal"))
          .contains("ORDER BY \"customer\".\"c_acctbal\"");
      assertThat(inDialect(profile, of.replace("AS c_acctbal,", "AS n,") + "ORDER BY c.c_acctbal"))
          .doesNotContain("\"customer\".\"c_acctbal\"");
      assertThat(inDialect(profile, "SELECT c_acctbal FROM db.customer ORDER BY c_acctbal"))
          .doesNotContain("\"customer\".\"c_acctbal\"");
    }
    assertThat(inDialect(mysqlProfile(), of + "ORDER BY c.c_acctbal")).contains("ORDER BY 2");
  }

  @Test
  void an_integer_divide_is_duckdbs_own_operator_and_every_other_dialect_keeps_the_slash() {
    String integers = "SELECT volume / 3 AS q FROM db.bars WHERE volume / 3 = 2";

    assertThat(inDialect(TestCatalogs.duckDbProfile(), integers))
        .contains("(\"volume\" // 3) AS \"q\"")
        .contains("WHERE (\"volume\" // 3) = 2")
        .doesNotContain("\"volume\" / 3");
    assertThat(inDialect(TestCatalogs.sqliteProfile(), integers))
        .contains("\"volume\" / 3 AS \"q\"")
        .contains("WHERE \"volume\" / 3 = 2")
        .doesNotContain("//");
    assertThat(inDialect(TestCatalogs.postgresProfile(), integers))
        .contains("\"volume\" / 3 AS \"q\"")
        .contains("WHERE \"volume\" / 3 = 2")
        .doesNotContain("//");
  }

  /**
   * The other half of F27: only an <em>integer</em> division is substituted. A division whose
   * result is a real is real division in every one of the three dialects and in Chalk, so it keeps
   * the operator it had — including on DuckDB, where {@code //} would truncate an answer that must
   * not be truncated.
   */
  @Test
  void a_division_that_answers_in_a_real_keeps_the_slash_in_every_dialect() {
    String reals = "SELECT high / 3 AS q FROM db.bars WHERE high / 3 > 2";

    for (DialectProfile profile :
        List.of(
            TestCatalogs.duckDbProfile(),
            TestCatalogs.sqliteProfile(),
            TestCatalogs.postgresProfile())) {
      assertThat(inDialect(profile, reals))
          .as(profile.getDialect())
          .contains("\"high\" / 3 AS \"q\"")
          .contains("WHERE \"high\" / 3 > 2")
          .doesNotContain("//");
    }
  }

  /**
   * F336, D388: a cast to an integer that drops a fraction rounds a decimal half away from zero and a
   * double half to even in Chalk, as PostgreSQL and DuckDB cast them, so both are sent it as written,
   * in a select list and in a predicate. SQLite truncates, and keeps both.
   */
  @Test
  void a_cast_to_an_integer_that_drops_a_fraction_is_sent_where_it_rounds_as_chalk_does() {
    String decimals =
        "SELECT CAST(vwap AS INTEGER) AS v FROM db.bars WHERE CAST(vwap AS INTEGER) = 1";
    String doubles = "SELECT CAST(high AS BIGINT) AS h, volume FROM db.bars";
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(inDialect(profile, decimals))
          .as(profile.getDialect())
          .contains("CAST(\"vwap\" AS INTEGER) AS \"v\"")
          .contains("WHERE CAST(\"vwap\" AS INTEGER) = 1");
      assertThat(inDialect(profile, doubles))
          .as(profile.getDialect())
          .contains("CAST(\"high\" AS BIGINT) AS \"h\"");
    }

    for (RemoteQuery query : pushed(TestCatalogs.sqliteProfile(), doubles).queries()) {
      assertThat(query.getQueryText())
          .contains("\"high\"")
          .doesNotContainPattern("(?i)CAST\\(\"high\"");
    }
  }

  /**
   * D388: PostgreSQL and DuckDB are sent TRUNCATE, written TRUNC, over a decimal to any digit count
   * and over a double to none, as both answer those as Chalk does.
   */
  @Test
  void truncate_is_sent_as_trunc_where_the_dialect_answers_it_as_chalk_does() {
    SourceCapabilities truncates = truncating();
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      String sql =
          remoteQuery(
                  truncates,
                  profile,
                  "SELECT TRUNCATE(vwap, 2) AS a, TRUNCATE(vwap) AS b, TRUNCATE(high) AS c FROM db.bars"
                      + " WHERE TRUNCATE(vwap, -1) = 10")
              .getQueryText();
      assertThat(sql)
          .as(profile.getDialect())
          .contains("TRUNC(\"vwap\", 2) AS \"a\"")
          .contains("TRUNC(\"vwap\") AS \"b\"")
          .contains("TRUNC(\"high\") AS \"c\"")
          .contains("WHERE TRUNC(\"vwap\", -1) = 10")
          .doesNotContain("TRUNCATE");
    }
  }

  /**
   * D388: a double to a digit count, which PostgreSQL has no TRUNC for and DuckDB scales first, and an
   * integer, which PostgreSQL answers as a double, stay with Chalk; so does every TRUNCATE in a dialect
   * with no TRUNC, or one Chalk has not measured. The source is sent the column.
   */
  @Test
  void truncate_stays_with_chalk_where_the_dialect_would_answer_otherwise() {
    SourceCapabilities truncates = truncating();
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      for (String sql :
          List.of(
              "SELECT TRUNCATE(high, 1) AS h FROM db.bars",
              "SELECT TRUNCATE(volume) AS v FROM db.bars")) {
        assertThat(remoteQuery(truncates, profile, sql).getQueryText())
            .as(profile.getDialect() + ": " + sql)
            .doesNotContainPattern("(?i)TRUNC");
      }
    }

    for (DialectProfile profile :
        List.of(TestCatalogs.sqliteProfile(), ansiProfile(), mysqlProfile(), sqlServerProfile())) {
      assertThat(remoteQuery(truncates, profile, "SELECT TRUNCATE(vwap, 2) AS a FROM db.bars").getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("vwap")
          .doesNotContainPattern("(?i)TRUNC");
    }
  }

  /**
   * F354: a double cast to a DECIMAL stays with Chalk in every dialect, since PostgreSQL and DuckDB
   * cast its decimal digits where Chalk casts its exact value; the source is sent the column. A
   * decimal's and an integer's cast to a DECIMAL are sent as before.
   */
  @Test
  void a_cast_of_a_double_to_a_decimal_stays_with_chalk() {
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile(), ansiProfile(), mysqlProfile())) {
      assertThat(
              remoteQuery(profile, "SELECT CAST(high AS DECIMAL(10, 2)) AS h FROM db.bars WHERE CAST(high AS DECIMAL(10, 2)) > 1")
                  .getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("high")
          .doesNotContainPattern("(?i)CAST\\([`\"\\[]?high");
    }

    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(profile, "SELECT CAST(vwap AS DECIMAL(20, 2)) AS v, CAST(volume AS DECIMAL(20, 2)) AS w FROM db.bars")
              .getQueryText())
          .as(profile.getDialect())
          .contains("CAST(\"vwap\" AS DECIMAL(20, 2))")
          .contains("CAST(\"volume\" AS DECIMAL(20, 2))");
    }
  }

  /**
   * F356: Chalk's REAL is a 4-byte float, and SQLite stores every float as a double, so a cast to REAL,
   * and a comparison of it, stay with Chalk there; PostgreSQL and DuckDB, whose REAL is 4 bytes, are
   * sent them.
   */
  @Test
  void a_cast_to_real_stays_with_chalk_where_every_float_is_a_double() {
    String sql = "SELECT CAST(high AS REAL) AS h FROM db.bars WHERE CAST(high AS REAL) > 1";
    assertThat(remoteQuery(TestCatalogs.sqliteProfile(), sql).getQueryText())
        .containsIgnoringCase("high")
        .doesNotContainPattern("(?i)CAST\\(\"high\" AS");
    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(profile, sql).getQueryText())
          .as(profile.getDialect())
          .containsPattern("(?i)CAST\\(\"high\" AS (REAL|FLOAT)");
    }
  }

  /**
   * F355: a cast to a DECIMAL that drops digits is sent only where it is rounded into the scale as
   * Chalk rounds it, half away from zero: PostgreSQL and DuckDB. SQLite does not round at all, and a
   * dialect Chalk has not measured may round otherwise; a cast that drops nothing is sent as before.
   */
  @Test
  void a_cast_that_drops_digits_into_a_decimal_is_sent_where_the_dialect_rounds_as_chalk_does() {
    String narrows = "SELECT CAST(vwap AS DECIMAL(10, 2)) AS v FROM db.bars";
    String widens = "SELECT CAST(volume AS DECIMAL(12, 2)) AS w FROM db.bars";
    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(profile, narrows).getQueryText())
          .as(profile.getDialect())
          .contains("CAST(\"vwap\" AS DECIMAL(10, 2))");
    }
    for (DialectProfile profile :
        List.of(TestCatalogs.sqliteProfile(), ansiProfile(), mysqlProfile(), sqlServerProfile())) {
      assertThat(remoteQuery(profile, narrows).getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("vwap")
          .doesNotContainPattern("(?i)CAST\\([`\"\\[]?vwap");
    }
    assertThat(remoteQuery(TestCatalogs.sqliteProfile(), widens).getQueryText())
        .contains("CAST(\"volume\" AS DECIMAL(12, 2))");
  }

  /**
   * F334: MySQL is sent an integer division as {@code DIV}, which truncates towards zero as Chalk
   * does, where its {@code /} would divide as decimals. A DECIMAL's division by three stays with Chalk,
   * as MySQL's {@code /} keeps four places more than the dividend has.
   */
  @Test
  void mysql_is_sent_an_integer_division_as_div() {
    String sql =
        remoteQuery(mysqlProfile(), "SELECT volume / 3 AS v, (volume + 1) / 2 * 2 AS w FROM db.bars WHERE volume / 3 = 2")
            .getQueryText();
    assertThat(sql)
        .contains("\"volume\" DIV 3 AS \"v\"")
        .contains("(\"volume\" + 1) DIV 2 * 2 AS \"w\"")
        .contains("WHERE \"volume\" DIV 3 = 2")
        .doesNotContain("/ 3");
    assertThat(remoteQuery(mysqlProfile(), "SELECT vwap / 3 AS q FROM db.bars").getQueryText())
        .contains("\"vwap\"")
        .doesNotContain("/ 3")
        .doesNotContain("DIV");
  }

  /**
   * F348: a division or a MOD whose divisor may be zero is sent only where a zero divisor is answered
   * as in Chalk: PostgreSQL for an integer or a DECIMAL, which it raises on as Chalk does, and DuckDB
   * for a double, which it answers an infinity or NaN as Chalk does. Elsewhere the source is sent the
   * column. A divisor that cannot be zero, a constant or {@code NULLIF(x, 0)}, is sent everywhere.
   */
  @Test
  void a_division_whose_divisor_may_be_zero_is_sent_only_where_zero_is_answered_as_in_chalk() {
    SourceCapabilities mod =
        TestCatalogs.fullSqlCapabilities().addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_MODULUS).build();
    String integers = "SELECT volume / volume AS q, MOD(volume, volume) AS m FROM db.bars";
    String doubles = "SELECT high / high AS q FROM db.bars";
    String decimals = "SELECT vwap / vwap AS q FROM db.bars";

    assertThat(remoteQuery(mod, TestCatalogs.postgresProfile(), integers).getQueryText())
        .contains("\"volume\" / \"volume\" AS \"q\"")
        .containsPattern("(?i)MOD\\(\"volume\", \"volume\"\\)|\"volume\" % \"volume\"");
    // F377: in the exact form, whose DIV raises on a zero divisor as / does.
    assertThat(remoteQuery(TestCatalogs.postgresProfile(), decimals).getQueryText())
        .contains("DIV(\"vwap\" * 100000000000, \"vwap\")");
    assertThat(remoteQuery(TestCatalogs.postgresProfile(), doubles).getQueryText()).doesNotContain("\"high\" /");
    assertThat(remoteQuery(TestCatalogs.duckDbProfile(), doubles).getQueryText()).contains("\"high\" / \"high\" AS \"q\"");
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.sqliteProfile(), mysqlProfile())) {
      assertThat(remoteQuery(mod, profile, integers).getQueryText())
          .as(profile.getDialect())
          .doesNotContainPattern("\"volume\" (/|//|DIV|%) \"volume\"")
          .doesNotContainPattern("(?i)MOD\\(");
      assertThat(remoteQuery(profile, decimals).getQueryText()).as(profile.getDialect()).doesNotContain("\"vwap\" /");
    }
    for (DialectProfile profile : List.of(TestCatalogs.sqliteProfile(), mysqlProfile())) {
      assertThat(remoteQuery(profile, doubles).getQueryText()).as(profile.getDialect()).doesNotContain("\"high\" /");
    }

    String nullIf = "SELECT volume / NULLIF(volume, 0) AS q, high / NULLIF(high, 0) AS r FROM db.bars";
    String constants = "SELECT volume / 3 AS q, high / 2.5E0 AS r FROM db.bars";
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile(), TestCatalogs.sqliteProfile(), mysqlProfile())) {
      assertThat(remoteQuery(profile, nullIf).getQueryText())
          .as(profile.getDialect())
          .containsPattern("\"volume\" (/|//|DIV) CASE WHEN \"volume\" = 0 THEN NULL ELSE \"volume\" END")
          .contains("\"high\" / CASE WHEN \"high\" = 0E0 THEN NULL ELSE \"high\" END");
      assertThat(remoteQuery(profile, constants).getQueryText())
          .as(profile.getDialect())
          .containsPattern("\"volume\" (/|//|DIV) 3")
          .contains("\"high\" / 2.5E0");
    }
  }

  /**
   * F377: PostgreSQL's {@code numeric} division rounds at a scale of its own, never the one ChalkQL
   * declares, so a quotient whose result is a DECIMAL is sent as {@code DIV(a * 10^(s+1), b)}, the
   * quotient cut after s + 1 places, cast into DECIMAL(p, s), which rounds it half away from zero.
   * {@code vwap / 3} is a DECIMAL(38, 20). The form is written wherever the division is: a select
   * list, a predicate, a GROUP BY, an aggregate's argument, a join condition and the division an
   * {@code AVG} is sent as.
   */
  @Test
  void postgresql_is_sent_a_decimal_quotient_cut_and_cast_into_its_scale() {
    DialectProfile postgres = TestCatalogs.postgresProfile();
    String byThree = "CAST(DIV(\"vwap\" * 1000000000000000000000, 3) * 0.000000000000000000001 AS DECIMAL(38, 20))";

    assertThat(inDialect(postgres, "SELECT vwap / 3 AS q FROM db.bars WHERE vwap / 3 > 2"))
        .contains(byThree + " AS \"q\"")
        .contains("WHERE " + byThree + " > 2.00000000000000000000")
        .doesNotContain("\"vwap\" / 3");
    assertThat(inDialect(postgres, "SELECT vwap / 3 AS q, COUNT(*) AS n FROM db.bars GROUP BY vwap / 3"))
        .contains("GROUP BY " + byThree);
    assertThat(inDialect(postgres, "SELECT SUM(vwap / 3) AS s FROM db.bars"))
        .contains("SUM(" + byThree + ")");
    assertThat(
            inDialect(
                postgres,
                "SELECT c.c_name FROM db.customer c JOIN db.orders o"
                    + " ON c.c_custkey = o.o_custkey AND o.o_totalprice / c.c_acctbal > 2"))
        .contains(
            "CAST(DIV(\"t0\".\"o_totalprice\" * 10000000000000000000, \"t\".\"c_acctbal\")"
                + " * 0.0000000000000000001 AS DECIMAL(33, 18)) > 2.000000000000000000");

    // An average is a sum over a count at DECIMAL(38, max(s, 6)), cut and cast like any quotient,
    // and cast once: the planner's own cast of it to that type adds nothing to the form's.
    assertThat(inDialect(postgres, "SELECT symbol, AVG(vwap) AS a FROM db.bars GROUP BY symbol"))
        .contains("\"symbol\", CAST(DIV(SUM(\"vwap\") * 100000000000, COUNT(\"vwap\")) * 0.00000000001 AS DECIMAL(38, 10)) AS \"a\"")
        .doesNotContain("CAST(CAST(")
        .doesNotContain(" / ");
    assertThat(inDialect(postgres, "SELECT symbol, AVG(volume) AS a FROM db.bars GROUP BY symbol"))
        .contains("\"symbol\", CAST(DIV(")
        .contains("AS DECIMAL(38, 6)) AS \"a\"")
        .doesNotContain("CAST(CAST(DIV(");
  }

  /**
   * F377: the exact form writes each operand once, so a parameter is bound once and a quotient of
   * a quotient grows by one form rather than doubling. A dividend PostgreSQL would read as an
   * integer, an integer column or a literal with no fraction, is cast to a DECIMAL first, so its
   * product with a power of ten cannot overflow an integer; a divisor is taken as it is. A scale
   * reduced below the dividend's, DECIMAL(38, 20) over DECIMAL(10, 2) at 18 places, cuts a
   * dividend with a fraction.
   */
  @Test
  void the_exact_form_writes_each_operand_once_and_casts_an_integer_dividend() {
    DialectProfile postgres = TestCatalogs.postgresProfile();

    RemoteQuery parameter = remoteQuery(postgres, "SELECT vwap / ? AS q FROM db.bars");
    assertThat(parameter.getQueryText())
        .contains("CAST(DIV(\"vwap\" * 100000000000, ?) * 0.00000000001 AS DECIMAL(38, 10))");
    assertThat(parameter.getQueryText().chars().filter(c -> c == '?').count()).isEqualTo(1);
    assertThat(parameter.getParametersCount()).isEqualTo(1);

    String nested = inDialect(postgres, "SELECT (vwap / 3) / 7 AS q FROM db.bars");
    assertThat(nested.split("\"vwap\"", -1)).hasSize(2);
    assertThat(nested.split("DIV\\(", -1)).hasSize(3);

    assertThat(inDialect(postgres, "SELECT trade_count / vwap AS r, vwap / trade_count AS s FROM db.bars"))
        .contains("DIV(CAST(\"trade_count\" AS DECIMAL(10, 0)) * ")
        .contains("DIV(\"vwap\" * 1000000000000000000000, \"trade_count\")");
    assertThat(inDialect(postgres, "SELECT CAST(3 AS DECIMAL(5, 0)) / vwap AS r FROM db.bars"))
        .contains("DIV(CAST(3 AS DECIMAL(5, 0)) * ");
    assertThat(
            inDialect(
                postgres,
                "SELECT CAST(vwap AS DECIMAL(38, 20)) / CAST(trade_count AS DECIMAL(10, 2)) AS q FROM db.bars"))
        .contains(
            "CAST(DIV(CAST(\"vwap\" AS DECIMAL(38, 20)) * 10000000000000000000,"
                + " CAST(\"trade_count\" AS DECIMAL(10, 2))) * 0.0000000000000000001 AS DECIMAL(38, 18))");
    // At the largest scale, 38, the powers of ten have 39 places.
    assertThat(inDialect(postgres, "SELECT CAST(vwap AS DECIMAL(38, 38)) / 3 AS q FROM db.bars"))
        .contains(
            "CAST(DIV(CAST(\"vwap\" AS DECIMAL(38, 38)) * 1" + "0".repeat(39) + ", 3) * 0."
                + "0".repeat(38) + "1 AS DECIMAL(38, 38))");
  }

  /**
   * F377 leaves every other division as it was: PostgreSQL's integer division truncates as
   * ChalkQL's does and its double division is a double's. No other dialect divides a DECIMAL by three as
   * ChalkQL does, so ChalkQL divides for each.
   */
  @Test
  void only_a_decimal_quotient_sent_to_postgresql_is_written_exactly() {
    String sql = "SELECT volume / 3 AS i, high / 3 AS d FROM db.bars WHERE volume / 3 = 2";
    assertThat(inDialect(TestCatalogs.postgresProfile(), sql))
        .contains("\"volume\" / 3 AS \"i\"")
        .contains("\"high\" / 3 AS \"d\"")
        .contains("WHERE \"volume\" / 3 = 2")
        .doesNotContain("DIV(");
    for (DialectProfile profile :
        List.of(TestCatalogs.duckDbProfile(), TestCatalogs.sqliteProfile(), ansiProfile(), mysqlProfile())) {
      assertThat(remoteQuery(profile, "SELECT vwap / 3 AS q FROM db.bars").getQueryText())
          .as(profile.getDialect())
          .contains("\"vwap\"")
          .doesNotContain("/ 3")
          .doesNotContain("DIV(");
    }
  }

  /**
   * F377: a division by a constant whose reciprocal ends is that multiplication, which PostgreSQL, DuckDB
   * and MySQL compute exactly: by 4, by 0.8, by -8. One by 3 never ends, and a dialect that computes in
   * doubles, or that ChalkQL has not measured, is sent the column.
   */
  @Test
  void a_division_by_a_constant_whose_reciprocal_ends_is_sent_as_a_multiplication() {
    String sql = "SELECT vwap / 4 AS q, vwap / 0.8 AS r, vwap / -8 AS s FROM db.bars WHERE vwap / 4 > 2";
    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(profile, sql).getQueryText())
          .as(profile.getDialect())
          .contains("CAST(\"vwap\" * 0.25 AS DECIMAL(38, 20)) AS \"q\"")
          .contains("CAST(\"vwap\" * 1.25 AS DECIMAL(")
          .contains("CAST(\"vwap\" * -0.125 AS DECIMAL(38, 20)) AS \"s\"")
          .contains("WHERE CAST(\"vwap\" * 0.25 AS DECIMAL(38, 20)) > 2")
          .doesNotContain("DIV(")
          .doesNotContain(" / ");
    }
    // Eighteen whole digits divided by four fit the eighteen DECIMAL(38, 20) has, so nothing guards it.
    assertThat(remoteQuery(mysqlProfile(), sql).getQueryText())
        .contains("CAST(\"vwap\" * 0.25 AS DECIMAL(38, 20)) AS \"q\"")
        .doesNotContain("CASE WHEN");
    for (DialectProfile profile : List.of(TestCatalogs.sqliteProfile(), ansiProfile(), sqlServerProfile())) {
      assertThat(remoteQuery(profile, sql).getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("vwap")
          .doesNotContain("0.25")
          .doesNotContain(" / ");
    }
  }

  /**
   * F340: ChalkQL rounds {@code vwap * 2}, a DECIMAL(28, 10) times an integer, into a DECIMAL(38, 9), so a
   * database is sent that cast wherever the product is: a select list, a filter, a grouping, a sum. MySQL's
   * cast answers the largest DECIMAL for a value past it, so where one may be, it is sent a term that
   * raises.
   */
  @Test
  void a_decimal_result_chalkql_rounds_is_cast_into_its_scale() {
    String product = "CAST(\"vwap\" * 2 AS DECIMAL(38, 9))";
    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(profile, "SELECT vwap * 2 AS p FROM db.bars WHERE vwap * 2 > 5").getQueryText())
          .as(profile.getDialect())
          .contains(product + " AS \"p\"")
          .contains("WHERE " + product + " > 5");
      assertThat(remoteQuery(profile, "SELECT vwap * 2 AS p, SUM(vwap * 2) AS s FROM db.bars GROUP BY vwap * 2").getQueryText())
          .as(profile.getDialect())
          .contains("GROUP BY " + product);
      // Each step is rounded, as ChalkQL rounds each: the product at nine places, its square at six.
      assertThat(remoteQuery(profile, "SELECT vwap * 2 * vwap AS p FROM db.bars").getQueryText())
          .as(profile.getDialect())
          .contains("CAST(" + product + " * \"vwap\" AS DECIMAL(38, 6))");
    }
    // Twice eighteen whole digits always fits the 29 of DECIMAL(38, 9); a product of 36 may not fit 32.
    assertThat(remoteQuery(mysqlProfile(), "SELECT vwap * 2 AS p, vwap * vwap AS q FROM db.bars").getQueryText())
        .contains("SELECT " + product + " AS \"p\", ")
        .contains(
            "CAST(\"vwap\" * \"vwap\" AS DECIMAL(38, 6))"
                + " + CASE WHEN ABS(\"vwap\" * \"vwap\") >= 99999999999999999999999999999999.9999995"
                + " THEN CAST(\"vwap\" * \"vwap\" AS SIGNED) * 2 ELSE 0 END AS \"q\"");
    for (DialectProfile profile : List.of(TestCatalogs.sqliteProfile(), ansiProfile(), sqlServerProfile())) {
      assertThat(remoteQuery(profile, "SELECT vwap * 2 AS p FROM db.bars WHERE vwap * 2 > 5").getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("vwap")
          .doesNotContain("* 2");
    }
  }

  /** F378: a host's own cast of the result to its own type is that one cast, not lost and not doubled. */
  @Test
  void a_cast_written_over_a_rounded_decimal_is_written_once() {
    String sql = "SELECT CAST(vwap * 2 AS DECIMAL(38, 9)) AS p FROM db.bars WHERE CAST(vwap * 2 AS DECIMAL(38, 9)) > 5";
    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(profile, sql).getQueryText())
          .as(profile.getDialect())
          .contains("CAST(\"vwap\" * 2 AS DECIMAL(38, 9)) AS \"p\"")
          .contains("WHERE CAST(\"vwap\" * 2 AS DECIMAL(38, 9)) > 5")
          .doesNotContain("CAST(CAST(");
    }
    assertThat(remoteQuery(ansiProfile(), sql).getQueryText()).doesNotContain("* 2");
  }

  /**
   * F340: DuckDB refuses a product of more than 38 places for any values, and raises for a sum of two
   * DECIMAL(38, s) that ChalkQL adds, so both are ChalkQL's there. PostgreSQL is sent both. An answer that
   * keeps every place is sent as it is written, with no cast.
   */
  @Test
  void what_a_database_cannot_compute_for_every_value_stays_in_chalkql() {
    String places = "SELECT CAST(vwap AS DECIMAL(38, 20)) * CAST(vwap AS DECIMAL(38, 20)) AS p FROM db.bars";
    String sum = "SELECT CAST(vwap AS DECIMAL(38, 20)) + CAST(volume AS DECIMAL(38, 2)) AS p FROM db.bars";
    for (String sql : List.of(places, sum)) {
      assertThat(remoteQuery(TestCatalogs.postgresProfile(), sql).getQueryText())
          .as(sql)
          .containsPattern("CAST\\(CAST\\(\"vwap\" AS DECIMAL\\(38, 20\\)\\) [*+] ");
      assertThat(remoteQuery(TestCatalogs.duckDbProfile(), sql).getQueryText())
          .as(sql)
          .doesNotContainPattern("\\) [*+] ");
    }
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile(), ansiProfile(), mysqlProfile())) {
      assertThat(remoteQuery(profile, "SELECT vwap + 1.5 AS p FROM db.bars").getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("vwap")
          .contains(" + 1.5 AS ")
          .doesNotContain("CAST(");
    }
  }

  private static DialectProfile pushing(DecimalPushdown pushdown, DialectProfile profile) {
    return profile.toBuilder().setDecimalPushdown(pushdown).build();
  }

  /**
   * An aggregate over arithmetic a database does its own way is one row for each group by default, in the
   * database's digits, and every row to a host that is strict. Unset is the default. A database that
   * answers as ChalkQL does is sent the same either way.
   */
  @Test
  void an_aggregate_takes_the_databases_own_decimal_pushdown_unless_the_host_is_strict() {
    String sql = "SELECT symbol, SUM(vwap / 3) AS s, AVG(vwap / 3) AS a, MAX(vwap / 3) AS m FROM db.bars GROUP BY symbol";
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), mysqlProfile(), sqlServerProfile(), ansiProfile())) {
      for (DecimalPushdown lenient :
          List.of(
              DecimalPushdown.DECIMAL_PUSHDOWN_UNSPECIFIED,
              DecimalPushdown.DECIMAL_PUSHDOWN_AGGREGATES,
              DecimalPushdown.DECIMAL_PUSHDOWN_ALL)) {
        assertThat(remoteQuery(pushing(lenient, profile), sql).getQueryText())
            .as(profile.getDialect() + " " + lenient)
            .containsPattern("(?i)SUM\\(CAST\\(\\W?vwap\\W? / 3 AS DECIMAL\\(38, \\d+\\)\\)\\)")
            .contains("GROUP BY");
      }
      assertThat(
              remoteQuery(pushing(DecimalPushdown.DECIMAL_PUSHDOWN_STRICT, profile), sql).getQueryText())
          .as(profile.getDialect())
          .containsIgnoringCase("vwap")
          .doesNotContain("/ 3")
          .doesNotContain("GROUP BY");
    }
    for (DecimalPushdown any :
        List.of(
            DecimalPushdown.DECIMAL_PUSHDOWN_STRICT,
            DecimalPushdown.DECIMAL_PUSHDOWN_AGGREGATES,
            DecimalPushdown.DECIMAL_PUSHDOWN_ALL)) {
      assertThat(remoteQuery(pushing(any, TestCatalogs.postgresProfile()), sql).getQueryText())
          .as(any.name())
          .contains("SUM(CAST(DIV(")
          .contains("GROUP BY");
      assertThat(
              remoteQuery(
                      pushing(any, TestCatalogs.duckDbProfile()),
                      "SELECT symbol, SUM(vwap / 4) AS s FROM db.bars GROUP BY symbol")
                  .getQueryText())
          .as(any.name())
          .contains("SUM(CAST(\"vwap\" * 0.25 AS DECIMAL(38, 20)))");
    }
  }

  /**
   * By default nothing but an aggregate's answer comes of a database's own digits: a filter, a grouping, a
   * select list, a DISTINCT, and a condition inside an aggregate all stay ChalkQL's. A host that accepts
   * them anywhere has them sent.
   */
  @Test
  void what_decides_a_row_or_a_group_stays_chalkqls_by_default() {
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), mysqlProfile(), sqlServerProfile())) {
      for (String sql :
          List.of(
              "SELECT vwap / 3 AS q FROM db.bars",
              "SELECT symbol FROM db.bars WHERE vwap / 3 > 2",
              "SELECT symbol, SUM(vwap / 7) AS s FROM db.bars WHERE vwap / 3 > 2 GROUP BY symbol",
              "SELECT vwap / 3 AS k, SUM(vwap / 3) AS s FROM db.bars GROUP BY vwap / 3",
              "SELECT symbol, SUM(vwap / 7) AS s, COUNT(DISTINCT vwap / 3) AS d FROM db.bars GROUP BY symbol",
              "SELECT symbol, SUM(vwap) FILTER (WHERE vwap / 3 > 2) AS s FROM db.bars GROUP BY symbol",
              "SELECT symbol, SUM(CASE WHEN vwap / 3 > 2 THEN vwap / 7 END) AS s FROM db.bars GROUP BY symbol",
              "SELECT symbol, SUM(CAST(vwap / 3 AS BIGINT)) AS s FROM db.bars GROUP BY symbol")) {
        assertThat(remoteQuery(profile, sql).getQueryText())
            .as(profile.getDialect() + ": " + sql)
            .containsIgnoringCase("vwap")
            .doesNotContain("/ 3")
            .doesNotContain("/ 7");
      }
      DialectProfile anywhere = pushing(DecimalPushdown.DECIMAL_PUSHDOWN_ALL, profile);
      assertThat(remoteQuery(anywhere, "SELECT vwap / 3 AS q FROM db.bars WHERE vwap / 3 > 2").getQueryText())
          .as(profile.getDialect())
          .containsPattern("SELECT CAST\\(\\W?vwap\\W? / 3 AS DECIMAL\\(38, \\d+\\)\\)")
          .containsPattern("WHERE CAST\\(\\W?vwap\\W? / 3 AS DECIMAL\\(38, \\d+\\)\\) > 2");
    }
  }

  /**
   * A host that accepts other digits has accepted nothing else: a division whose divisor may be zero, and
   * a product DuckDB refuses for any values, stay with ChalkQL at every setting.
   */
  @Test
  void what_a_database_would_refuse_is_never_sent_whatever_the_host_accepts() {
    String places =
        "SELECT symbol, SUM(CAST(vwap AS DECIMAL(38, 20)) * CAST(vwap AS DECIMAL(38, 20))) AS p FROM db.bars GROUP BY symbol";
    for (DecimalPushdown any :
        List.of(
            DecimalPushdown.DECIMAL_PUSHDOWN_STRICT,
            DecimalPushdown.DECIMAL_PUSHDOWN_AGGREGATES,
            DecimalPushdown.DECIMAL_PUSHDOWN_ALL)) {
      for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), mysqlProfile(), sqlServerProfile())) {
        assertThat(
                remoteQuery(
                        pushing(any, profile),
                        "SELECT symbol, SUM(vwap / trade_count) AS s FROM db.bars GROUP BY symbol")
                    .getQueryText())
            .as(profile.getDialect() + " " + any)
            .doesNotContain(" / ");
      }
      assertThat(remoteQuery(pushing(any, TestCatalogs.duckDbProfile()), places).getQueryText())
          .as(any.name())
          .doesNotContain("SUM(");
    }
  }

  /**
   * The squares {@code VAR_POP} sums are of {@code CAST(vwap AS DECIMAL(38, s))}, which has no more whole
   * digits than {@code vwap} has. So MySQL holds each exactly, and is sent them for a strict host too.
   */
  @Test
  void a_cast_that_only_widens_adds_no_digits_to_what_mysql_must_hold() {
    assertThat(
            remoteQuery(
                    pushing(DecimalPushdown.DECIMAL_PUSHDOWN_STRICT, mysqlProfile()),
                    "SELECT symbol, VAR_POP(vwap) AS v FROM db.bars GROUP BY symbol")
                .getQueryText())
        .contains("SUM(CAST(CAST(\"vwap\" AS DECIMAL(38, ")
        .contains("GROUP BY");
  }

  /**
   * SQLite's doubles hold fifteen digits, and a quotient is declared with more, so it is sent one only to a
   * host that accepts its arithmetic anywhere: rounded, as its cast rounds nothing, and of a double, as it
   * divides 10.00 by 3 as integers.
   */
  @Test
  void sqlite_is_sent_a_quotient_only_where_its_arithmetic_is_accepted_anywhere() {
    String sql = "SELECT symbol, SUM(vwap / 3) AS s FROM db.bars GROUP BY symbol";
    assertThat(remoteQuery(TestCatalogs.sqliteProfile(), sql).getQueryText()).doesNotContain("SUM(");
    assertThat(
            remoteQuery(
                    pushing(DecimalPushdown.DECIMAL_PUSHDOWN_ALL, TestCatalogs.sqliteProfile()), sql)
                .getQueryText())
        .containsPattern("SUM\\(ROUND\\(CAST\\(\"vwap\" AS DOUBLE\\) / 3, \\d+\\)\\)")
        .contains("GROUP BY");
  }

  /**
   * F379: SQLite computes a DECIMAL as a double, exact to fifteen digits, so arithmetic declared with more
   * is ChalkQL's, though none of its places are dropped; with fifteen or fewer it is sent.
   */
  @Test
  void decimal_pushdown_wider_than_a_double_stays_in_chalkql_over_sqlite() {
    assertThat(remoteQuery(TestCatalogs.sqliteProfile(), "SELECT vwap + 1.5 AS p FROM db.bars").getQueryText())
        .doesNotContain("1.5");
    assertThat(
            remoteQuery(TestCatalogs.sqliteProfile(), "SELECT CAST(trade_count AS DECIMAL(10, 2)) + 1.5 AS p FROM db.bars")
                .getQueryText())
        .contains("+ 1.5");
  }

  /**
   * F361: {@code FLOOR} written with {@code TRUNCATE} and compared in a {@code WHERE} reaches the gate
   * as a {@code CASE} of comparisons, and PostgreSQL and DuckDB are sent it whole. A {@code CASE} that
   * answers a constant becomes a truth test, {@code IS NOT TRUE} over a nullable column, and they are
   * sent that as written. A dialect Chalk has not measured keeps the filter and is sent the column.
   */
  @Test
  void a_filter_on_a_conditional_or_a_truth_test_is_sent_where_the_dialect_is_measured() {
    String floor = "CASE WHEN vwap < TRUNCATE(vwap) THEN TRUNCATE(vwap) - 1 ELSE TRUNCATE(vwap) END";
    String constant = "SELECT vwap FROM db.bars WHERE CASE WHEN vwap < 1 THEN 1 ELSE 2 END = 2";
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(
              remoteQuery(truncating(), profile, "SELECT vwap FROM db.bars WHERE " + floor + " = 10")
                  .getQueryText())
          .as(profile.getDialect())
          .contains(
              "WHERE CASE WHEN \"vwap\" < TRUNC(\"vwap\") THEN TRUNC(\"vwap\") - 1 = 10.0000000000 ELSE");
      assertThat(remoteQuery(truncating(), profile, constant).getQueryText())
          .as(profile.getDialect())
          .contains("WHERE \"vwap\" < 1.0000000000 IS NOT TRUE");
    }
    for (DialectProfile profile : List.of(ansiProfile(), sqlServerProfile(), mysqlProfile())) {
      assertThat(remoteQuery(truncating(), profile, constant).getQueryText())
          .as(profile.getDialect())
          .doesNotContain("WHERE");
    }
  }

  /**
   * F363, D390: PostgreSQL is sent a comparison of two rows as written, which it answers from an
   * index on the same columns by seeking straight to the row. Every other dialect is sent the
   * comparisons of values it stands for, the first pair's bound in front, so a database can still
   * seek to that; none is sent a row value it might compare otherwise. {@code <>} is any pair
   * differing everywhere.
   */
  @Test
  void a_comparison_of_rows_is_sent_as_written_to_postgresql_and_as_values_elsewhere() {
    SourceCapabilities capabilities = TestCatalogs.fullSqlCapabilities().build();
    DialectProfile postgres = TestCatalogs.postgresProfile();
    assertThat(
            remoteQuery(capabilities, postgres, "SELECT symbol FROM db.bars WHERE (trade_count, volume) > (5, 7)")
                .getQueryText())
        .contains("WHERE (\"trade_count\", \"volume\") > (5, 7)");
    assertThat(
            remoteQuery(capabilities, postgres, "SELECT symbol FROM db.bars WHERE (trade_count, volume) <= (?, ?)")
                .getQueryText())
        .contains("WHERE (\"trade_count\", \"volume\") <= (?, ?)");
    assertThat(
            remoteQuery(
                    capabilities,
                    postgres,
                    "SELECT symbol FROM db.bars WHERE (open, high, low) >= (1.0E0, 2.0E0, 3.0E0)")
                .getQueryText())
        .contains("WHERE (\"open\", \"high\", \"low\") >= (1.0E0, 2.0E0, 3.0E0)");

    for (DialectProfile profile :
        List.of(
            TestCatalogs.duckDbProfile(),
            TestCatalogs.sqliteProfile(),
            ansiProfile(),
            sqlServerProfile(),
            mysqlProfile())) {
      assertThat(
              remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE (trade_count, volume) > (5, 7)")
                  .getQueryText())
          .as(profile.getDialect())
          .contains(
              "WHERE \"trade_count\" >= 5 AND (\"trade_count\" > 5 OR \"trade_count\" = 5 AND \"volume\" > 7)")
          .doesNotContain("(\"trade_count\", \"volume\")");
    }
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.sqliteProfile())) {
      assertThat(
              remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE (trade_count, volume) <= (?, ?)")
                  .getQueryText())
          .as(profile.getDialect())
          .contains(
              "WHERE \"trade_count\" <= ? AND (\"trade_count\" < ? OR \"trade_count\" = ? AND \"volume\" <= ?)");
    }
    for (DialectProfile profile :
        List.of(postgres, TestCatalogs.duckDbProfile(), TestCatalogs.sqliteProfile())) {
      assertThat(
              remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE (open, close) <> (1.0E0, 2.0E0)")
                  .getQueryText())
          .as(profile.getDialect())
          .contains("WHERE \"open\" <> 1.0E0 OR \"close\" <> 2.0E0");
    }
  }

  /**
   * F363, D390: where the filter pins a row's first value to the value it is compared with, the
   * pair is equal in every row it keeps, and PostgreSQL is sent the rest, which it seeks an index to
   * from the pin. A row pinned in every pair is decided: {@code >} for no row, {@code >=} for all.
   */
  @Test
  void a_row_comparison_drops_the_values_the_filter_pins() {
    SourceCapabilities capabilities = TestCatalogs.fullSqlCapabilities().build();
    DialectProfile postgres = TestCatalogs.postgresProfile();
    assertThat(
            remoteQuery(
                    capabilities,
                    postgres,
                    "SELECT symbol FROM db.bars WHERE trade_count = 5 AND (trade_count, volume, open) > (5, 7, 1.0E0)")
                .getQueryText())
        .contains("\"trade_count\" = 5")
        .contains("(\"volume\", \"open\") > (7, 1.0E0)")
        .doesNotContain("(\"trade_count\", \"volume\"");
    assertThat(
            remoteQuery(
                    capabilities,
                    postgres,
                    "SELECT symbol FROM db.bars WHERE trade_count = 5 AND (trade_count, volume) > (5, 7)")
                .getQueryText())
        .contains("\"trade_count\" = 5 AND \"volume\" > 7");
    assertThat(
            remoteQuery(
                    capabilities,
                    postgres,
                    "SELECT symbol FROM db.bars WHERE trade_count = 5 AND (trade_count, volume) > (3, 7)")
                .getQueryText())
        .as("a different value is not pinned")
        .contains("(\"trade_count\", \"volume\") > (3, 7)");
  }

  /**
   * F362, D389: a comparison with a constant is sent over the column, the constant moved to the
   * column's type and rounded the way the comparison points, where the cast Calcite wrote loses
   * nothing; and {@code FLOOR} or {@code CEIL} compared with a constant is sent as the range it
   * stands for. Every dialect takes a plain comparison, so each is sent it. A cast that may lose
   * something stays, and so does {@code FLOOR} of a double compared with {@code <>}, true for a NaN.
   */
  @Test
  void a_comparison_with_a_constant_is_sent_over_the_column() {
    SourceCapabilities capabilities = TestCatalogs.fullSqlCapabilities().build();
    List<DialectProfile> every =
        List.of(
            TestCatalogs.postgresProfile(),
            TestCatalogs.duckDbProfile(),
            TestCatalogs.sqliteProfile(),
            ansiProfile(),
            sqlServerProfile(),
            mysqlProfile());
    for (DialectProfile profile : every) {
      assertThat(remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE trade_count >= 2.5").getQueryText())
          .as(profile.getDialect())
          .contains("WHERE \"trade_count\" >= 3")
          .doesNotContain("CAST");
      assertThat(remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE trade_count < 2.5").getQueryText())
          .as(profile.getDialect())
          .contains("WHERE \"trade_count\" <= 2");
      assertThat(
              remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE trade_count IN (2.5, 3, 4.0)")
                  .getQueryText())
          .as(profile.getDialect())
          .contains("\"trade_count\" IN (3, 4)");
      assertThat(remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE FLOOR(high) = 2").getQueryText())
          .as(profile.getDialect())
          .contains("WHERE \"high\" >= 2.0E0 AND \"high\" < 3.0E0")
          .doesNotContain("FLOOR");
      assertThat(remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE volume >= 2.5E0").getQueryText())
          .as(profile.getDialect() + ": a BIGINT does not fit a double, so its cast stays")
          .contains("CAST(\"volume\"");
      assertThat(remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE FLOOR(high) <> 2").getQueryText())
          .as(profile.getDialect() + ": a NaN's FLOOR is not 2, and no range of high holds a NaN")
          .doesNotContain("WHERE");
    }
    for (DialectProfile profile : List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile())) {
      assertThat(remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE CEIL(vwap) = 10").getQueryText())
          .as(profile.getDialect())
          .contains("WHERE \"vwap\" > 9.0000000000 AND \"vwap\" <= 10.0000000000");
      assertThat(
              remoteQuery(capabilities, profile, "SELECT symbol FROM db.bars WHERE vwap >= 10.12345678901")
                  .getQueryText())
          .as(profile.getDialect() + ": a longer scale rounds up to the column's")
          .contains("WHERE \"vwap\" >= 10.1234567891");
    }
  }

  /**
   * F363, D390: a parameter in a row takes the type of the value it is paired with in the other row,
   * so {@code (a, ?) > (?, b)}, keyset paging over {@code ORDER BY a, b DESC}, plans with
   * parameters: the first takes {@code volume}'s BIGINT, the second {@code trade_count}'s INTEGER.
   * PostgreSQL is sent it as written and SQLite the comparisons of values. A pair of two
   * parameters says nothing about either, and is still refused.
   */
  @Test
  void a_parameter_in_a_row_takes_the_type_of_the_value_it_is_paired_with() {
    SourceCapabilities capabilities = TestCatalogs.fullSqlCapabilities().build();
    String sql =
        "SELECT symbol FROM db.bars WHERE (trade_count, ?) > (?, volume)"
            + " ORDER BY trade_count, volume DESC";
    assertThat(remoteQuery(capabilities, TestCatalogs.postgresProfile(), sql).getQueryText())
        .contains("WHERE (\"trade_count\", ?) > (?, \"volume\")");
    assertThat(remoteQuery(capabilities, TestCatalogs.sqliteProfile(), sql).getQueryText())
        .contains(
            "WHERE \"trade_count\" >= ? AND (\"trade_count\" > ? OR \"trade_count\" = ? AND ? > \"volume\")");

    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(TestCatalogs.withRemote("db", capabilities, TestCatalogs.postgresProfile()));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      assertThat(result.parameterRowType().getFieldList())
          .extracting(field -> field.getType().getSqlTypeName().getName())
          .containsExactly("BIGINT", "INTEGER");
    } catch (Exception e) {
      throw new AssertionError(e);
    }
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      assertThatThrownBy(
              () -> pipeline.plan("SELECT symbol FROM db.bars WHERE (trade_count, ?) > (?, ?)", false))
          .hasStackTraceContaining("Illegal use of dynamic parameter");
    }
  }

  /**
   * F364: {@code COALESCE} is sent as written, not as the {@code CASE} Calcite converts it to, so a
   * database's index on the {@code COALESCE} matches it: a keyset page over a nullable key, its order
   * and the value it returns. A value cast to another type keeps its cast, and a {@code CASE} that
   * is not a {@code COALESCE} stays a {@code CASE}.
   */
  @Test
  void coalesce_is_sent_as_written() {
    DialectProfile postgres = TestCatalogs.postgresProfile();
    assertThat(
            remoteQuery(
                    postgres,
                    "SELECT symbol, COALESCE(trade_count, 0) AS n FROM db.bars"
                        + " WHERE (COALESCE(trade_count, 0), volume) > (?, ?)"
                        + " ORDER BY COALESCE(trade_count, 0), volume LIMIT 20")
                .getQueryText())
        .contains("COALESCE(\"trade_count\", 0) AS \"n\"")
        .contains("WHERE (COALESCE(\"trade_count\", 0), \"volume\") > (?, ?)")
        .doesNotContain("CASE");
    assertThat(remoteQuery(postgres, "SELECT COALESCE(vwap, 0) AS v FROM db.bars").getQueryText())
        .isEqualTo("SELECT COALESCE(\"vwap\", 0.0000000000) AS \"v\" FROM \"bars\"");
    assertThat(
            remoteQuery(postgres, "SELECT COALESCE(CAST(trade_count AS DOUBLE), open) AS v FROM db.bars")
                .getQueryText())
        .contains("COALESCE(CAST(\"trade_count\" AS DOUBLE PRECISION), \"open\")");
    assertThat(
            remoteQuery(
                    postgres,
                    "SELECT CASE WHEN trade_count IS NOT NULL THEN volume ELSE 0 END AS v FROM db.bars")
                .getQueryText())
        .contains("CASE WHEN \"trade_count\" IS NOT NULL THEN \"volume\" ELSE 0 END");
  }

  private static SourceCapabilities truncating() {
    return TestCatalogs.fullSqlCapabilities()
        .addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_TRUNCATE)
        .build();
  }

  /**
   * F336, D388: any other dialect keeps such a cast, since Chalk has not measured how it rounds,
   * and is sent the column instead. A cast that drops nothing is sent everywhere, as before.
   */
  @Test
  void a_cast_to_an_integer_that_drops_a_fraction_stays_with_chalk_where_the_dialect_may_round() {
    for (DialectProfile profile : List.of(ansiProfile(), sqlServerProfile(), mysqlProfile())) {
      Pushed rounding = pushed(profile, "SELECT CAST(high AS INTEGER) AS h, volume FROM db.bars");
      assertThat(rounding.queries()).as(profile.getDialect()).isNotEmpty();
      for (RemoteQuery query : rounding.queries()) {
        assertThat(query.getQueryText())
            .as(profile.getDialect())
            .containsIgnoringCase("high")
            .doesNotContainPattern("(?i)CAST\\([`\"\\[]?high")
            .doesNotContain("ROUND(");
      }

      Pushed exact = pushed(profile, "SELECT CAST(volume AS INTEGER) AS v FROM db.bars");
      assertThat(exact.queries()).as(profile.getDialect()).hasSize(1);
      assertThat(exact.queries().get(0).getQueryText())
          .as(profile.getDialect())
          .containsPattern("(?i)CAST\\([`\"\\[]?volume");
    }
  }

  /**
   * F303: a cast of a string compared with a value is written out in every dialect Chalk builds.
   * Calcite's writer dropped it, and {@code l_comment > 2} is a refusal in DuckDB and PostgreSQL and
   * a comparison of text in SQLite, where {@code '10' > '2'} is false.
   */
  @Test
  void a_cast_of_a_string_in_a_comparison_is_written_out() {
    for (DialectProfile profile :
        List.of(
            TestCatalogs.sqliteProfile(),
            TestCatalogs.duckDbProfile(),
            TestCatalogs.postgresProfile(),
            ansiProfile())) {
      String sql =
          inDialect(profile, "SELECT l_orderkey FROM db.lineitem WHERE CAST(l_comment AS INTEGER) > 2");
      assertThat(sql).as(profile.getDialect()).containsIgnoringCase("CAST(\"l_comment\" AS");
    }
  }

  /**
   * The generated SQL for one statement in one dialect, with the capabilities a source under that
   * profile could honestly declare: the catalog validator refuses a LIKE shape where the profile's
   * collation is not Chalk's, which is what the PostgreSQL preset says of a cluster with a locale
   * (D89).
   */
  private static String inDialect(DialectProfile profile, String sql) {
    SourceCapabilities.Builder capabilities = TestCatalogs.fullSqlCapabilities();
    if (profile.getStringCollation() != chalk.ir.v1.StringCollation.STRING_COLLATION_BINARY
        && !profile.getLikeMatchesCodePoints()) {
      List<chalk.ir.v1.PredicateShape> shapes =
          new ArrayList<>(capabilities.getPushablePredicatesList());
      shapes.remove(chalk.ir.v1.PredicateShape.PREDICATE_SHAPE_LIKE);
      shapes.remove(chalk.ir.v1.PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX);
      capabilities.clearPushablePredicates().addAllPushablePredicates(shapes);
    }

    return remoteQuery(capabilities.build(), profile, sql).getQueryText();
  }

  /**
   * D315: PostgreSQL's LIKE takes a backslash as its escape when no ESCAPE clause names one, and
   * Chalk's has none, so every LIKE pushed there without one is written with {@code ESCAPE ''}.
   * One that names its escape is written as it is, and no other dialect gains a clause.
   */
  @Test
  void a_like_pushed_to_postgresql_names_no_escape_character() {
    assertThat(
            inDialect(
                TestCatalogs.postgresProfile(),
                "SELECT c_name FROM db.customer WHERE c_name LIKE 'Customer\\_%'"))
        .contains("LIKE 'Customer\\_%' ESCAPE ''");
    assertThat(
            inDialect(
                TestCatalogs.postgresProfile(),
                "SELECT c_name FROM db.customer WHERE c_name NOT LIKE '%#0001%'"))
        .contains("NOT LIKE '%#0001%' ESCAPE ''");
    assertThat(
            inDialect(
                TestCatalogs.postgresProfile(),
                "SELECT c_name FROM db.customer WHERE c_name LIKE 'Customer!_%' ESCAPE '!'"))
        .contains("LIKE 'Customer!_%' ESCAPE '!'")
        .doesNotContain("ESCAPE ''");
    assertThat(
            inDialect(
                TestCatalogs.duckDbProfile(),
                "SELECT c_name FROM db.customer WHERE c_name LIKE 'Customer%'"))
        .contains("LIKE 'Customer%'")
        .doesNotContain("ESCAPE");
  }

  /**
   * F337: MySQL's LIKE takes a backslash as its escape when no ESCAPE clause names one, as
   * PostgreSQL's does, and MySQL reads {@code ESCAPE ''} as none. Its string literals double the
   * backslash, so the pattern is the one Chalk matches.
   */
  @Test
  void a_like_pushed_to_mysql_names_no_escape_character() {
    assertThat(inDialect(mysqlProfile(), "SELECT c_name FROM db.customer WHERE c_name LIKE 'Customer\\_%'"))
        .contains("LIKE 'Customer\\\\_%' ESCAPE ''");
    assertThat(inDialect(mysqlProfile(), "SELECT c_name FROM db.customer WHERE c_name NOT LIKE '%#0001%'"))
        .contains("NOT LIKE '%#0001%' ESCAPE ''");
    assertThat(
            inDialect(
                mysqlProfile(), "SELECT c_name FROM db.customer WHERE c_name LIKE 'Customer!_%' ESCAPE '!'"))
        .contains("LIKE 'Customer!_%' ESCAPE '!'")
        .doesNotContain("ESCAPE ''");
  }

  /**
   * F335: MySQL reads {@code ||} as a logical OR unless {@code PIPES_AS_CONCAT} is set, so a
   * concatenation is written {@code CONCAT}, a chain as one call, in a select list and in a
   * predicate. Every other dialect keeps {@code ||}.
   */
  @Test
  void a_concatenation_pushed_to_mysql_is_written_concat() {
    SourceCapabilities concat =
        TestCatalogs.fullSqlCapabilities().addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_CONCAT).build();
    String sql =
        remoteQuery(
                concat,
                mysqlProfile(),
                "SELECT c_name || '-' || c_name AS pair FROM db.customer WHERE c_name || '!' = 'Customer#1!'")
            .getQueryText();
    assertThat(sql)
        .contains("CONCAT(\"c_name\", '-', \"c_name\") AS \"pair\"")
        .contains("CONCAT(\"c_name\", '!') = 'Customer#1!'")
        .doesNotContain("||");
    assertThat(remoteQuery(concat, TestCatalogs.duckDbProfile(), "SELECT c_name || '-' AS pair FROM db.customer").getQueryText())
        .contains("\"c_name\" || '-'");
  }

  /**
   * F339: Calcite writes a {@code FULL JOIN} for MySQL, whose dialect says it has none, as a
   * {@code LEFT JOIN} {@code UNION ALL}'d with a {@code RIGHT JOIN} over a derived table that
   * repeats a column name, which MySQL refuses. The join stays in Chalk, over two pushed reads;
   * PostgreSQL, DuckDB and SQLite are sent it as written.
   */
  @Test
  void a_full_join_stays_in_chalk_for_a_dialect_without_one() {
    String sql =
        "SELECT a.symbol, b.volume AS bv FROM db.bars a "
            + "FULL JOIN (SELECT symbol, volume FROM db.bars WHERE volume > 5) b ON a.symbol = b.symbol";

    Pushed mysql = pushed(mysqlProfile(), sql);
    assertThat(mysql.queries()).hasSize(2);
    assertThat(mysql.queries()).allSatisfy(q -> assertThat(q.getQueryText()).doesNotContain("JOIN"));
    assertThat(mysql.planText()).contains("joinType=[full]");

    for (DialectProfile profile :
        List.of(
            TestCatalogs.postgresProfile(),
            TestCatalogs.duckDbProfile(),
            TestCatalogs.sqliteProfile())) {
      assertThat(remoteQuery(profile, sql).getQueryText())
          .contains("FULL JOIN")
          .doesNotContain("UNION ALL");
    }
  }

  /** A dynamic parameter becomes a positional placeholder, and the plan records it. */
  @Test
  void a_parameter_becomes_a_placeholder_and_is_carried_on_the_node() {
    RemoteQuery query =
        remoteQuery(
            TestCatalogs.duckDbProfile(), "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > ?");

    assertThat(query.getQueryText()).contains("?");
    assertThat(query.getParametersCount()).isEqualTo(1);
  }

  /**
   * A source that does not take parameters never sees one: the gate refuses to push an expression
   * containing a {@code RexDynamicParam}, so the filter stays local and the remote query is a plain
   * scan.
   */
  @Test
  void a_source_without_parameters_keeps_the_parameterised_filter_local() {
    SourceCapabilities noParameters =
        TestCatalogs.fullSqlCapabilities().setSupportsParameters(false).build();
    RemoteQuery query =
        remoteQuery(
            noParameters,
            TestCatalogs.duckDbProfile(),
            "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > ?");

    assertThat(query.getQueryText()).doesNotContain("?");
    assertThat(query.getParametersCount()).isZero();
  }

  /** A pushed aggregate is a GROUP BY in the generated text, not something Chalk runs. */
  @Test
  void a_pushed_aggregate_becomes_a_group_by() {
    String sql =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT l_returnflag, SUM(l_quantity) FROM db.lineitem GROUP BY l_returnflag")
            .getQueryText();

    assertThat(sql).containsIgnoringCase("GROUP BY");
    assertThat(sql).containsIgnoringCase("SUM");
  }

  /** A same-source join is one query with a JOIN in it. */
  @Test
  void a_pushed_join_becomes_one_query() {
    String sql =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT o.o_orderkey, c.c_name FROM db.orders o"
                    + " JOIN db.customer c ON o.o_custkey = c.c_custkey"
                    + " WHERE c.c_mktsegment = 'BUILDING'")
            .getQueryText();

    assertThat(sql).containsIgnoringCase("JOIN");
    assertThat(sql).contains("\"orders\"");
    assertThat(sql).contains("\"customer\"");
  }

  /** The generated SQL is one line, so a golden file is a diff a person can read. */
  @Test
  void the_generated_sql_is_a_single_line() {
    String sql =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT l_returnflag, SUM(l_quantity) FROM db.lineitem"
                    + " WHERE l_orderkey > 10 GROUP BY l_returnflag")
            .getQueryText();

    assertThat(sql).doesNotContain("\n");
  }

  /**
   * The one-line normaliser must not touch what is inside a literal: collapsing whitespace there
   * would change which rows the predicate matches.
   */
  @Test
  void making_the_sql_one_line_leaves_string_literals_alone() {
    String sql =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT c_name FROM db.customer WHERE c_mktsegment = 'A  B'")
            .getQueryText();

    assertThat(sql).contains("'A  B'");
    assertThat(sql).doesNotContain("\n");
  }

  // ------------------------------------------------------------------ never a star (F35)

  /**
   * A full-width read names its columns. Calcite writes it as {@code SELECT *}, under which the
   * source answers with its own physical columns in its own order and the reader maps them by
   * position, so a schema that drifted after registration swaps two same-typed columns silently.
   */
  @Test
  void a_full_width_read_names_the_registered_columns_in_the_plans_order() {
    String sql =
        remoteQuery(TestCatalogs.duckDbProfile(), "SELECT * FROM db.customer").getQueryText();

    assertThat(sql).doesNotContain("*");
    assertThat(sql)
        .startsWith(
            "SELECT \"c_custkey\", \"c_name\", \"c_address\", \"c_nationkey\", \"c_phone\","
                + " \"c_acctbal\", \"c_mktsegment\", \"c_comment\" FROM \"customer\"");
  }

  /** A star over a sub-select takes that select's own names, which the plan already ordered. */
  @Test
  void a_star_over_a_sub_select_takes_its_names() {
    String sql =
        remoteQuery(
                TestCatalogs.duckDbProfile(),
                "SELECT c_custkey, c_name FROM db.customer WHERE c_mktsegment = 'BUILDING'")
            .getQueryText();

    assertThat(sql).doesNotContain("*");
    assertThat(sql)
        .isEqualTo(
            "SELECT \"c_custkey\", \"c_name\" FROM (SELECT \"c_custkey\", \"c_name\","
                + " \"c_mktsegment\" FROM \"customer\") AS \"t\""
                + " WHERE \"c_mktsegment\" = 'BUILDING'");
  }

  // ---------------------------------------- a bound that is a parameter, per dialect (D288)

  /**
   * The five spellings, pinned: whatever the dialect writes where the count goes, it writes a
   * {@code ?} there, and every one of these unparsers accepts a {@code SqlDynamicParam} in that
   * position. The tuned SQLite and DuckDB dialects spell it {@code LIMIT ?}; the tuned PostgreSQL
   * dialect and the ANSI rendering spell it {@code FETCH NEXT ? ROWS ONLY} — PostgreSQL has taken
   * that spelling since 8.4 and it is what Calcite's dialect writes; and the SQL Server product
   * {@code SourceDialects} resolves writes {@code TOP (?)}, at the <em>front</em> of the statement.
   */
  @Test
  void every_dialect_writes_a_placeholder_where_the_count_goes() {
    String bounded = "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 LIMIT ?";

    assertThat(inDialect(TestCatalogs.sqliteProfile(), bounded))
        .isEqualTo(
            "SELECT \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10 LIMIT ?");
    assertThat(inDialect(TestCatalogs.duckDbProfile(), bounded))
        .isEqualTo(
            "SELECT \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10 LIMIT ?");
    assertThat(inDialect(TestCatalogs.postgresProfile(), bounded))
        .isEqualTo(
            "SELECT \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10 FETCH NEXT ? ROWS ONLY");
    assertThat(inDialect(ansiProfile(), bounded))
        .isEqualTo(
            "SELECT \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10 FETCH NEXT ? ROWS ONLY");
    assertThat(inDialect(sqlServerProfile(), bounded))
        .isEqualTo(
            "SELECT TOP (?) \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10");
  }

  /** And where a dialect takes an offset, that placeholder is written beside it. */
  @Test
  void an_offset_placeholder_is_written_where_the_dialect_puts_one() {
    String both =
        "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 ORDER BY l_orderkey"
            + " OFFSET ? ROWS FETCH NEXT ? ROWS ONLY";

    assertThat(inDialect(ansiProfile(), both))
        .isEqualTo(
            "SELECT \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10 ORDER BY \"l_orderkey\""
                + " OFFSET ? ROWS FETCH NEXT ? ROWS ONLY");
    assertThat(inDialect(TestCatalogs.duckDbProfile(), both))
        .isEqualTo(
            "SELECT \"l_orderkey\" FROM (SELECT \"l_orderkey\" FROM \"lineitem\") AS \"t\""
                + " WHERE \"l_orderkey\" > 10 ORDER BY \"l_orderkey\" LIMIT ? OFFSET ?");
  }

  /**
   * F121: the SQL Server dialect writes {@code TOP (n)} and <b>nothing</b> for an offset, so it is
   * never handed one — the offset stays local and the query it is sent carries neither. Measured
   * rather than listed: {@link chalk.planner.plan.SourceDialects#rendersOffset} puts the question
   * to the dialect, so a dialect Calcite adds or changes is answered on its own behaviour.
   */
  @Test
  void a_dialect_that_writes_no_offset_is_sent_a_query_with_neither_bound() {
    String sql =
        inDialect(
            sqlServerProfile(),
            "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > 10 ORDER BY l_orderkey"
                + " OFFSET 2 ROWS FETCH NEXT 3 ROWS ONLY");

    assertThat(sql).doesNotContainIgnoringCase("TOP").doesNotContainIgnoringCase("OFFSET");
  }

  /**
   * {@code rendered_bounds} names positions among {@code parameters}, and {@code parameters} are
   * the text's placeholders in the order the text writes them. For {@code LIMIT ?} at the end of a
   * statement whose predicate also binds one, the bound is the <b>second</b> placeholder; for
   * {@code TOP (?)} it is the <b>first</b>, although its parameter is the one the statement
   * numbered last. That reversal is the whole reason the field names a position.
   */
  @Test
  void the_rendered_bound_is_named_by_its_position_in_the_text() {
    String statement = "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > ? LIMIT ?";

    RemoteQuery duck = remoteQuery(TestCatalogs.duckDbProfile(), statement);
    assertThat(duck.getQueryText()).endsWith("WHERE \"l_orderkey\" > ? LIMIT ?");
    assertThat(duck.getParametersCount()).isEqualTo(2);
    assertThat(duck.getRenderedBoundsList()).containsExactly(1);
    assertThat(duck.getParameters(0).getParam().getIndex()).isEqualTo(0);
    assertThat(duck.getParameters(1).getParam().getIndex()).isEqualTo(1);

    RemoteQuery sqlServer = remoteQuery(sqlServerProfile(), statement);
    assertThat(sqlServer.getQueryText()).startsWith("SELECT TOP (?) ");
    assertThat(sqlServer.getParametersCount()).isEqualTo(2);
    assertThat(sqlServer.getRenderedBoundsList()).containsExactly(0);
    // The bound first, the predicate's parameter second — the reverse of how they are numbered.
    assertThat(sqlServer.getParameters(0).getParam().getIndex()).isEqualTo(1);
    assertThat(sqlServer.getParameters(1).getParam().getIndex()).isEqualTo(0);
  }

  /** Both bounds of an {@code OFFSET … FETCH} are named, in the order the text writes them. */
  @Test
  void an_offset_and_a_fetch_are_both_named() {
    RemoteQuery query =
        remoteQuery(
            ansiCapabilities(),
            ansiProfile(),
            "SELECT l_orderkey FROM db.lineitem ORDER BY l_orderkey"
                + " OFFSET ? ROWS FETCH NEXT ? ROWS ONLY");

    assertThat(query.getParametersCount()).isEqualTo(2);
    assertThat(query.getRenderedBoundsList()).containsExactly(0, 1);
  }

  /** A query with no parameterised bound names none, and carries no bytes for the field. */
  @Test
  void a_literal_bound_names_no_rendered_position() {
    RemoteQuery query =
        remoteQuery(
            TestCatalogs.duckDbProfile(),
            "SELECT l_orderkey FROM db.lineitem WHERE l_orderkey > ? LIMIT 5");

    assertThat(query.getRenderedBoundsList()).isEmpty();
    assertThat(query.getParametersCount()).isEqualTo(1);
  }

  /** The pushed plan keeps the bound as the parameter it is, beside the text that renders it. */
  @Test
  void the_pushed_plan_carries_the_bound_as_a_parameter() {
    RemoteQuery query =
        remoteQuery(TestCatalogs.duckDbProfile(), "SELECT l_orderkey FROM db.lineitem LIMIT ?");

    chalk.ir.v1.Fetch fetch = onlyFetch(query.getPushedPlan());
    assertThat(fetch.hasCountParam()).isTrue();
    assertThat(fetch.getCountParam().getIndex()).isEqualTo(0);
    assertThat(fetch.hasCount()).isFalse();
  }

  /** A pushed {@code ORDER BY … LIMIT} records the order its limit keeps, as a local one does. */
  @Test
  void a_pushed_order_by_and_limit_records_its_order() {
    RemoteQuery ordered =
        remoteQuery(
            TestCatalogs.duckDbProfile(),
            "SELECT l_orderkey FROM db.lineitem ORDER BY l_orderkey LIMIT 5");
    RemoteQuery unordered =
        remoteQuery(TestCatalogs.duckDbProfile(), "SELECT l_orderkey FROM db.lineitem LIMIT 5");

    assertThat(onlyFetch(ordered.getPushedPlan()).getOrderCount()).isEqualTo(1);
    assertThat(onlyFetch(unordered.getPushedPlan()).getOrderCount()).isZero();
  }

  private static chalk.ir.v1.Fetch onlyFetch(Rel rel) {
    if (rel.getKindCase() == Rel.KindCase.FETCH) {
      return rel.getFetch();
    }
    for (Rel input : chalk.planner.IrNodes.inputs(rel)) {
      chalk.ir.v1.Fetch found = onlyFetch(input);
      if (found != null) {
        return found;
      }
    }
    return null;
  }

  /**
   * A copied bound is rendered in every branch's own text (D288 with D276): each partition renders
   * the same number when the execution starts, and the global top-N above them still decides the
   * answer.
   */
  @Test
  void a_copied_parameterised_bound_is_rendered_in_every_branch() {
    Pushed pushed =
        pushed(
            TestCatalogs.duckDbProfile(),
            "SELECT symbol, volume FROM db.bars WHERE volume > 1"
                + " UNION ALL SELECT symbol, volume FROM db.bars WHERE volume > 2"
                + " ORDER BY symbol LIMIT ?");

    assertThat(pushed.queries()).hasSize(2);
    for (RemoteQuery branch : pushed.queries()) {
      assertThat(branch.getQueryText()).endsWith("ORDER BY \"symbol\" LIMIT ?");
      assertThat(branch.getRenderedBoundsList()).containsExactly(0);
    }
  }

  private static DialectProfile ansiProfile() {
    return TestCatalogs.duckDbProfile().toBuilder().setDialect("ansi").build();
  }

  /** The SQL Server product {@code SourceDialects.parseProduct} resolves, over a tuned profile. */
  private static DialectProfile sqlServerProfile() {
    return TestCatalogs.duckDbProfile().toBuilder().setDialect("mssql").build();
  }

  /** MySQL's stock dialect, which Chalk has not tuned, over a tuned profile. */
  private static DialectProfile mysqlProfile() {
    return TestCatalogs.duckDbProfile().toBuilder().setDialect("mysql").build();
  }

  private static SourceCapabilities ansiCapabilities() {
    return TestCatalogs.fullSqlCapabilities().build();
  }

  /** Every shape the corpus can push, with no star left anywhere in any of them. */
  @Test
  void no_generated_query_of_any_shape_says_star() {
    List<String> statements =
        List.of(
            "SELECT * FROM db.customer",
            "SELECT * FROM db.customer WHERE c_custkey < 10",
            "SELECT c_name FROM db.customer WHERE c_mktsegment = 'BUILDING'",
            "SELECT l_returnflag, SUM(l_quantity) FROM db.lineitem GROUP BY l_returnflag",
            "SELECT o.o_orderkey, c.c_name FROM db.orders o"
                + " JOIN db.customer c ON o.o_custkey = c.c_custkey",
            "SELECT * FROM db.customer ORDER BY c_custkey LIMIT 5",
            "SELECT COUNT(*) FROM db.customer");

    for (String statement : statements) {
      String sql = remoteQuery(TestCatalogs.duckDbProfile(), statement).getQueryText();
      // COUNT(*) is a star inside a call, not a select list, and stays as it is.
      assertThat(sql.replace("COUNT(*)", "COUNT(x)")).as(statement).doesNotContain("*");
    }
  }

  /**
   * DuckDB works out an aggregate's argument for the rows its FILTER leaves out too, so an argument that
   * can raise is sent inside a CASE (F536). The others apply the filter first, and an argument that
   * cannot raise needs no guard anywhere.
   */
  @Test
  void an_argument_a_filter_guards_is_guarded_for_duckdb_too() {
    String sql = "SELECT SUM(CAST(symbol AS INTEGER)) FILTER (WHERE volume > 100) AS s FROM db.bars";

    assertThat(remoteQuery(TestCatalogs.duckDbProfile(), sql).getQueryText())
        .containsIgnoringWhitespaces(
            "SUM(CASE WHEN \"volume\" > 100 THEN CAST(\"symbol\" AS INTEGER) ELSE NULL END)"
                + " FILTER (WHERE \"volume\" > 100)");
    for (DialectProfile profile :
        List.of(TestCatalogs.postgresProfile(), TestCatalogs.sqliteProfile())) {
      assertThat(remoteQuery(profile, sql).getQueryText())
          .containsIgnoringWhitespaces(
              "SUM(CAST(\"symbol\" AS INTEGER)) FILTER (WHERE \"volume\" > 100)");
    }
    assertThat(
            remoteQuery(
                    TestCatalogs.duckDbProfile(),
                    "SELECT SUM(volume) FILTER (WHERE symbol = 'A') AS s FROM db.bars")
                .getQueryText())
        .contains("FILTER")
        .doesNotContain("CASE");
  }

  /** A host may say its source takes no CASE, and then it is sent none. */
  @Test
  void a_source_that_takes_no_case_is_sent_no_guard() {
    SourceCapabilities capabilities =
        TestCatalogs.fullSqlCapabilities().setSupportsCase(false).build();

    assertThat(
            remoteQuery(
                    capabilities,
                    TestCatalogs.duckDbProfile(),
                    "SELECT SUM(CAST(symbol AS INTEGER)) FILTER (WHERE volume > 100) AS s FROM db.bars")
                .getQueryText())
        .contains("FILTER")
        .doesNotContain("CASE");
  }
}
