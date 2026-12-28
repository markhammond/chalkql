package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.Rel;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.ChalkRexExecutor;
import chalk.planner.plan.OracleMonths;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import chalk.planner.types.ChalkTypeSystem;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.fun.SqlLibrary;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.util.DateString;
import org.junit.jupiter.api.Test;

/**
 * F509: months in Oracle. A date plus an interval of months is sent in a form that has no ORA-01839, and
 * {@code ADD_MONTHS} with Oracle's library named is Oracle's, which keeps a month's last day the last.
 */
class OracleMonthsTest {
  private static final DialectProfile ORACLE = TestCatalogs.oracleProfile(23);

  /** Oracle keeps the nine digits {@code ts} has, and is sent no cast to fewer. */
  private static final String TS = "ts";

  private static final String DAY = "CAST(ts AS DATE)";

  @Test
  void a_date_is_moved_by_add_months_less_the_days_it_goes_past() {
    String day = "CAST(? AS DATE)";

    assertThat(sent(ORACLE, "SELECT symbol FROM db.bars WHERE ts > " + day + " + trade_count * INTERVAL '1' MONTH"))
        .contains("ADD_MONTHS(")
        .contains("GREATEST(EXTRACT(DAY FROM ADD_MONTHS(")
        .doesNotContain("NUMTODSINTERVAL")
        .doesNotContain("INTERVAL '");
  }

  /** {@code ADD_MONTHS} has no parts of a second, so a timestamp is moved by the days between two dates. */
  @Test
  void a_timestamp_is_moved_by_whole_days() {
    assertThat(sent(ORACLE, where(TS + " + INTERVAL '1' MONTH")))
        .contains("+ NUMTODSINTERVAL(ADD_MONTHS(TRUNC(")
        .contains(", 'DAY')")
        .doesNotContain("INTERVAL '");
  }

  /** The count is written, so an interval's unit is no matter: PostgreSQL has no quarter, and Oracle none. */
  @Test
  void each_unit_is_written_as_its_months() {
    for (var each :
        java.util.Map.of(
                "+ INTERVAL '3' QUARTER", ", 9)",
                "- INTERVAL '3' QUARTER", ", -9)",
                "+ INTERVAL '1-2' YEAR TO MONTH", ", 14)",
                "- INTERVAL -'2' YEAR", ", 24)",
                "+ trade_count * INTERVAL '1' MONTH", ", \"trade_count\")",
                "- trade_count * INTERVAL '1' YEAR", ", \"trade_count\" * -12)",
                "+ CAST(? AS INTERVAL MONTH)", ", ?)",
                "- CAST(? AS INTERVAL MONTH)", ", ? * -1)")
            .entrySet()) {
      assertThat(sent(ORACLE, where(TS + " " + each.getKey()))).as(each.getKey()).contains(each.getValue());
    }
    assertThat(sent(ORACLE, where("TIMESTAMPADD(QUARTER, trade_count, " + TS + ")"))).contains("* 3)");
  }

  /** Each writes what it moves several times over, so a third around two is ChalkQL's to add. */
  @Test
  void sums_of_sums_are_sent_two_deep() {
    String twice = "(" + TS + " + trade_count * INTERVAL '1' MONTH) + INTERVAL '1' MONTH";

    assertThat(sent(ORACLE, where(twice))).contains("ADD_MONTHS");
    assertThat(sent(ORACLE, where("(" + twice + ") + trade_count * INTERVAL '1' YEAR"))).doesNotContain("ADD_MONTHS");
  }

  /** Oracle would read its session's time zone, so ChalkQL moves an instant. */
  @Test
  void an_instant_is_moved_here() {
    assertThat(sent(ORACLE, where("CAST(ts AS TIMESTAMP(9) WITH LOCAL TIME ZONE) + INTERVAL '1' MONTH")))
        .doesNotContain("ADD_MONTHS");
  }

