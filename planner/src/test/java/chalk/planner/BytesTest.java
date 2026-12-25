package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.Column;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.Table;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.util.List;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * D417: a byte literal is sent in the form the source's database reads as those bytes, a function over
 * bytes goes to a database that counts them as Chalk does, and bytes are never read as text.
 */
class BytesTest {

  @ParameterizedTest
  @CsvSource(
      delimiter = '|',
      quoteCharacter = '~',
      value = {
        "sqlite     | X'ABCD01'",
        "mysql      | X'ABCD01'",
        "ansi       | X'ABCD01'",
        "duckdb     | CAST('\\xAB\\xCD\\x01' AS BLOB)",
        "postgresql | CAST('\\xABCD01' AS BYTEA)",
        "oracle     | HEXTORAW('ABCD01')",
        "mssql      | 0xABCD01",
      })
  void a_literal_is_written_as_its_database_reads_it(String dialect, String literal) {
    assertThat(sent(dialect, "SELECT id FROM db.codes WHERE code = X'ABCD01'")).contains(literal);
    assertThat(sent(dialect, "SELECT id FROM db.codes WHERE code IN (X'ABCD01', X'02')")).contains(literal);
  }

  @ParameterizedTest
  @CsvSource(
      delimiter = '|',
      quoteCharacter = '~',
      value = {"duckdb | CAST('' AS BLOB)", "postgresql | CAST('\\x' AS BYTEA)", "sqlite | X''", "mssql | 0x"})
  void a_literal_of_no_bytes_is_too(String dialect, String literal) {
    assertThat(sent(dialect, "SELECT id FROM db.codes WHERE code = X''")).contains(literal);
  }

  /** Oracle reads {@code HEXTORAW('')} as NULL, and {@code code <> NULL} keeps no row. */
  @ParameterizedTest
  @ValueSource(strings = {"code <> X''", "code = X''", "code > X''", "code IN (X'', X'01')", "code NOT IN (X'', X'01')"})
  void no_bytes_are_not_sent_to_oracle(String condition) {
    assertThat(sent("oracle", "SELECT id FROM db.codes WHERE " + condition)).doesNotContain("HEXTORAW('')").doesNotContain("WHERE");
    assertThat(sent("sqlite", "SELECT id FROM db.codes WHERE " + condition)).contains("WHERE").contains("X''");
  }

  /** Not every database has each function over bytes; what one lacks or answers otherwise stays here. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      value = {
        "OCTET_LENGTH(code) = 3         ; postgresql mysql duckdb sqlite",
        "LENGTH(code) = 3               ; postgresql mysql duckdb sqlite",
        "code || X'01' = X'02'          ; postgresql mysql duckdb",
        "POSITION(X'01' IN code) = 1    ; postgresql mysql sqlite",
        "SUBSTRING(code FROM 2) = X'01' ; postgresql mysql",
        "LEFT(code, 2) = X'0102'        ; postgresql mysql",
        "RIGHT(code, 2) = X'0102'       ; none",
      })
  void a_function_goes_where_it_was_measured(String condition, String dialects) {
    for (String dialect : new String[] {"postgresql", "mysql", "duckdb", "sqlite", "oracle", "ansi"}) {
      String sql = sent(dialect, "SELECT id FROM db.codes WHERE " + condition);
      assertThat(sql.contains("WHERE")).as(dialect + ": " + sql).isEqualTo(dialects.contains(dialect));
    }
  }

  @Test
  void a_length_is_spelled_as_each_database_counts_bytes() {
    String sql = "SELECT id FROM db.codes WHERE LENGTH(code) = 3";

    assertThat(sent("sqlite", sql)).contains("LENGTH(\"code\") = 3").doesNotContain("OCTET_LENGTH");
    assertThat(sent("postgresql", sql)).contains("OCTET_LENGTH(\"code\") = 3");
  }

  /** PostgreSQL 16 has no {@code MIN} of a {@code BYTEA}. */
  @Test
  void an_extremum_of_bytes_is_not_sent_to_postgresql() {
    assertThat(sent("postgresql", "SELECT MIN(code) FROM db.codes")).doesNotContain("MIN(");
    assertThat(sent("duckdb", "SELECT MIN(code) FROM db.codes")).contains("MIN(");
  }

