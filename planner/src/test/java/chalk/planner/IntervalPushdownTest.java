package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SourceDialects;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeFactoryImpl;
import org.junit.jupiter.api.Test;

/**
 * F238: interval arithmetic is sent only to a source whose dialect has an interval type. SQLite has
 * none, and {@code ts + INTERVAL '6' HOUR} sent there was a syntax error wherever the timestamps'
 * precision let the comparison be pushed; it now stays with Chalk, and DuckDB and PostgreSQL are
 * sent it as before.
 *
 * <p>Planned against {@code bars} in a remote schema {@code db} of each dialect.
 */
class IntervalPushdownTest {

  /**
   * At a precision every dialect here can hold, the comparison goes to DuckDB and PostgreSQL as
   * written, and never to SQLite, which has no interval and stays with Chalk evaluating it.
   */
  @Test
  void interval_arithmetic_is_sent_only_where_the_dialect_has_intervals() {
    String sql = "SELECT symbol FROM db.bars WHERE CAST(ts AS TIMESTAMP(0)) + INTERVAL '6' HOUR >= ?";

    assertThat(remoteSql(TestCatalogs.sqliteProfile(), sql)).doesNotContain("INTERVAL");
    assertThat(remoteSql(TestCatalogs.duckDbProfile(), sql)).contains("INTERVAL '6' HOUR");
    assertThat(remoteSql(TestCatalogs.postgresProfile(), sql)).contains("INTERVAL '6' HOUR");
  }