  @Test
  void oracle_is_sent_its_own_add_months_as_written() {
    String own = sent(ORACLE, where("ADD_MONTHS(" + TS + ", 1)"), SqlLibrary.ORACLE);

    assertThat(own).contains("ADD_MONTHS(").doesNotContain("GREATEST").doesNotContain("TRUNC(").doesNotContain("CASE");
    assertThat(sent(ORACLE, where("ADD_MONTHS(" + TS + ", trade_count)"), SqlLibrary.ORACLE))
        .contains(", \"trade_count\")");
    assertThat(sent(ORACLE, where("ADD_MONTHS(" + TS + ", ?)"), SqlLibrary.ORACLE)).contains(", ?)");
  }

  /** Any other database is sent what it stands for, or nothing where it has no intervals. */
  @Test
  void another_database_is_sent_the_sums_it_stands_for() {
    String sql = where("ADD_MONTHS(CAST(ts AS TIMESTAMP(6)), 2)");

    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(sent(profile, sql, SqlLibrary.ORACLE))
          .as(profile.getDialect())
          .contains("CASE WHEN EXTRACT(DAY FROM ")
          .contains("INTERVAL '31' DAY")
          .contains("INTERVAL '1' MONTH")
          .contains("INTERVAL '2' MONTH")
          .doesNotContain("ADD_MONTHS");
    }
    assertThat(sent(TestCatalogs.sqliteProfile(), sql, SqlLibrary.ORACLE))
        .doesNotContain("ADD_MONTHS")
        .doesNotContain("CASE");
  }

  /** Spark's keeps the day of the month, as {@code + INTERVAL} does. With both named it is Oracle's. */
  @Test
  void the_library_says_whose_it_is() {
    String sql = "SELECT ADD_MONTHS(DATE '2026-02-28', 1) FROM db.bars";

    assertThat(plan(sql, SqlLibrary.ORACLE)).contains("2026-03-31");
    assertThat(plan(sql, SqlLibrary.SPARK)).contains("2026-03-28");
    assertThat(plan(sql, SqlLibrary.SPARK, SqlLibrary.ORACLE)).contains("2026-03-31");
    assertThatThrownBy(() -> plan(sql)).rootCause().hasMessageContaining("ADD_MONTHS");
  }

  /** Oracle's {@code DATE} has a time to the second, and a time zone's clock is read in UTC. */
  @Test
  void its_type_is_a_date_or_a_timestamp_to_the_second() {
    String sql =
        "SELECT ADD_MONTHS(" + DAY + ", 1) AS d, ADD_MONTHS(" + TS + ", 1) AS t,"
            + " ADD_MONTHS(CAST(ts AS TIMESTAMP(9) WITH LOCAL TIME ZONE), 1) AS z FROM db.bars";

    assertThat(plan(sql, SqlLibrary.ORACLE)).isNotEmpty();
    assertThat(types(sql)).isEqualTo("DATE,TIMESTAMP(0),TIMESTAMP(0)");
    assertThatThrownBy(() -> plan("SELECT ADD_MONTHS(TIME '10:00:00', 1) FROM db.bars", SqlLibrary.ORACLE))
        .rootCause()
        .hasMessageContaining("ADD_MONTHS");
  }

  /**
   * The optimiser marks a value as never NULL where it stands under a {@code COALESCE}, and a filter may
   * then put a NULL in its place. A month added to one is NULL, not a month after 1 January 1970.
   */
  @Test
  void a_month_and_a_constant_null_is_null() {
    RexBuilder rex = new RexBuilder(new JavaTypeFactoryImpl(ChalkTypeSystem.INSTANCE));
    RelDataType date = rex.getTypeFactory().createSqlType(SqlTypeName.DATE);
    RelDataType integer = rex.getTypeFactory().createSqlType(SqlTypeName.INTEGER);
    RexNode noDate = rex.makeAbstractCast(date, rex.makeNullLiteral(date), false);
    RexNode noCount = rex.makeAbstractCast(integer, rex.makeNullLiteral(integer), false);
    RexNode day = rex.makeDateLiteral(new DateString("2026-01-31"));
    RexNode one = rex.makeExactLiteral(BigDecimal.ONE, integer);
    RexNode month =
        rex.makeIntervalLiteral(
            BigDecimal.ONE, new SqlIntervalQualifier(TimeUnit.MONTH, null, SqlParserPos.ZERO));

    for (RexNode sum :
        List.of(
            rex.makeCall(date, SqlStdOperatorTable.DATETIME_PLUS, List.of(noDate, month)),
            rex.makeCall(date, SqlStdOperatorTable.MINUS_DATE, List.of(noDate, month)),
            rex.makeCall(
                date,
                SqlStdOperatorTable.DATETIME_PLUS,
                List.of(day, rex.makeCall(month.getType(), SqlStdOperatorTable.MULTIPLY, List.of(noCount, month)))),
            rex.makeCall(date, OracleMonths.ADD_MONTHS, List.of(noDate, one)),
            rex.makeCall(date, OracleMonths.ADD_MONTHS, List.of(day, noCount)))) {
      for (RexNode expression : List.of(sum, rex.makeCall(SqlStdOperatorTable.LESS_THAN, sum, day))) {
        List<RexNode> values = new ArrayList<>();
        new ChalkRexExecutor(RexUtil.EXECUTOR).reduce(rex, List.of(expression), values);

        assertThat(values).hasSize(1);
        assertThat(RexUtil.isNullLiteral(values.get(0), true)).as("%s is %s", expression, values.get(0)).isTrue();
        assertThat(values.get(0).getType()).isEqualTo(expression.getType());
      }
    }
  }

  // ---- the scaffolding ----

  private static String where(String moved) {
    return "SELECT symbol FROM db.bars WHERE " + moved + " >= ?";
  }

  private static String sent(DialectProfile profile, String sql, SqlLibrary... libraries) {
    return planned(
        profile,
        sql,
        (pipeline, result) -> {
          Rel root =
              new RelToIr(
                      new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
                      result.physical().getCluster().getRexBuilder(),
                      org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                      IrVersionGate.current())
                  .toPlan(result.physical(), result.parameterRowType(), "test", 1L)
                  .getRoot();
          List<String> found = new ArrayList<>();
          collect(root, found);
          assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
          return found.get(0);
        },
        libraries);
  }

  private static String plan(String sql, SqlLibrary... libraries) {
    return planned(
        TestCatalogs.sqliteProfile(), sql, (pipeline, result) -> result.physicalPlanText(), libraries);
  }

  private static String types(String sql) {
    return planned(
        TestCatalogs.sqliteProfile(),
        sql,
        (pipeline, result) ->
            String.join(
                ",",
                result.physical().getRowType().getFieldList().stream()
                    .map(field -> field.getType().toString())
                    .toList()),
        SqlLibrary.ORACLE);
  }

  private interface Reading {
    String of(PlannerPipeline pipeline, PlannerPipeline.Result result);
  }

  private static String planned(DialectProfile profile, String sql, Reading reading, SqlLibrary... libraries) {
    // The test catalog declares functions some libraries have too.
    CatalogContext.Builder builder =
        TestCatalogs.withRemote(
                "db",
                TestCatalogs.fullSqlCapabilities()
                    .addPushableFunctions(chalk.ir.v1.FunctionId.FUNCTION_ID_EXTRACT)
                    .build(),
                profile)
            .toBuilder();
    for (int i = 0; i < builder.getSchemasCount(); i++) {
      builder.setSchemas(i, builder.getSchemas(i).toBuilder().clearFunctions());
    }
    RegisteredCatalog catalog = new CatalogRegistry().register(builder.build());
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            catalog, PushdownPolicy.full(), SqlConfigs.DEFAULT_CONFORMANCE, List.of(libraries))) {
      return reading.of(pipeline, pipeline.plan(sql, true));
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static void collect(Rel rel, List<String> into) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      into.add(rel.getRemoteQuery().getQueryText());
      return;
    }
    for (Rel input : IrNodes.inputs(rel)) {
      collect(input, into);
    }
  }
}
