using System.Diagnostics;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// F328: a source's <see cref="SourceOptions.QueryTimeout"/> is spent by the database alone. Time the
/// rows spend with the engine and the host does not count, so a host that reads slowly is not told the
/// database did not answer, over SQLite, DuckDB and PostgreSQL; and a database that takes longer than
/// the timeout is still stopped and named, over PostgreSQL. Under a timeout of 300 ms.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SourceTimeoutTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private const int Rows = 50_000;

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Thirteen batches, read with a pause of a second after the first: longer than the timeout, with
    /// the source part-way through, its prefetched batches waiting for the host. Every row arrives.
    /// </summary>
    [Fact]
    public async Task A_host_that_reads_slowly_is_not_a_database_that_answers_slowly()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        await using (var sqlite = await EngineAsync("sqlite", Sqlite()))
        {
            Assert.Equal(Rows, await ReadSlowlyAsync(sqlite, ct));
        }

        await using (var duckdb = await EngineAsync("duckdb", DuckDb(await DuckFileAsync())))
        {
            Assert.Equal(Rows, await ReadSlowlyAsync(duckdb, ct));
        }

        if (postgres.Fixture.SkipReason is null)
        {
            await using var pg = await EngineAsync("pg", await PostgresAsync());
            Assert.Equal(Rows, await ReadSlowlyAsync(pg, ct));
        }
    }

    /// <summary>
    /// A view PostgreSQL takes three seconds to answer: the source is stopped once the database has
    /// had its 300 ms, and says which source and how long it was given.
    /// </summary>
    [Fact]
    public async Task A_database_that_answers_slowly_still_runs_out_of_time()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        await using var pg = await EngineAsync("pg", await PostgresAsync());
        await TimesOutAsync(pg, ct);
    }

    private static async Task<long> ReadSlowlyAsync(ChalkEngine engine, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync("SELECT id FROM items", ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = 0L;
        var paused = false;
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows += batch.Length;
            }

            if (!paused)
            {
                paused = true;
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }

        return rows;
    }

    private static async Task TimesOutAsync(ChalkEngine engine, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(async () =>
        {
            var prepared = await engine.PrepareAsync("SELECT id FROM waits", ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, ct: ct);
            await foreach (var batch in run.Batches)
            {
                batch.Dispose();
            }
        });

        Assert.Equal("db", failure.SourceId);
        Assert.Equal(Timeout, failure.Timeout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the database was waited out: {watch.Elapsed}");
    }

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "source-timeout-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions
            {
                SourceOptions = new Dictionary<string, SourceOptions> { ["db"] = new() { QueryTimeout = Timeout } },
            },
        });

    private static readonly List<SqliteConnection> Alive = [];

    private static AdoSource Sqlite()
    {
        var connection = $"Data Source=chalk-source-timeout-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        keep.Open();
        lock (Alive)
        {
            Alive.Add(keep);
        }

        using (var create = keep.CreateCommand())
        {
            create.CommandText =
                "CREATE TABLE items (id INTEGER NOT NULL);"
                + $" WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Rows})"
                + " INSERT INTO items SELECT i FROM n;";
            create.ExecuteNonQuery();
        }

        return new AdoSourceBuilder("db", () => new SqliteConnection(connection))
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private static ISourceRuntime DuckDb(string path) =>
        DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables()
            .Build();

    private static async Task<string> DuckFileAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-source-timeout-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText =
            $"CREATE TABLE items AS SELECT CAST(range + 1 AS INTEGER) AS id FROM range({Rows});";
        await create.ExecuteNonQueryAsync();
        return path;
    }

    private static int _databases;

    private async Task<ISourceRuntime> PostgresAsync()
    {
        var connection = postgres.Fixture.CreateDatabase(
            "source_timeout_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases));
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var create = new NpgsqlCommand(
                "DROP VIEW IF EXISTS waits; DROP TABLE IF EXISTS items;"
                + $" CREATE TABLE items AS SELECT i::integer AS id FROM generate_series(1, {Rows}) AS i;"
                + " ALTER TABLE items ALTER COLUMN id SET NOT NULL;"
                + " CREATE VIEW waits AS SELECT i.id FROM items AS i CROSS JOIN LATERAL (SELECT pg_sleep(3)) AS s WHERE i.id < 3;",
                db);
            await create.ExecuteNonQueryAsync();
        }

        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            // Npgsql lists tables, not views: the view is registered as a host registers one.
            .AddTable("waits", [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }])
            .Build();
    }
}
