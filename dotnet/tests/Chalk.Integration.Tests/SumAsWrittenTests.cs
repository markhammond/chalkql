using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// F327: a <c>SUM</c> is sent to a database as it is written. The planner rewrites <c>AVG</c> as
/// <c>SUM</c> and <c>COUNT</c> and used to rewrite <c>SUM</c> too, as a sum that starts at zero unless
/// there were no rows, so a database was sent
/// <c>CASE WHEN COUNT(x) = 0 THEN NULL ELSE COALESCE(SUM(x), 0) END</c> for <c>SUM(x)</c>. The answers
/// are the same either way, and these say so where they could differ: a sum over no rows, over a group
/// whose values are all NULL, and in a pivot's cell that no row reaches is NULL, its count 0, and an
/// <c>AVG</c> over the same is NULL rather than a division by zero.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SumAsWrittenTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private sealed record Lot(int Id, int K, long? Qty, double Price);

    // Group 2's quantities are all NULL, and no row has k = 3.
    private static readonly Lot[] Rows =
    [
        new(1, 1, 5, 1.5), new(2, 1, null, 2.25), new(3, 2, null, 10.0),
        new(4, 2, null, 0.75), new(5, 1, 7, 3.0),
    ];

    private const string Pivot =
        "SELECT * FROM (SELECT k, price FROM lots)"
        + " PIVOT (SUM(price) AS total, COUNT(*) AS n FOR k IN (1 AS lot_a, 2 AS lot_b, 3 AS lot_c))";

    /// <summary>The statements, and the answer each must give wherever it runs.</summary>
    private static readonly (string Sql, string Answer)[] Statements =
    [
        ("SELECT SUM(qty) FROM lots", "12"),
        ("SELECT SUM(qty), SUM(price) FROM lots WHERE id > 100", "NULL:NULL"),
        ("SELECT k, SUM(qty), SUM(price) FROM lots GROUP BY k", "1:12:6.75 2:NULL:10.75"),
        (Pivot, "6.75:3:10.75:2:NULL:0"),
        ("SELECT AVG(qty), AVG(price) FROM lots WHERE id > 100", "NULL:NULL"),
        ("SELECT k, AVG(qty) FROM lots GROUP BY k", "1:6.000000 2:NULL"),
    ];

    [Fact]
    public async Task A_sum_answers_alike_in_process()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        await using var engine = await EngineAsync("poco", Poco());
        foreach (var (sql, answer) in Statements)
        {
            Assert.Equal(answer, await AnswerAsync(engine, sql, ct));
        }
    }

    [Fact]
    public async Task A_sum_is_sent_as_written_and_answers_alike_over_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        await using (var sqlite = await EngineAsync("sqlite", Sqlite()))
        {
            await CheckAsync(sqlite, "sqlite", ct);
        }

        await using (var duckdb = await EngineAsync(
            "duckdb",
            DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                .DiscoverTables()
                .Build()))
        {
            await CheckAsync(duckdb, "duckdb", ct);
        }

        if (postgres.Fixture.SkipReason is null)
        {
            var connection = postgres.Fixture.CreateDatabase("sum_as_written_" + Environment.ProcessId);
            await using var pg = await PostgresEngineAsync(connection);
            await CheckAsync(pg, "postgresql", ct);
        }
    }

    /// <summary>
    /// Each statement gives its answer, and its sums reach the database as <c>SUM(…)</c>, with no
    /// <c>COALESCE</c> or <c>CASE</c> around them; the pivot's as <c>SUM(…) FILTER (WHERE …)</c>.
    /// </summary>
    private static async Task CheckAsync(ChalkEngine engine, string dialect, CancellationToken ct)
    {
        foreach (var (sql, answer) in Statements)
        {
            Assert.Equal(answer, await AnswerAsync(engine, sql, ct));

            var prepared = await engine.PrepareAsync(sql, ct: ct);
            var sent = string.Join(
                " | ",
                PlanWalker.Rels(prepared.Plan.Root)
                    .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                    .Select(r => r.RemoteQuery.QueryText));
            Assert.True(sent.Contains("SUM(", StringComparison.Ordinal), $"{dialect}: {sql} was sent {sent}");
            Assert.False(sent.Contains("COALESCE", StringComparison.Ordinal), $"{dialect}: {sql} was sent {sent}");
            Assert.False(sent.Contains("CASE WHEN", StringComparison.Ordinal), $"{dialect}: {sql} was sent {sent}");
            if (sql == Pivot)
            {
                Assert.Contains("SUM(\"price\") FILTER (WHERE \"k\" = 3)", sent, StringComparison.Ordinal);
            }
        }
    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(
                    ":",
                    row.Select(v => v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v?.ToString() ?? "NULL"))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return string.Join(" ", rows);
    }

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "sum-as-written-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });

    private static ISourceRuntime Poco() =>
        new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("lots", Rows).Build();

    private async Task<ChalkEngine> PostgresEngineAsync(string connection)
    {
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using (var create = new NpgsqlCommand(
                "DROP TABLE IF EXISTS lots; CREATE TABLE lots(id integer NOT NULL, k integer NOT NULL, qty bigint, price double precision NOT NULL)", db))
            {
                await create.ExecuteNonQueryAsync();
            }

            foreach (var row in Rows)
            {
                await using var insert = new NpgsqlCommand("INSERT INTO lots VALUES (@id, @k, @qty, @price)", db);
                insert.Parameters.AddWithValue("id", row.Id);
                insert.Parameters.AddWithValue("k", row.K);
                insert.Parameters.AddWithValue("qty", (object?)row.Qty ?? DBNull.Value);
                insert.Parameters.AddWithValue("price", row.Price);
                await insert.ExecuteNonQueryAsync();
            }
        }

        return await EngineAsync(
            "pg",
            new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
                .Dialect(DialectProfiles.PostgreSql)
                .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
                .DiscoverTables("public")
                .Build());
    }

    private static readonly List<SqliteConnection> Alive = [];

    private static AdoSource Sqlite()
    {
        var connection = $"Data Source=chalk-sum-as-written-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        keep.Open();
        lock (Alive)
        {
            Alive.Add(keep);
        }

        using (var create = keep.CreateCommand())
        {
            create.CommandText = "CREATE TABLE lots (id INTEGER NOT NULL, k INTEGER NOT NULL, qty INTEGER, price REAL NOT NULL)";
            create.ExecuteNonQuery();
        }

        foreach (var row in Rows)
        {
            using var insert = keep.CreateCommand();
            insert.CommandText = "INSERT INTO lots VALUES ($id, $k, $qty, $price)";
            insert.Parameters.AddWithValue("$id", row.Id);
            insert.Parameters.AddWithValue("$k", row.K);
            insert.Parameters.AddWithValue("$qty", (object?)row.Qty ?? DBNull.Value);
            insert.Parameters.AddWithValue("$price", row.Price);
            insert.ExecuteNonQuery();
        }

        return new AdoSourceBuilder("db", () => new SqliteConnection(connection))
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private static async Task<string> DuckFileAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-sum-as-written-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE lots(id INTEGER NOT NULL, k INTEGER NOT NULL, qty BIGINT, price DOUBLE NOT NULL)";
            await create.ExecuteNonQueryAsync();
        }

        foreach (var row in Rows)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO lots VALUES ($1, $2, $3, $4)";
            insert.Parameters.Add(new DuckDBParameter(row.Id));
            insert.Parameters.Add(new DuckDBParameter(row.K));
            insert.Parameters.Add(new DuckDBParameter((object?)row.Qty ?? DBNull.Value));
            insert.Parameters.Add(new DuckDBParameter(row.Price));
            await insert.ExecuteNonQueryAsync();
        }

        return path;
    }
}
