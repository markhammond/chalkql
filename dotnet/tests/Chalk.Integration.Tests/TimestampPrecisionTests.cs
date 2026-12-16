using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// F330: discovery types a date-time column at the precision its database keeps — PostgreSQL's
/// <c>datetime_precision</c>, DuckDB's microseconds — where it typed every one as nanoseconds, finer
/// than either keeps, so that no comparison on one was ever sent. A comparison on one is now sent; a
/// host's parameter finer than the column is truncated to it on binding (D317), as Npgsql truncates
/// it, so the answer is the same sent or kept; and a literal finer than the column still compares
/// exactly, in Chalk.
/// </summary>
/// <remarks>
/// The rows hold .862326 and .862327; the host's parameter is .8623266, as <c>DateTime.UtcNow</c>
/// reads on Linux, where the clock ticks in 100 ns.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class TimestampPrecisionTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private static readonly DateTime Base = new(2026, 12, 15, 18, 4, 11, DateTimeKind.Unspecified);

    private static readonly DateTime Clock = Base.AddTicks(8_623_266);

    /// <summary>Each comparison, and the rows it answers once the parameter is truncated to .862326.</summary>
    private static readonly (string Op, string Rows)[] Comparisons =
        [("=", "1"), ("<", ""), ("<=", "1"), (">", "2"), (">=", "1,2"), ("<>", "2")];

    [Fact]
    public async Task Discovery_types_a_date_time_column_at_the_precision_its_database_keeps()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);

        var pg = await PostgresAsync(
            "CREATE TABLE kinds(a timestamp, b timestamptz, c timestamp(3), d timestamp(0), e time, f date)");
        Assert.Equal(
            [ChalkType.Timestamp(6), ChalkType.TimestampTz(6), ChalkType.Timestamp(3), ChalkType.Timestamp(0),
             ChalkType.Time(6), ChalkType.Date()],
            Types(pg, "kinds"));

        var duck = await DuckAsync("CREATE TABLE kinds(a TIMESTAMP, b TIMESTAMPTZ, e TIME, f DATE)");
        Assert.Equal(
            [ChalkType.Timestamp(6), ChalkType.TimestampTz(6), ChalkType.Time(6), ChalkType.Date()],
            Types(duck, "kinds"));
    }

    [Fact]
    public async Task A_timestamp_comparison_is_sent_and_a_finer_parameter_is_truncated_sent_or_kept()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        // DuckDB's own reader binds through its C API, its Arrow reader through ADO.NET parameters.
        foreach (var arrow in new[] { false, true })
        {
            await using var duck = await EngineAsync("duckdb" + (arrow ? "-arrow" : string.Empty), await DuckAsync(
                "CREATE TABLE stamps(id INTEGER NOT NULL, ts TIMESTAMP NOT NULL, tz TIMESTAMPTZ NOT NULL);"
                + " INSERT INTO stamps VALUES (1, '2026-12-15 18:04:11.862326', '2026-12-15 18:04:11.862326+00'),"
                + " (2, '2026-12-15 18:04:11.862327', '2026-12-15 18:04:11.862327+00');",
                arrow));
            await CheckAsync(duck, arrow ? "duckdb, Arrow reader" : "duckdb", ct);
        }

        if (postgres.Fixture.SkipReason is null)
        {
            await using var pg = await EngineAsync("pg", await PostgresAsync(
                "CREATE TABLE stamps(id integer NOT NULL, ts timestamp NOT NULL, tz timestamptz NOT NULL);"
                + " INSERT INTO stamps VALUES (1, '2026-12-15 18:04:11.862326', '2026-12-15 18:04:11.862326+00'),"
                + " (2, '2026-12-15 18:04:11.862327', '2026-12-15 18:04:11.862327+00');"));
            await CheckAsync(pg, "postgresql", ct);
        }
    }

    private static async Task CheckAsync(ChalkEngine engine, string dialect, CancellationToken ct)
    {
        foreach (var (column, value) in new (string, object)[]
                 {
                     ("ts", Clock),
                     ("tz", new DateTimeOffset(DateTime.SpecifyKind(Clock, DateTimeKind.Unspecified), TimeSpan.Zero)),
                 })
        {
            foreach (var (op, rows) in Comparisons)
            {
                var sent = $"SELECT id FROM stamps WHERE {column} {op} ?";
                var kept = $"SELECT id FROM stamps WHERE ({column} {op} ? OR LN(id) < -1)";
                var how = $"{dialect}: {sent} was sent as {await SentAsync(engine, sent, ct)}, its parameter "
                    + (await engine.PrepareAsync(sent, ct: ct)).ParameterTypes[0];
                Assert.True(rows == await AnswerAsync(engine, sent, value, ct), how + " answered " + await AnswerAsync(engine, sent, value, ct));
                Assert.True(rows == await AnswerAsync(engine, kept, value, ct), how + "; kept answered " + await AnswerAsync(engine, kept, value, ct));
                Assert.Contains("WHERE", await SentAsync(engine, sent, ct), StringComparison.Ordinal);
            }
        }

        // A literal of six digits is sent; one of seven is finer than the column, stays in Chalk and
        // compares exactly, so nothing equals it.
        var six = "SELECT id FROM stamps WHERE ts = TIMESTAMP '2026-12-15 18:04:11.862326'";
        Assert.Equal("1", await AnswerAsync(engine, six, null, ct));
        Assert.Contains("WHERE", await SentAsync(engine, six, ct), StringComparison.Ordinal);

        var seven = "SELECT id FROM stamps WHERE ts = TIMESTAMP '2026-12-15 18:04:11.8623266'";
        Assert.Equal("", await AnswerAsync(engine, seven, null, ct));
        Assert.DoesNotContain("WHERE", await SentAsync(engine, seven, ct), StringComparison.Ordinal);

        // The values read back are the database's own.
        var prepared = await engine.PrepareAsync("SELECT ts FROM stamps WHERE id = 1", ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                var row = Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Single();
                Assert.Equal(Base.AddTicks(8_623_260), Assert.IsType<DateTime>(row[0]));
            }
        }

    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql, object? value, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, value is null ? null : [value], ct: ct);
        var ids = new List<int>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                ids.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(r => Convert.ToInt32(r[0])));
            }
        }

        ids.Sort();
        return string.Join(",", ids);
    }

    private static async Task<string> SentAsync(ChalkEngine engine, string sql, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        return string.Join(" | ", PlanWalker.Rels(prepared.Plan.Root)
            .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
            .Select(r => r.RemoteQuery.QueryText));
    }

    private static IReadOnlyList<ChalkType> Types(ISourceRuntime source, string table) =>
        [.. source.DescribeSchema().FindTable(table)!.Columns.Select(c => c.Type with { Nullable = false })];

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "timestamp-precision-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });

    private static int _databases;

    private async Task<ISourceRuntime> PostgresAsync(string ddl)
    {
        var connection = postgres.Fixture.CreateDatabase(
            "timestamp_precision_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases));
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var create = new NpgsqlCommand(ddl, db);
            await create.ExecuteNonQueryAsync();
        }

        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }

    private static async Task<ISourceRuntime> DuckAsync(string ddl, bool arrow = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-timestamp-precision-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using (var connection = new DuckDBConnection("DataSource=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = ddl;
            await create.ExecuteNonQueryAsync();
        }

        var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables();
        return (arrow ? builder.UseArrowReader() : builder).Build();
    }
}
