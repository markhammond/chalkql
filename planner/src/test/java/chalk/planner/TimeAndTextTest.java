package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RemoteQuery;
import chalk.ir.v1.Type;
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
 * F191: {@code CURRENT_TIME} and {@code LOCALTIME} are the time of day of the execution's instant,
 * written as the time of day of {@code CURRENT_TIMESTAMP}. F193: a date or a time cast to text is
 * Chalk's text, so the cast is never sent to a source, which writes its own. F240: text cast to a
 * date or a time is read by Chalk, for the same reason.
 *
 * <p>Planned against the declared catalog, whose {@code bars.ts} is a {@code TIMESTAMP(9)}, and the
 * same {@code bars} in a remote schema {@code db} of each dialect.
 */
class TimeAndTextTest {

  // ---- F191: the time of day ----

  /** A time of precision 6 when none is written, as a timestamp is, and the precision written when one is. */
  @Test
  void current_time_and_localtime_are_times_of_precision_six_unless_written() {
    Plan plan =
        plan(
            TestCatalogs.declared(),
            "SELECT CURRENT_TIME AS t, LOCALTIME AS l, CURRENT_TIME(0) AS c FROM bars");

    assertThat(outputTypes(plan)).containsExactly("TIME(6)", "TIME(6)", "TIME(0)");
  }

  /** TIME holds microseconds, so a seventh digit is refused, naming the function. */
  @Test
  void a_time_finer_than_a_microsecond_is_refused() {
    assertThatThrownBy(() -> plan(TestCatalogs.declared(), "SELECT CURRENT_TIME(7) AS t FROM bars"))
        .rootCause()
        .hasMessageContaining("CURRENT_TIME");
  }

  /** The plan reads the execution's instant once, as the timestamp, and takes its time of day. */
  @Test
  void current_time_is_the_time_of_day_of_the_current_timestamp() {
    String plan = plan(TestCatalogs.declared(), "SELECT CURRENT_TIME AS t FROM bars").getRoot().toString();

    assertThat(plan).contains("FUNCTION_ID_CURRENT_TIMESTAMP").contains("cast");
  }

  // ---- F193: text, and where it is written ----

  /**
   * A timestamp cast to text is written by Chalk for every dialect, and a number cast to text is
   * still sent as before; so is neither half of a comparison with the current time.
   */
  @Test
  void a_source_is_sent_neither_a_date_as_text_nor_the_current_time() {
    for (DialectProfile profile :
        List.of(TestCatalogs.sqliteProfile(), TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(remoteSql(profile, "SELECT CAST(ts AS VARCHAR) AS t FROM db.bars"))
          .as(profile.getDialect())
          .doesNotContain("CAST");
      assertThat(remoteSql(profile, "SELECT CAST(volume AS VARCHAR) AS v FROM db.bars"))
          .as(profile.getDialect())
          .contains("CAST(\"volume\"");
      assertThat(remoteSql(profile, "SELECT symbol FROM db.bars WHERE CURRENT_TIME > TIME '12:00:00'"))
          .as(profile.getDialect())
          .doesNotContain("CURRENT");
    }
  }

  // ---- every digit of a second ----

  /**
   * A list or a range of timestamps is sent with every digit, to every dialect. One no finer than a
   * millisecond is still sent as before.
   */
  @Test
  void a_list_or_a_range_of_timestamps_is_sent_with_every_digit() {
    String at = "TIMESTAMP '2026-01-01 09:04:07";
    String where = "SELECT symbol FROM db.bars WHERE CAST(ts AS TIMESTAMP(6)) ";
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(remoteSql(profile, where + "BETWEEN " + at + ".1234' AND " + at + ".123499'"))
          .as(profile.getDialect())
          .contains(">= " + at + ".1234", "<= " + at + ".123499'");
      assertThat(remoteSql(profile, where + "IN (" + at + ".123456', " + at + "')"))
          .as(profile.getDialect())
          .contains(" IN (" + at + "', " + at + ".123456')");
      assertThat(remoteSql(profile, where + "NOT IN (" + at + ".123456', " + at + "')"))
          .as(profile.getDialect())
          .contains(" NOT IN (" + at + "', " + at + ".123456')");
      assertThat(remoteSql(profile, where + "IN (" + at + ".123', " + at + "')"))
          .as(profile.getDialect())
          .contains(" IN (" + at + ".000', " + at + ".123')");
    }
  }

