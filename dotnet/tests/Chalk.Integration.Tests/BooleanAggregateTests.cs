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
/// <c>BOOL_OR</c> and <c>BOOL_AND</c>, at every library and none (F265), and the standard's <c>SOME</c> and
/// <c>EVERY</c>, which are the same two. Each statement gives one answer in process, under both executors,
/// and over SQLite, DuckDB and PostgreSQL, none of which spells all four, and of which PostgreSQL has no
/// <c>MIN</c> or <c>MAX</c> of a boolean.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class BooleanAggregateTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Check(int Id, int Desk, bool? Passed, int Qty);

    // Desk 1 has both and a NULL, desk 2 only true, desk 3 only false, and desk 4 nothing but NULL.
    private static readonly Check[] Checks =
    [
        new(1, 1, true, 5), new(2, 1, false, 50), new(3, 1, null, 7), new(4, 2, true, 60),
        new(5, 2, true, 70), new(6, 3, false, 1), new(7, 4, null, 90),
    ];

    private static readonly string Table =
        "CREATE TABLE checks(id INTEGER NOT NULL, desk INTEGER NOT NULL, passed BOOLEAN, qty INTEGER NOT NULL); INSERT INTO checks VALUES "
        + string.Join(", ", Checks.Select(c => $"({c.Id}, {c.Desk}, {c.Passed?.ToString().ToUpperInvariant() ?? "NULL"}, {c.Qty})"));

    private static readonly RequestContext Auditor = new()
    {
        Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["user"] = "auditor" },
    };

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string, string> Statements => new()
    {
        { "SELECT desk, BOOL_OR(passed), BOOL_AND(passed) FROM checks GROUP BY desk", "1:True:False 2:True:True 3:False:False 4:NULL:NULL" },
        { "SELECT desk, SOME(passed), EVERY(passed) FROM checks GROUP BY desk", "1:True:False 2:True:True 3:False:False 4:NULL:NULL" },
        { "SELECT desk, MAX(passed), MIN(passed) FROM checks GROUP BY desk", "1:True:False 2:True:True 3:False:False 4:NULL:NULL" },
        { "SELECT BOOL_OR(passed), BOOL_AND(passed) FROM checks WHERE id > 99", "NULL:NULL" },
        { "SELECT desk, BOOL_OR(qty > 49), BOOL_AND(qty > 49) FROM checks GROUP BY desk", "1:True:False 2:True:True 3:False:False 4:True:True" },
        { "SELECT desk FROM checks GROUP BY desk HAVING BOOL_AND(passed)", "2" },
        { "SELECT desk FROM checks GROUP BY desk HAVING NOT BOOL_OR(passed)", "3" },
        { "SELECT BOOL_OR(passed) FILTER (WHERE qty > 80), BOOL_AND(passed) FILTER (WHERE desk = 2) FROM checks", "NULL:True" },
        { "SELECT MAX(passed) FILTER (WHERE qty > 80), MIN(passed) FILTER (WHERE desk = 2) FROM checks", "NULL:True" },
        { "SELECT BOOL_OR(DISTINCT passed), COUNT(*) FROM checks", "True:7" },
        { "SELECT desk, BOOL_AND(passed) FROM checks GROUP BY ROLLUP(desk)", "1:False 2:True 3:False 4:NULL NULL:False" },
        {
            "SELECT id, BOOL_AND(passed) OVER (PARTITION BY desk ORDER BY id), BOOL_OR(passed) OVER (PARTITION BY desk ORDER BY id ROWS 1 PRECEDING) FROM checks",
            "1:True:True 2:False:True 3:False:False 4:True:True 5:True:True 6:False:False 7:NULL:NULL"
        },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_statement_answers_alike_everywhere(string sql, string answer)
    {
        Skip();
        foreach (var place in (string[])["vectorised", "reference", "sqlite", "duckdb", "postgresql"])
        {
            await using var engine = await EngineAsync(place);
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            var got = await AnswerAsync(engine, prepared);
            Assert.True(got == answer, $"{place}: {sql} answered {got} where {answer} was expected");
        }
    }

    /// <summary>The database does the grouping, under the name it has for the aggregate.</summary>
    [Theory]
    [InlineData("duckdb", "MAX(\"passed\")", "MIN(\"passed\")")]
    [InlineData("postgresql", "BOOL_OR(\"passed\")", "BOOL_AND(\"passed\")")]
    public async Task A_database_is_sent_the_aggregate_it_has(string place, string or, string and)
    {
        Skip();
        await using var engine = await EngineAsync(place);
        foreach (var (some, every) in ((string, string)[])[("BOOL_OR", "BOOL_AND"), ("SOME", "EVERY"), ("MAX", "MIN")])
        {
            var prepared = await engine.PrepareAsync(
                $"SELECT desk, {some}(passed), {every}(passed) FROM checks GROUP BY desk", ct: TestContext.Current.CancellationToken);
            var sent = Assert.Single(TenancyRemoteBindingTests.RemoteSql(prepared.Plan));
            Assert.Contains(or, sent, StringComparison.Ordinal);
            Assert.Contains(and, sent, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A column a caller may only aggregate answers <c>BOOL_OR</c>, which a policy may allow, and
    /// <c>SOME</c>, which is the same function, for each group large enough. <c>MAX</c> reports one row's value, which no policy may.
    /// </summary>
    [Fact]
    public async Task An_aggregate_only_column_answers_what_its_policy_allows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "checks-policy",
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable(
                        "checks",
                        Checks,
                        t => t.Entitlement(new TableEntitlementDescriptor
                        {
                            Columns =
                            [
                                new ColumnEntitlementDescriptor
                                {
                                    Column = 2,
                                    AggregateOnlyFunctions = ["BOOL_OR", "SOME"],
                                    MinGroupSize = 2,
                                    Otherwise = Disclosure.AggregateOnly,
                                },
                            ],
                        })).Build(),
                ],
                Planner = sidecar.CreatePlanner(),
            },
            ct);

        foreach (var function in (string[])["BOOL_OR", "SOME"])
        {
            var prepared = await engine.WithEntitlements().PrepareAsync(
                $"SELECT desk, {function}(passed) FROM checks GROUP BY desk", Auditor, ct: ct);
            await using var run = await engine.ExecuteAsync(prepared.Query, ct: ct);
            Assert.Equal("1:True 2:True 3:NULL 4:NULL", await RowsAsync(run));
        }

        await Assert.ThrowsAsync<EntitlementException>(
            async () => await engine.WithEntitlements().PrepareAsync(
                "SELECT desk, MAX(passed) FROM checks GROUP BY desk", Auditor, ct: ct));
    }

    private void Skip()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: TestContext.Current.CancellationToken);
        return await RowsAsync(run);
    }

    private static async Task<string> RowsAsync(QueryExecution run)
    {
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
        var path = Path.Combine(Path.GetTempPath(), $"chalk-checks-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }

    private static async Task RunAsync(System.Data.Common.DbConnection connection, string sql)
    {
        await using (connection)
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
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
                await RunAsync(new SqliteConnection(sqlite), Table);
                source = new AdoSourceBuilder("db", SqliteFactory.Instance, sqlite, "main")
                    .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite)).DiscoverTables().Build();
                break;
            case "duckdb":
                var duck = "DataSource=" + FileOf("duckdb");
                await RunAsync(new DuckDBConnection(duck), Table);
                source = new AdoSourceBuilder("db", DuckDBClientFactory.Instance, duck, "main")
                    .Dialect(DialectProfiles.DuckDb).Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb)).DiscoverTables().Build();
                break;
            case "postgresql":
                var database = postgres.Fixture.CreateDatabase("checks_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
                await RunAsync(new NpgsqlConnection(database), Table);
                source = new AdoSourceBuilder("db", NpgsqlFactory.Instance, database, "public")
                    .Dialect(DialectProfiles.PostgreSql).Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql)).DiscoverTables().Build();
                break;
            default:
                source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("checks", Checks).Build();
                break;
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "checks-" + place,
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