  /**
   * Months are sent as days are, and beside a timestamp with a time zone in UTC: a database moves that
   * one in its session's time zone, where the month and its last day can be others.
   */
  @Test
  void months_and_days_are_added_to_a_timestamp_with_a_time_zone_in_utc() {
    for (String unit : List.of("DAY", "MONTH", "YEAR")) {
      String sql =
          "SELECT symbol FROM db.bars WHERE CAST(ts AS TIMESTAMP(6)) + INTERVAL '1' " + unit + " >= ?";
      String zoned =
          "SELECT symbol FROM db.bars"
              + " WHERE CAST(CAST(ts AS TIMESTAMP(6)) AS TIMESTAMP(6) WITH LOCAL TIME ZONE) + INTERVAL '1' "
              + unit
              + " >= ?";

      assertThat(remoteSql(TestCatalogs.sqliteProfile(), sql)).doesNotContain("INTERVAL");
      assertThat(remoteSql(TestCatalogs.sqliteProfile(), zoned)).doesNotContain("INTERVAL");
      for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
        assertThat(remoteSql(profile, sql))
            .contains("INTERVAL '1' " + unit)
            .doesNotContain("TIME ZONE");
        assertThat(remoteSql(profile, zoned)).contains(" + INTERVAL '1' " + unit + ") AT TIME ZONE 'UTC')");
      }
    }
  }

  /**
   * F429: the unit written is the one the text counts, with the sign inside the text and in one field,
   * which is what DuckDB and PostgreSQL both read. Calcite writes three quarters as {@code '9' QUARTER}.
   */
  @Test
  void an_interval_is_written_in_the_unit_it_counts() {
    java.util.Map<String, String> written =
        java.util.Map.of(
            "INTERVAL '3' QUARTER", "INTERVAL '9' MONTH",
            "INTERVAL '2' WEEK", "INTERVAL '14' DAY",
            "INTERVAL -'1' DAY", "INTERVAL '-1' DAY",
            "INTERVAL '1-2' YEAR TO MONTH", "INTERVAL '14' MONTH",
            "INTERVAL -'1-2' YEAR TO MONTH", "INTERVAL '-14' MONTH",
            "INTERVAL '1 02' DAY TO HOUR", "INTERVAL '93600' SECOND",
            "INTERVAL '1 02:03:04.5' DAY TO SECOND", "INTERVAL '93784.5",
            "INTERVAL '100' DAY(3)", "INTERVAL '100' DAY");
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      written.forEach(
          (interval, sent) ->
              assertThat(remoteSql(profile, moved(interval)))
                  .as(profile.getDialect() + ": " + interval)
                  .contains(sent));
    }
  }

  /** MySQL has quarters and weeks too, and would add nine of them for three: ChalkQL adds those. */
  @Test
  void a_unit_the_text_does_not_count_is_not_sent_to_another_database() {
    DialectProfile mysql = TestCatalogs.postgresProfile().toBuilder().setDialect("mysql").build();

    assertThat(remoteSql(mysql, moved("INTERVAL '3' QUARTER"))).doesNotContain("INTERVAL");
    assertThat(remoteSql(mysql, moved("INTERVAL '2' WEEK"))).doesNotContain("INTERVAL");
    assertThat(remoteSql(mysql, moved("INTERVAL '3' MONTH"))).contains("INTERVAL '3' MONTH");
  }

  /** Calcite divides an interval of microseconds by an operator no database reads. */
  @Test
  void microseconds_a_row_counts_are_added_by_chalkql() {
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(
              remoteSql(
                  profile,
                  "SELECT TIMESTAMPADD(MICROSECOND, trade_count, CAST(ts AS TIMESTAMP(6))) FROM db.bars"))
          .doesNotContain("INTERVAL");
    }
  }

  /**
   * A count of months is bound as a number, which beside a date a database takes for days, so it is
   * written as so many months (F501). PostgreSQL and DuckDB have to be told what either parameter is.
   */
  @Test
  void an_interval_parameter_is_written_as_the_interval_it_is() {
    String months = moved("CAST(? AS INTERVAL MONTH)");
    String days = moved("CAST(? AS INTERVAL DAY TO SECOND)");

    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(remoteSql(profile, months)).contains("+ CAST(? AS INTEGER) * INTERVAL '1' MONTH");
      assertThat(remoteSql(profile, days)).contains("+ CAST(? AS INTERVAL)");
    }
    // Oracle is sent a count, not an interval (F509).
    assertThat(remoteSql(named("oracle"), months)).contains("ADD_MONTHS(").contains(", ?)").doesNotContain("INTERVAL '");
  }

  /** What an interval moves is told its type too: a NULL reaches DuckDB without one. */
  @Test
  void a_timestamp_parameter_an_interval_moves_is_cast() {
    String sql = "SELECT symbol FROM db.bars WHERE CAST(ts AS TIMESTAMP(6)) >= ? - INTERVAL '1' DAY";

    for (DialectProfile profile :
        List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile(), named("oracle"))) {
      assertThat(remoteSql(profile, sql)).contains("CAST(? AS TIMESTAMP(6)) - INTERVAL '1' DAY");
    }
  }

  /**
   * F520: a TIMESTAMP(0) is what Oracle's DATE is discovered as. The bound moved by an interval is sent
   * as a DATE, or Oracle converts the column to compare and does not use its index.
   */
  @Test
  void a_moved_timestamp_to_the_second_is_a_date_to_oracle() {
    String days = "SELECT symbol FROM db.bars WHERE ts >= ? - INTERVAL '1' DAY";
    String months = "SELECT symbol FROM db.bars WHERE ts >= ? - INTERVAL '1' MONTH";

    assertThat(remoteSql(toTheSecond(named("oracle")), days)).contains("CAST(? AS DATE) - INTERVAL '1' DAY");
    assertThat(remoteSql(toTheSecond(named("oracle")), months))
        .contains("ADD_MONTHS(CAST(? AS DATE), ")
        .doesNotContain("NUMTODSINTERVAL");
    assertThat(remoteSql(toTheSecond(TestCatalogs.postgresProfile()), days)).contains("CAST(? AS TIMESTAMP(0)) - INTERVAL '1' DAY");
  }

  /** What another database takes a number or a TimeSpan for is not measured, so neither is sent. */
  @Test
  void an_interval_parameter_is_not_sent_where_it_is_not_measured() {
    for (String dialect : List.of("sqlite", "mysql", "ansi", "mssql")) {
      for (String type : List.of("INTERVAL MONTH", "INTERVAL DAY TO SECOND")) {
        assertThat(remoteSql(named(dialect), moved("CAST(? AS " + type + ")")))
            .as(dialect)
            .doesNotContain("?");
      }
    }
  }

  private static DialectProfile named(String dialect) {
    return TestCatalogs.postgresProfile().toBuilder().setDialect(dialect).build();
  }

  private static String moved(String interval) {
    return "SELECT symbol FROM db.bars WHERE CAST(ts AS TIMESTAMP(6)) + " + interval + " >= ?";
  }

  /** Only the SQLite dialect says it has no interval type; the others keep Calcite's answer. */
  @Test
  void only_the_sqlite_dialect_has_no_interval_type() {
    RelDataType interval =
        new SqlTypeFactoryImpl(org.apache.calcite.rel.type.RelDataTypeSystem.DEFAULT)
            .createSqlIntervalType(new SqlIntervalQualifier(TimeUnit.HOUR, null, SqlParserPos.ZERO));

    assertThat(SourceDialects.of(TestCatalogs.sqliteProfile()).supportsDataType(interval)).isFalse();
    assertThat(SourceDialects.of(TestCatalogs.duckDbProfile()).supportsDataType(interval)).isTrue();
    assertThat(SourceDialects.of(TestCatalogs.postgresProfile()).supportsDataType(interval)).isTrue();
  }

  // ---- the scaffolding ----

  /** The one query sent to the remote schema {@code db} of this dialect. */
  private static String remoteSql(DialectProfile profile, String sql) {
    return remoteSql(
        TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile), sql);
  }

  /** The database with its bars' {@code ts} a {@code TIMESTAMP(0)}. */
  private static CatalogContext toTheSecond(DialectProfile profile) {
    CatalogContext.Builder catalog =
        TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile).toBuilder();
    catalog.getSchemasBuilderList().stream()
        .filter(schema -> schema.getName().equals("db"))
        .flatMap(schema -> schema.getTablesBuilderList().stream())
        .filter(table -> table.getName().equals("bars"))
        .flatMap(table -> table.getColumnsBuilderList().stream())
        .filter(column -> column.getName().equals("ts"))
        .forEach(column -> column.getTypeBuilder().setPrecision(0));
    return catalog.build();
  }

  private static String remoteSql(CatalogContext described, String sql) {
    RegisteredCatalog catalog = new CatalogRegistry().register(described);
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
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
      assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
      return found.get(0).getQueryText();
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
}
