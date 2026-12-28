package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.Column;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.Table;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.util.List;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * D434: BITAND, BITOR, BITXOR and BITNOT over whole numbers, sent to each database as the operator it has
 * for them, and worked out by ChalkQL for a database that has none or was not measured.
 */
class BitwiseFunctionsTest {

  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      value = {
        "postgresql ; (\"flags\" & 4)               ; (\"flags\" | 4)               ; (\"flags\" # 4)               ; (~ \"flags\")",
        "duckdb     ; (\"flags\" & 4)               ; (\"flags\" | 4)               ; XOR(\"flags\", 4)             ; (~ \"flags\")",
        "sqlite     ; (\"flags\" & 4)               ; (\"flags\" | 4)               ; none                          ; (~ \"flags\")",
        "mysql      ; CAST((\"flags\" & 4) AS SIGNED) ; CAST((\"flags\" | 4) AS SIGNED) ; CAST((\"flags\" ^ 4) AS SIGNED) ; CAST((~ \"flags\") AS SIGNED)",
        "oracle     ; BITAND(\"flags\", 4)          ; none                          ; none                          ; none",
        "mssql      ; none                          ; none                          ; none                          ; none",
        "ansi       ; none                          ; none                          ; none                          ; none",
      })
  void each_database_is_sent_its_own_spelling(String dialect, String and, String or, String xor, String not) {
    String[] calls = {"BITAND(flags, 4)", "BITOR(flags, 4)", "BITXOR(flags, 4)", "BITNOT(flags)"};
    String[] expected = {and, or, xor, not};
    for (int i = 0; i < calls.length; i++) {
      String filtered = sent(dialect, "SELECT id FROM db.users WHERE " + calls[i] + " = 5");
      String selected = sent(dialect, "SELECT " + calls[i] + " AS b FROM db.users");
      if (expected[i].equals("none")) {
        assertThat(filtered).as(calls[i]).doesNotContain("WHERE");
        assertThat(selected).as(calls[i]).doesNotContain("BIT").doesNotContain("4");
      } else {
        assertThat(filtered).contains("WHERE " + expected[i] + " = 5");
        assertThat(selected).contains(expected[i]);
      }
    }
  }

  /** MySQL binds {@code &} tighter than {@code |}, and nobody else does, so nothing is left to that. */
  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      value = {
        "BITAND(BITOR(flags, 1), 4) = 4   ; (('flags' | 1) & 4) = 4",
        "BITOR(flags, BITAND(id, 4)) = 4  ; ('flags' | ('id' & 4)) = 4",
        "BITAND(flags + 1, id * 2) = 4    ; (('flags' + 1) & ('id' * 2)) = 4",
        "BITAND(flags, 4) + 1 = 5         ; ('flags' & 4) + 1 = 5",
        "BITNOT(-flags) = 4               ; (~ (- 'flags')) = 4",
        "BITAND(flags, BITNOT(id)) = 4    ; ('flags' & (~ 'id')) = 4",
        "-BITNOT(flags) = 4               ; - (~ 'flags') = 4",
      })
  void a_call_and_what_is_inside_it_are_bracketed(String condition, String sql) {
    assertThat(sent("postgresql", "SELECT id FROM db.users WHERE " + condition)).contains(sql.replace('\'', '"'));
  }

  /** The wider of two types holds every bit of both, and a call beside a narrower one is widened first. */
  @ParameterizedTest
  @CsvSource({
    "small,small,TYPE_KIND_I16", "small,flags,TYPE_KIND_I32", "flags,small,TYPE_KIND_I32", "flags,big,TYPE_KIND_I64", "big,flags,TYPE_KIND_I64"
  })
  void two_types_answer_in_the_wider(String left, String right, TypeKind kind) {
    for (String function : new String[] {"BITAND", "BITOR", "BITXOR"}) {
      Plan plan = plan("ansi", "SELECT " + function + "(" + left + ", " + right + ") AS b FROM db.users");
      assertThat(plan.getOutputType().getFields(0).getType().getKind()).isEqualTo(kind);
    }
    assertThat(plan("ansi", "SELECT BITNOT(" + left + ") AS b FROM db.users").getOutputType().getFields(0).getType().getKind())
        .isEqualTo(plan("ansi", "SELECT " + left + " AS b FROM db.users").getOutputType().getFields(0).getType().getKind());
  }

  @ParameterizedTest
  @CsvSource(
      delimiter = ';',
      value = {
        "BITAND(6, 12)                                       ; 4",
        "BITOR(6, 12)                                        ; 14",
        "BITXOR(6, 12)                                       ; 10",
        "BITNOT(6)                                           ; -7",
        "BITAND(-7, 12)                                      ; 8",
        "BITXOR(BITOR(1, 4), BITAND(7, 3))                   ; 6",
        "BITAND(CAST(-1 AS BIGINT), 9223372036854775807)     ; 9223372036854775807",
        "BITNOT(9223372036854775807)                         ; -9223372036854775808",
        "BITOR(CAST(-32768 AS SMALLINT), CAST(5 AS SMALLINT)); -32763",
      })
  void constants_are_worked_out_when_the_statement_is_planned(String call, String value) {
    assertThat(sent("sqlite", "SELECT id FROM db.users WHERE big = " + call)).contains("\"big\" = " + value);
  }

  @ParameterizedTest
  @ValueSource(strings = {"BITAND(flags, ?) = 4", "BITAND(?, flags) = 4", "BITOR(flags, ?) = ?", "BITAND(flags, BITNOT(?)) = 4", "BITXOR(BITAND(flags, ?), 1) = 4"})
  void a_parameter_takes_the_type_beside_it(String condition) {
    assertThat(plan("sqlite", "SELECT id FROM db.users WHERE " + condition).getParameterTypesList())
        .isNotEmpty()
        .allSatisfy(type -> assertThat(type.getKind()).isEqualTo(TypeKind.TYPE_KIND_I32));
  }

  @ParameterizedTest
  @ValueSource(
      strings = {
        "BITAND(X'01', X'02')", "BITOR(X'01', X'02')", "BITXOR(X'01', X'02')", "BITNOT(X'01')", "BITAND(ratio, 4)", "BITNOT(ratio)",
        "BITAND(TRUE, FALSE)", "BITAND(price, 4)"
      })
  void what_is_not_a_whole_number_is_refused(String call) {
    assertThatThrownBy(() -> plan("sqlite", "SELECT " + call + " AS b FROM db.users"))
        .hasStackTraceContaining("Cannot apply 'BIT");
  }

  /** {@code 1 | 3 & 4} is 1 in MySQL and 0 elsewhere, so ChalkQL has the functions and not the operators. */
  @ParameterizedTest
  @ValueSource(strings = {"flags & 4", "flags ^ 4"})
  void the_operators_are_refused_naming_the_functions(String call) {
    assertThatThrownBy(() -> plan("sqlite", "SELECT " + call + " AS b FROM db.users"))
        .hasStackTraceContaining("BITAND(a, b)");
  }

  private static String sent(String dialect, String sql) {
    return IrNodes.of(plan(dialect, sql), Rel.KindCase.REMOTE_QUERY).get(0).getRemoteQuery().getQueryText();
  }

  private static Plan plan(String dialect, String sql) {
    DialectProfile profile =
        switch (dialect) {
          case "sqlite" -> TestCatalogs.sqliteProfile();
          case "duckdb" -> TestCatalogs.duckDbProfile();
          case "oracle" -> TestCatalogs.oracleProfile(23);
          default -> TestCatalogs.postgresProfile().toBuilder().setDialect(dialect).build();
        };
    var capabilities =
        TestCatalogs.fullSqlCapabilities()
            .addPushableFunctions(FunctionId.FUNCTION_ID_NEGATE)
            .addPushableFunctions(FunctionId.FUNCTION_ID_BIT_AND)
            .addPushableFunctions(FunctionId.FUNCTION_ID_BIT_OR)
            .addPushableFunctions(FunctionId.FUNCTION_ID_BIT_XOR)
            .addPushableFunctions(FunctionId.FUNCTION_ID_BIT_NOT)
            .build();
    var catalog = TestCatalogs.withRemote("db", capabilities, profile).toBuilder();
    catalog.getSchemasBuilderList().stream()
        .filter(schema -> schema.getName().equals("db"))
        .forEach(schema -> schema.clearFunctions().addTables(users()));

    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            new CatalogRegistry().register(catalog.build()),
            PushdownPolicy.full(),
            SqlConfigs.DEFAULT_CONFORMANCE,
            SqlConfigs.libraries(List.of()))) {
      var result = pipeline.plan(sql, true);
      return new chalk.planner.ir.RelToIr(
              new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
              result.physical().getCluster().getRexBuilder(),
              org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
              chalk.planner.ir.IrVersionGate.current())
          .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static Table users() {
    return Table.newBuilder()
        .setName("users")
        .setRowCount(1_000)
        .addColumns(Column.newBuilder().setName("id").setType(TestCatalogs.type(TypeKind.TYPE_KIND_I32)))
        .addColumns(Column.newBuilder().setName("small").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_I16)))
        .addColumns(Column.newBuilder().setName("flags").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_I32)))
        .addColumns(Column.newBuilder().setName("big").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_I64)))
        .addColumns(Column.newBuilder().setName("ratio").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_FP64)))
        .addColumns(Column.newBuilder().setName("price").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_DECIMAL).toBuilder().setPrecision(10).setScale(2)))
        .addColumns(Column.newBuilder().setName("name").setType(TestCatalogs.nullable(TypeKind.TYPE_KIND_STRING)))
        .build();
  }
}
