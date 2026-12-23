package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SourceDialects;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.util.TimestampString;
import org.junit.jupiter.api.Test;

/**
 * F426: what a {@code TIMESTAMP WITH TIME ZONE} is on a calendar is sent to PostgreSQL and DuckDB in UTC,
 * and to no other database, which would read it in its session's time zone.
 *
 * <p>Planned against {@code bars} in a remote schema {@code db} of each dialect, whose {@code ts} is cast
 * to an instant first, there being none in it.
 */
class ZonedTimestampPushdownTest {
  private static final String WALL = "CAST(ts AS TIMESTAMP(6))";
  private static final String ZONED = "CAST(" + WALL + " AS TIMESTAMP(6) WITH LOCAL TIME ZONE)";

  /** Each way of reading an instant on a calendar. */
  private static final List<String> READS =
      List.of(
          "CAST(" + ZONED + " AS DATE) = DATE '2026-02-01'",
          "CAST(" + ZONED + " AS TIMESTAMP(6)) > TIMESTAMP '2026-02-01 01:00:00'",
          ZONED + " + INTERVAL '1' DAY > ?",
          ZONED + " - INTERVAL '2' MONTH > ?",
          ZONED + " > TIMESTAMP '2026-02-01 01:00:00'",
          "TIMESTAMP '2026-02-01 01:00:00' >= " + ZONED,
          ZONED + " > DATE '2026-02-01'",
          "(" + ZONED + " - " + WALL + ") DAY TO SECOND > INTERVAL '1' HOUR");

  @Test
  void postgresql_and_duckdb_are_sent_each_in_utc() {
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      for (String read : READS) {
        assertThat(remoteSql(profile, "SELECT symbol FROM db.bars WHERE " + read))
            .as(profile.getDialect() + ": " + read)
            .contains("AT TIME ZONE 'UTC'")
            .doesNotContain("LOCAL TIME ZONE");
      }
    }
  }

  @Test
  void no_other_database_is_sent_one() {
    List<DialectProfile> others =
        List.of(
            TestCatalogs.sqliteProfile(),
            TestCatalogs.postgresProfile().toBuilder().setDialect("mysql").build(),
            TestCatalogs.postgresProfile().toBuilder().setDialect("ansi").build());
    for (DialectProfile profile : others) {
      for (String read : READS) {
        assertThat(remoteSql(profile, "SELECT symbol FROM db.bars WHERE " + read))
            .as(profile.getDialect() + ": " + read)
            .doesNotContain("TIME ZONE")
            .doesNotContain("WHERE");
      }
    }
  }

  /**
   * F430: the databases round the digits a cast drops, and are asked to cut them where they have a unit
   * for it. ChalkQL makes the other casts, and every one for a dialect it has not measured.
   */
  @Test
  void a_cast_to_fewer_digits_is_sent_as_a_cut_or_not_at_all() {
    List<DialectProfile> both = List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile());
    for (DialectProfile profile : both) {
      assertThat(cut(profile, WALL, "TIMESTAMP(0)")).contains("DATE_TRUNC('second', CAST(");
      assertThat(cut(profile, WALL, "TIMESTAMP(3)")).contains("DATE_TRUNC('milliseconds', CAST(");
      assertThat(cut(profile, ZONED, "TIMESTAMP(3) WITH LOCAL TIME ZONE"))
          .contains("(DATE_TRUNC('milliseconds', (")
          .contains(") AT TIME ZONE 'UTC')");
      // A column of nine digits holds six there, so this drops none.
      assertThat(cut(profile, "ts", "TIMESTAMP(6)")).contains("CAST(\"ts\" AS TIMESTAMP(6))");
      for (String type : List.of("TIMESTAMP(1)", "TIMESTAMP(5)", "TIME(0)")) {
        assertThat(cut(profile, WALL, type)).as(type).doesNotContain("CAST(").doesNotContain("DATE_TRUNC");
      }
    }
    for (String dialect : List.of("mysql", "ansi", "sqlite")) {
      DialectProfile other = TestCatalogs.postgresProfile().toBuilder().setDialect(dialect).build();
      assertThat(cut(other, WALL, "TIMESTAMP(0)")).as(dialect).doesNotContain("CAST(");
    }
  }

  private static String cut(DialectProfile profile, String value, String type) {
    return remoteSql(profile, "SELECT CAST(" + value + " AS " + type + ") FROM db.bars");
  }

  /** A comparison leaves the instant as it is and converts what stands beside it, so an index is read. */
  @Test
  void a_comparison_converts_the_side_that_is_not_an_instant() {
    assertThat(
            remoteSql(
                TestCatalogs.postgresProfile(),
                "SELECT symbol FROM db.bars WHERE " + ZONED + " > TIMESTAMP '2026-02-01 01:00:00'"))
        .endsWith("> (TIMESTAMP '2026-02-01 01:00:00' AT TIME ZONE 'UTC')");
  }

  /** An instant's literal carries its zone: neither database parses Calcite's spelling of one. */
  @Test
  void a_literal_is_written_with_its_zone() {
    SqlLiteral instant =
        SqlLiteral.createTimestamp(
            SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE,
            new TimestampString("2026-02-01 01:00:00"),
            0,
            SqlParserPos.ZERO);
    for (DialectProfile profile : List.of(TestCatalogs.duckDbProfile(), TestCatalogs.postgresProfile())) {
      SqlDialect dialect = SourceDialects.of(profile);
      assertThat(instant.toSqlString(dialect).getSql())
          .isEqualTo("TIMESTAMP WITH TIME ZONE '2026-02-01 01:00:00+00:00'");
    }
  }

  /** In process both sides of a comparison are one type, whichever comparison it is. */
  @Test
  void a_comparison_in_process_has_one_type() {
    for (String operator : List.of("=", "<>", "<", "<=", ">", ">=")) {
      Plan plan =
          planned(
              TestCatalogs.sqliteProfile(),
              "SELECT symbol FROM db.bars WHERE " + ZONED + " " + operator + " TIMESTAMP '2026-02-01 01:00:00'");
      List<Rel> filters = new ArrayList<>();
      rels(plan.getRoot(), filters);
      assertThat(filters.stream().filter(Rel::hasFilter).map(r -> r.getFilter().getCondition().getCall()))
          .as(operator)
          .isNotEmpty()
          .allSatisfy(
              call ->
                  assertThat(call.getArgsList())
                      .allSatisfy(
                          a -> assertThat(a.getType().getKind()).isEqualTo(TypeKind.TYPE_KIND_TIMESTAMP_TZ)));
    }
  }

  // ---- the scaffolding ----

  /** The one query sent to the remote schema {@code db} of this dialect. */
  private static String remoteSql(DialectProfile profile, String sql) {
    List<Rel> all = new ArrayList<>();
    rels(planned(profile, sql).getRoot(), all);
    List<Rel> sent = all.stream().filter(Rel::hasRemoteQuery).toList();
    assertThat(sent).as("a RemoteQuery for: " + sql).hasSize(1);
    return sent.get(0).getRemoteQuery().getQueryText();
  }

  private static Plan planned(DialectProfile profile, String sql) {
    RegisteredCatalog catalog =
        new CatalogRegistry()
            .register(
                TestCatalogs.withRemote("db", TestCatalogs.fullSqlCapabilities().build(), profile));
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

  private static void rels(Rel rel, List<Rel> into) {
    into.add(rel);
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      return;
    }
    for (Rel input : IrNodes.inputs(rel)) {
      rels(input, into);
    }
  }
}