  /** PostgreSQL's and DuckDB's {@code CONCAT} of bytes is a text; their {@code ||} is not. */
  @Test
  void a_named_concat_of_bytes_is_not_sent() {
    for (String dialect : new String[] {"postgresql", "duckdb", "sqlite"}) {
      assertThat(sent(dialect, "SELECT CONCAT(code, X'01') FROM db.codes", "MYSQL")).as(dialect).doesNotContain("CONCAT");
    }
  }

  @ParameterizedTest
  @ValueSource(
      strings = {
        "CHAR_LENGTH(code) = 3", "UPPER(code) = 'A'", "code = 'abc'", "'abc' <> code", "code IN ('abc')",
        "code = name", "code LIKE 'a%'", "code BETWEEN 'a' AND 'b'", "name || code = 'a'"
      })
  void bytes_are_not_compared_with_or_read_as_text(String condition) {
    assertThatThrownBy(() -> sent("sqlite", "SELECT id FROM db.codes WHERE " + condition))
        .hasStackTraceContaining("CalciteContextException");
  }

  @ParameterizedTest
  @ValueSource(strings = {"REPLACE(code, X'01', X'02')", "LTRIM(code)", "RTRIM(code)"})
  void a_function_over_text_alone_refuses_bytes_by_name(String call) {
    assertThatThrownBy(() -> sent("sqlite", "SELECT " + call + " FROM db.codes"))
        .hasStackTraceContaining("over a binary value");
  }

  /** The texts databases give the same bytes all differ, so none is asked for one: ChalkQL reads the UTF-8. */
  @ParameterizedTest
  @ValueSource(strings = {"CAST(code AS VARCHAR)", "CAST(code AS VARCHAR(2))", "CAST(code AS TEXT)", "OCTET_LENGTH(name)"})
  void a_cast_between_bytes_and_text_is_not_sent(String cast) {
    for (String dialect : new String[] {"postgresql", "mysql", "duckdb", "sqlite", "oracle", "mssql"}) {
      assertThat(sent(dialect, "SELECT " + cast + " AS t FROM db.codes")).as(dialect).doesNotContain("CAST").doesNotContain("LENGTH");
    }
  }

  @Test
  void a_cast_of_text_to_bytes_is_not_sent() {
    for (String dialect : new String[] {"postgresql", "mysql", "duckdb", "sqlite"}) {
      assertThat(sent(dialect, "SELECT id FROM db.codes WHERE CAST(name AS VARBINARY) = X'01'")).as(dialect).doesNotContain("WHERE");
    }
  }

  @ParameterizedTest
  @CsvSource({"sqlite,BLOB", "duckdb,BLOB", "postgresql,BYTEA", "mysql,BINARY", "oracle,RAW(2000)", "mssql,VARBINARY(MAX)"})
  void a_null_of_bytes_has_its_databases_type(String dialect, String type) {
    assertThat(sent(dialect, "SELECT CAST(NULL AS VARBINARY(2)) AS n FROM db.codes")).contains("CAST(NULL AS " + type + ")");
  }

  /** {@code BLOB} is ChalkQL's own name for bytes of any length, and no database is sent a length for it. */
  @ParameterizedTest
  @CsvSource({"sqlite,BLOB", "duckdb,BLOB", "postgresql,BYTEA", "mysql,BINARY", "mssql,VARBINARY(MAX)"})
  void blob_is_sent_as_each_databases_own_type(String dialect, String type) {
    assertThat(sent(dialect, "SELECT CAST(NULL AS BLOB) AS n FROM db.codes")).contains("CAST(NULL AS " + type + ")");
    assertThat(sent(dialect, "SELECT id FROM db.codes WHERE CAST(code AS BLOB) = X'01'")).containsPattern("WHERE .code.|WHERE \\[code\\]|WHERE CAST\\(.code. AS " + type.replaceAll("[()]", "\\\\$0"));
  }

  /** A RAW has a length or none is written: a cast would refuse or cut a longer value. */
  @Test
  void oracle_is_sent_no_cast_of_bytes() {
    assertThat(sent("oracle", "SELECT id FROM db.codes WHERE CAST(code AS BLOB) = X'01'")).contains("\"code\" = (HEXTORAW('01'))").doesNotContain("CAST");
    assertThat(sent("oracle", "SELECT COALESCE(code, X'FF') AS c FROM db.codes")).doesNotContain("RAW(2000)");
  }

