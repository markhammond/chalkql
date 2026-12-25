using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>MAX_BY(value, key)</c> and <c>MIN_BY(value, key)</c> (F255): the value beside a group's greatest key, or
/// its least, under both executors, and over databases, two of which have a function of the same name that
/// answers a tie or a NULL differently.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ExtremumByTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Deal(int Id, string? Desk, string? Trader, decimal? Px, int? Qty);

    // FX's largest quantity is tied between bo and cy, and di has none. In EQ the largest has no trader. RV
    // has no quantity at all.
    private static readonly Deal[] Deals =
    [
        new(1, "FX", "al", 1.10m, 5), new(2, "FX", "cy", 1.30m, 9), new(3, "FX", "bo", 1.40m, 9),
        new(4, "FX", "di", 9.99m, null), new(5, "EQ", "ed", 2.00m, 3), new(6, "EQ", null, 2.50m, 8),
        new(7, "RV", "fi", null, null), new(8, null, "gu", 3.00m, 1),
    ];

    private static readonly string Table =
        "CREATE TABLE deals(id INTEGER NOT NULL, desk VARCHAR(9), trader VARCHAR(9), px DECIMAL(9, 2), qty INTEGER); INSERT INTO deals VALUES "
        + string.Join(", ", Deals.Select(d => string.Create(
            CultureInfo.InvariantCulture,
            $"({d.Id}, {Text(d.Desk)}, {Text(d.Trader)}, {d.Px?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}, {d.Qty?.ToString(CultureInfo.InvariantCulture) ?? "NULL"})")));

    private static string Text(string? value) => value is null ? "NULL" : $"'{value}'";

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string, string> Statements => new()
    {
        // A tie goes to the greatest value for MAX_BY, whichever row comes first; a NULL value is an answer.
        { "SELECT desk, MAX_BY(trader, qty) FROM deals GROUP BY desk", "EQ:NULL FX:cy NULL:gu RV:NULL" },
        { "SELECT desk, MIN_BY(trader, qty) FROM deals GROUP BY desk", "EQ:ed FX:al NULL:gu RV:NULL" },
        { "SELECT desk, ARG_MAX(trader, qty), ARG_MIN(id, px) FROM deals GROUP BY desk", "EQ:NULL:5 FX:cy:1 NULL:gu:8 RV:NULL:NULL" },
        { "SELECT desk, MAX_BY(DISTINCT trader, qty), COUNT(DISTINCT qty) FROM deals GROUP BY desk", "EQ:NULL:2 FX:cy:2 NULL:gu:1 RV:NULL:0" },
        { "SELECT MIN_BY(id, desk), MAX_BY(id, desk), MAX_BY(trader, px) FROM deals", "5:7:di" },
        { "SELECT MAX_BY(trader, qty) FROM deals WHERE id > 99", "NULL" },
        { "SELECT MAX_BY(trader, qty) FILTER (WHERE qty < 9), MAX_BY(qty * 2, px) FROM deals", "NULL:NULL" },
        { "SELECT desk, MAX_BY(trader, qty) FROM deals WHERE desk IS NOT NULL GROUP BY ROLLUP(desk)", "EQ:NULL FX:cy NULL:cy RV:NULL" },
        { "SELECT desk FROM deals GROUP BY desk HAVING MAX_BY(id, qty) = 3", "FX" },
        {
            "SELECT id, MAX_BY(trader, qty) OVER (PARTITION BY desk ORDER BY id), MIN_BY(id, px) OVER (ORDER BY id ROWS 1 PRECEDING) FROM deals",
            "1:al:1 2:cy:1 3:cy:2 4:cy:3 5:ed:5 6:NULL:5 7:NULL:6 8:gu:8"
        },
        {
            "SELECT id, MAX_BY(id, qty) OVER (PARTITION BY desk ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE CURRENT ROW) FROM deals WHERE desk = 'FX'",
            "1:2 2:3 3:2 4:3"
        },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_statement_answers_alike_everywhere(string sql, string answer)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        foreach (var place in (string[])["vectorised", "reference", "sqlite", "duckdb", "postgresql"])
        {
            await using var engine = await EngineAsync(place);
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            var got = await RowsAsync(engine, prepared);
            Assert.True(got == answer, $"{place}: {sql} answered {got} where {answer} was expected");
        }
    }

    /// <summary>A value that has no order cannot be told apart from another by it, so it is refused by name.</summary>
    [Fact]
    public async Task A_value_with_no_order_is_refused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync("vectorised");

        foreach (var over in (string[])["", " OVER ()"])
        {
            var refused = await Assert.ThrowsAsync<PlanningException>(
                async () => await engine.PrepareAsync(
                    $"SELECT MAX_BY(ids, n){over} FROM (SELECT ARRAY_AGG(id) AS ids, COUNT(*) AS n FROM deals GROUP BY desk)",
                    new PrepareOptions { Libraries = [SqlLibrary.Postgresql] },
                    TestContext.Current.CancellationToken));
            Assert.Contains("MAX_BY on the LIST column 'ids'", refused.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// <c>MAX_BY</c> reports one row's value, so a policy that lets a caller only aggregate a column refuses it
    /// over that column, and refuses it as the key too: the row chosen says which value was the greatest.
    /// </summary>
    [Theory]
    [InlineData("SELECT desk, MAX_BY(qty, id) FROM deals GROUP BY desk")]
    [InlineData("SELECT desk, MAX_BY(trader, qty) FROM deals GROUP BY desk")]
    [InlineData("SELECT id, MIN_BY(trader, qty) OVER (PARTITION BY desk) FROM deals")]
    public async Task An_aggregate_only_column_is_refused_as_the_value_and_as_the_key(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "deals-policy",
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable(
                        "deals",
                        Deals,
                        t => t.Entitlement(new TableEntitlementDescriptor
                        {
                            Columns =
                            [
                                new ColumnEntitlementDescriptor
                                {
                                    Column = 4,
                                    AggregateOnlyFunctions = ["SUM"],
                                    MinGroupSize = 1,
                                    Otherwise = Disclosure.AggregateOnly,
                                },
                            ],
                        })).Build(),
                ],
                Planner = sidecar.CreatePlanner(),
            },
            ct);
        var context = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["user"] = "auditor" } };

        var refused = await Assert.ThrowsAsync<EntitlementException>(
            async () => await engine.WithEntitlements().PrepareAsync(sql, context, ct: ct));

        Assert.Equal(RefusalReason.PopulationOnly, refused.Refusal!.Reason);
        Assert.Equal("qty", refused.Refusal.Column);
    }

    private static async Task<string> RowsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: TestContext.Current.CancellationToken);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join(":", row.Select(v => Convert.ToString(v ?? "NULL", CultureInfo.InvariantCulture)))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return string.Join(" ", rows);
    }

    private static int _databases;

    private string FileOf(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-deals-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }

    private static async Task RunAsync(System.Data.Common.DbConnection connection)
    {
        await using (connection)
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = Table;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<ChalkEngine> EngineAsync(string place)
    {
        ISourceRuntime source;
        switch (place)
        {
            case "sqlite":
                var sqlite = "Data Source=" + FileOf("sqlite");
                await RunAsync(new SqliteConnection(sqlite));
                source = new AdoSourceBuilder("db", SqliteFactory.Instance, sqlite, "main")
                    .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite)).DiscoverTables().Build();
                break;
            case "duckdb":
                var duck = "DataSource=" + FileOf("duckdb");
                await RunAsync(new DuckDBConnection(duck));
                source = new AdoSourceBuilder("db", DuckDBClientFactory.Instance, duck, "main")
                    .Dialect(DialectProfiles.DuckDb).Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb)).DiscoverTables().Build();
                break;
            case "postgresql":
                var database = postgres.Fixture.CreateDatabase("extremum_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
                await RunAsync(new NpgsqlConnection(database));
                source = new AdoSourceBuilder("db", NpgsqlFactory.Instance, database, "public")
                    .Dialect(DialectProfiles.PostgreSql).Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql)).DiscoverTables().Build();
                break;
            default:
                source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("deals", Deals).Build();
                break;
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "deals-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);
    }
}