  /** No provider's interval is read as one, so one a statement gives is worked out here. */
  @Test
  void an_interval_is_not_asked_of_a_database() {
    String since = "(CAST(ts AS TIMESTAMP(6)) - TIMESTAMP '2026-01-01 00:00:00') DAY TO SECOND";
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      assertThat(remoteSql(profile, "SELECT " + since + " AS i FROM db.bars"))
          .as(profile.getDialect())
          .doesNotContain("2026");
      assertThat(remoteSql(profile, "SELECT symbol FROM db.bars WHERE " + since + " > INTERVAL '1' HOUR"))
          .as(profile.getDialect())
          .contains("2026");
    }
  }

  /** A constant time is in the plan in microseconds, and so is one worked out from constants. */
  @Test
  void a_constant_time_is_planned_in_microseconds() {
    for (String time :
        List.of(
            "TIME '09:04:07.123456'",
            "CAST(TIMESTAMP '2026-01-01 09:04:07.123456' AS TIME(6))",
            "TIME '10:04:07.123456' - INTERVAL '1' HOUR")) {
      assertThat(plan(TestCatalogs.declared(), "SELECT " + time + " AS t FROM bars").getRoot().toString())
          .as(time)
          .contains("time_value: 32647123456");
    }
  }

  /** What Calcite would work out in whole milliseconds is left to the executor. */
  @Test
  void a_constant_is_not_worked_out_where_its_digits_would_be_lost() {
    String at = "TIMESTAMP '2026-01-01 09:04:07.123456'";
    for (String expression :
        List.of(
            "EXTRACT(MICROSECOND FROM " + at + ")",
            "FLOOR(" + at + " TO MICROSECOND)",
            "CEIL(" + at + " TO SECOND)",
            "(" + at + " - TIMESTAMP '2026-01-01 09:04:07') DAY TO SECOND")) {
      assertThat(plan(TestCatalogs.declared(), "SELECT " + expression + " AS t FROM bars").getRoot().toString())
          .as(expression)
          .contains("timestamp_value: 1767258247123456");
    }
    assertThat(plan(TestCatalogs.declared(), "SELECT EXTRACT(YEAR FROM " + at + ") AS y FROM bars").getRoot().toString())
        .contains("i64_value: 2026");
  }

  // ---- F240: text read as a date or a time ----

  /**
   * Text read as a date, a time or a timestamp is read by Chalk for every dialect, which SQLite would
   * read as a number, and a zone-less text in its own session zone where a source has one.
   */
  @Test
  void a_source_is_sent_no_text_to_read_as_a_date_or_a_time() {
    for (DialectProfile profile :
        List.of(TestCatalogs.sqliteProfile(), TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      for (String type :
          List.of("TIMESTAMP", "TIMESTAMP WITH LOCAL TIME ZONE", "DATE", "TIME")) {
        assertThat(remoteSql(profile, "SELECT CAST(symbol AS " + type + ") AS t FROM db.bars"))
            .as(profile.getDialect() + " " + type)
            .doesNotContain("CAST");
      }
    }
  }

  /**
   * A timestamp written as text in the statement is a value before any source sees it, so a
   * comparison with it is still sent, as is one with a timestamp literal, to a database that has
   * timestamps.
   */
  @Test
  void a_comparison_with_a_timestamp_written_in_the_statement_is_still_sent() {
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      for (String bound :
          List.of("CAST('2026-01-01 08:00:00' AS TIMESTAMP(3))", "TIMESTAMP '2026-01-01 08:00:00.000'")) {
        assertThat(
                remoteSql(
                    profile,
                    "SELECT symbol FROM db.bars WHERE CAST(ts AS TIMESTAMP(3)) >= " + bound))
            .as(profile.getDialect() + " " + bound)
            .contains("WHERE")
            .contains("2026-01-01 08:00:00");
      }
      assertThat(
              remoteSql(
                  profile, "SELECT symbol FROM db.bars WHERE CAST(ts AS DATE) >= CAST('2026-01-01' AS DATE)"))
          .as(profile.getDialect() + " a date")
          .contains("WHERE")
          .contains("2026-01-01");
    }
  }

  /**
   * F431: SQLite has no date or timestamp to cast to, and reads one as the number its text begins with. A
   * filter on such a cast kept no row there, so ChalkQL makes it.
   */
  @Test
  void sqlite_is_sent_no_cast_to_a_date_or_a_timestamp() {
    for (String type : List.of("DATE", "TIME", "TIMESTAMP(0)", "TIMESTAMP(3)", "TIMESTAMP(3) WITH LOCAL TIME ZONE")) {
      assertThat(
              remoteSql(
                  TestCatalogs.sqliteProfile(),
                  "SELECT symbol FROM db.bars WHERE CAST(ts AS " + type + ") IS NOT NULL"
                      + " AND CAST(ts AS " + type + ") >= CAST(TIMESTAMP '2026-01-01 08:00:00' AS " + type + ")"))
          .as(type)
          .doesNotContain("CAST");
    }
  }

  // ---- the scaffolding ----

  /** Each output column's type, as {@code KIND(precision)} where the kind carries one. */
  private static List<String> outputTypes(Plan plan) {
    List<String> types = new ArrayList<>();
    for (var field : plan.getOutputType().getFieldsList()) {
      Type type = field.getType();
      types.add(type.getKind().name().substring("TYPE_KIND_".length()) + "(" + type.getPrecision() + ")");
    }
    return types;
  }

  /** The one query sent to the remote schema {@code db} of this dialect. */
  private static String remoteSql(DialectProfile profile, String sql) {
    Plan plan =
        plan(TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile), sql);
    List<RemoteQuery> found = new ArrayList<>();
    collect(plan.getRoot(), found);
    assertThat(found).as("a RemoteQuery for: " + sql).hasSize(1);
    return found.get(0).getQueryText();
  }

  private static Plan plan(CatalogContext context, String sql) {
    RegisteredCatalog catalog = new CatalogRegistry().register(context);
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      return new RelToIr(
              new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
              result.physical().getCluster().getRexBuilder(),
              org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
              IrVersionGate.current())
          .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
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