  /** What ChalkQL has not measured, it works out itself, unless the host says the database agrees. */
  @ParameterizedTest
  @ValueSource(strings = {"OCTET_LENGTH(code) = 3", "code || X'01' = X'02'", "POSITION(X'01' IN code) = 1", "SUBSTRING(code FROM 2 FOR 1) = X'01'", "LEFT(code, 2) = X'0102'"})
  void a_function_goes_to_an_unmeasured_database_where_the_host_says_so(String condition) {
    String sql = "SELECT id FROM db.codes WHERE " + condition;
    for (String dialect : new String[] {"ansi", "mssql"}) {
      assertThat(sent(dialect, sql)).as(dialect).doesNotContain("WHERE");
      assertThat(sent(dialect + "+", sql)).as(dialect).contains("WHERE");
    }
  }

  @Test
  void an_extremum_of_bytes_goes_to_an_unmeasured_database_where_the_host_says_so() {
    assertThat(sent("ansi", "SELECT MAX(code) FROM db.codes")).doesNotContain("MAX(");
    assertThat(sent("ansi+", "SELECT MAX(code) FROM db.codes")).contains("MAX(");
  }

  /** The claim would change nothing where ChalkQL has measured, so it is refused and not ignored. */
  @ParameterizedTest
  @ValueSource(strings = {"postgresql", "mysql", "duckdb", "sqlite", "oracle"})
  void the_hosts_word_is_refused_of_a_measured_database(String dialect) {
    assertThatThrownBy(() -> sent(dialect + "+", "SELECT id FROM db.codes"))
        .hasStackTraceContaining("binary_functions_count_bytes")
        .hasStackTraceContaining("which ChalkQL has measured");
  }

  private static String sent(String dialect, String sql, String... libraries) {
    boolean claimed = dialect.endsWith("+");
    dialect = claimed ? dialect.substring(0, dialect.length() - 1) : dialect;
    DialectProfile profile =
        switch (dialect) {
          case "sqlite" -> TestCatalogs.sqliteProfile();
          case "duckdb" -> TestCatalogs.duckDbProfile();
          case "oracle" -> TestCatalogs.oracleProfile(23);
          default -> TestCatalogs.postgresProfile().toBuilder().setDialect(dialect).build();
        };
    profile = profile.toBuilder().setBinaryFunctionsCountBytes(claimed).build();
    var capabilities =
        TestCatalogs.fullSqlCapabilities()
            .addPushableFunctions(FunctionId.FUNCTION_ID_OCTET_LENGTH)
            .addPushableFunctions(FunctionId.FUNCTION_ID_CONCAT)
            .addPushableFunctions(FunctionId.FUNCTION_ID_SUBSTRING)
            .addPushableFunctions(FunctionId.FUNCTION_ID_POSITION)
            .build();
    var catalog = TestCatalogs.withRemote("db", capabilities, profile).toBuilder();
    catalog.getSchemasBuilderList().stream()
        .filter(schema -> schema.getName().equals("db"))
        .forEach(schema -> schema.clearFunctions().addTables(codes()));

    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            new CatalogRegistry().register(catalog.build()),
            PushdownPolicy.full(),
            SqlConfigs.DEFAULT_CONFORMANCE,
            SqlConfigs.libraries(List.of(libraries)))) {
      var result = pipeline.plan(sql, true);
      var ir =
          new chalk.planner.ir.RelToIr(
                  new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  chalk.planner.ir.IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      return IrNodes.of(ir, chalk.ir.v1.Rel.KindCase.REMOTE_QUERY).get(0).getRemoteQuery().getQueryText();
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static Table codes() {
    return Table.newBuilder()
        .setName("codes")
        .setRowCount(1_000)
        .addColumns(Column.newBuilder().setName("id").setType(TestCatalogs.type(TypeKind.TYPE_KIND_I32)))
        .addColumns(Column.newBuilder().setName("name").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_STRING)))
        .addColumns(Column.newBuilder().setName("code").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_BINARY)))
        .build();
  }
}
