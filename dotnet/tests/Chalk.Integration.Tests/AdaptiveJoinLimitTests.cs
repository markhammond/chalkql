using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using CatalogContext = Chalk.Catalog.CatalogContext;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;

namespace Chalk.Integration.Tests;

/// <summary>
/// A join of five people in memory with a <c>warehouse</c> of 50,000 sales. A filter leaves the number of
/// people a guess, so the join decides while it runs: past a number of keys it fetches the sales whole.
/// Under a limit that forbids that it only looks up, and the rows are the same.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdaptiveJoinLimitTests(SharedSidecar sidecar)
{
    private const string Sales =
        "SELECT COUNT(*) AS n, SUM(s.amount) AS total FROM main.people p JOIN warehouse.sales s ON s.id = p.id WHERE p.age > 0 AND p.age < 100 AND p.name > 'a' AND p.name < 'z'";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The engine's limit, the statement's own, and whether the sales may be fetched whole.</summary>
    public static TheoryData<long, long, bool> Limits => new()
    {
        { 0, 0, true },
        { 50_000, 0, true },
        { 49_999, 0, false },
        { 1, 0, false },
        { 0, 49_999, false },
        { 49_999, 50_000, true },
        { 50_000, 49_999, false },
    };

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task A_join_that_decides_while_it_runs_never_fetches_past_the_limit(long engines, long statements, bool whole)
    {
        await using var world = await StartAsync(engines);

        var prepared = await world.Engine.PrepareAsync(Sales, new PrepareOptions { JoinPolicy = Most(statements) }, Ct);

        Assert.Equal(("5|10", whole ? Whole : ByKey), await RunAsync(world.Engine, prepared));
    }

    /// <summary>
    /// Under an access policy too, where the rows are the caller's own. What the policy hides isn't fetched,
    /// so it isn't in the estimate either.
    /// </summary>
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1_000, 0, false)]
    [InlineData(0, 1_000, false)]
    [InlineData(1_000, 50_000, true)]
    [InlineData(50_000, 1_000, false)]
    public async Task Nor_does_one_under_a_policy(long engines, long statements, bool whole)
    {
        await using var world = await StartAsync(engines, new TableEntitlementDescriptor { RowPredicate = "amount <> @ctx.hidden" });
        var caller = new RequestContext { Scalars = new Dictionary<string, object?> { ["hidden"] = 4L } };

        var prepared = await world.Engine.WithEntitlements(new EntitlementsOptions())
            .PrepareAsync(Sales, caller, new PrepareOptions { JoinPolicy = Most(statements) }, Ct);

        var (row, (calls, _)) = await RunAsync(world.Engine, prepared.Query);
        Assert.Equal("4|6", row);
        Assert.Equal(whole ? 1 : 5, calls);
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task Nor_does_one_asked_through_a_data_source(long engines, long statements, bool whole)
    {
        await using var world = await StartAsync(engines);
        await using var source = world.Engine.AsDataSource(
            new ChalkDataSourceOptions { Prepare = new PrepareOptions { JoinPolicy = Most(statements) } });
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var command = new ChalkCommand(Sales, connection);

        await using var reader = (ChalkDataReader)await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((5L, 10L), (reader.GetInt64(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
        Assert.False(await reader.ReadAsync(Ct));
        Assert.Equal(whole ? 1 : 5, reader.Stats!.SourceFetches["warehouse"].Calls);
    }

    /// <summary>What the warehouse is asked: everything in one call, or one key to a call.</summary>
    private static readonly (long Calls, long Rows) Whole = (1, 50_000);

    private static readonly (long Calls, long Rows) ByKey = (5, 5);

    private Task<World> StartAsync(long most, TableEntitlementDescriptor? sales = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return World.CreateAsync(sidecar, new CrossSourceJoinPolicy { LocalJoinMaxRows = most, LookupMaxCalls = 1 }, sales);
    }

    private static CrossSourceJoinPolicy? Most(long rows) =>
        rows == 0 ? null : new CrossSourceJoinPolicy { LocalJoinMaxRows = rows };

    private static async Task<(string Row, (long Calls, long Rows) Warehouse)> RunAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        var rows = new List<string>();
        await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>?)null, ct: Ct);
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                for (var i = 0; i < batch.Length; i++)
                {
                    rows.Add(string.Join('|', Enumerable.Range(0, batch.ColumnCount).Select(c =>
                        Convert.ToString(Chalk.Arrow.RecordBatchExtensions.ValueAt(batch.Column(c), i), CultureInfo.InvariantCulture))));
                }
            }
        }

        var warehouse = execution.Stats.SourceFetches["warehouse"];
        return (Assert.Single(rows), (warehouse.Calls, warehouse.Rows));
    }

    private sealed record Person(int Id, string Name, int Age);

    private sealed class Fixed(CrossSourceJoinPolicy policy) : ICrossSourceJoinPolicy
    {
        public CrossSourceJoinPolicy Build(CatalogContext catalog) => policy;
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly List<SqliteConnection> _databases = [];

        public ChalkEngine Engine { get; private set; } = null!;

        public static async Task<World> CreateAsync(
            SharedSidecar sidecar, CrossSourceJoinPolicy? policy = null, TableEntitlementDescriptor? sales = null)
        {
            var world = new World();
            try
            {
                world.Engine = await ChalkEngine.CreateAsync(
                    new ChalkEngineOptions
                    {
                        Sources =
                        [
                            world.Source(
                                "warehouse",
                                """
                                CREATE TABLE sales (id INTEGER NOT NULL PRIMARY KEY, customer INTEGER NOT NULL, amount INTEGER NOT NULL);
                                WITH RECURSIVE n (i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 49999)
                                INSERT INTO sales SELECT i, i % 5000, i FROM n;
                                """,
                                s => sales is null ? s : s.Entitlement("sales", sales)),
                            new PocoSourceBuilder("desk")
                                .NamingPolicy(PocoNamingPolicy.SnakeCase)
                                .AddTable("people", [.. Enumerable.Range(0, 5).Select(i => new Person(i, $"p{i}", 20 + i))], t => t.UniqueKey(p => p.Id))
                                .Build(),
                        ],
                        Planner = sidecar.CreatePlanner(),
                        JoinPolicy = policy is null ? null : new Fixed(policy),
                    },
                    Ct);
                return world;
            }
            catch
            {
                await world.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Engine is not null)
            {
                await Engine.DisposeAsync();
            }

            foreach (var database in _databases)
            {
                await database.DisposeAsync();
            }
        }

        private ISourceRuntime Source(string id, string script, Func<AdoSourceBuilder, AdoSourceBuilder>? more = null)
        {
            var text = $"Data Source=adaptive-limit-{id}-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var held = new SqliteConnection(text);
            _databases.Add(held);
            held.Open();
            using (var command = held.CreateCommand())
            {
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            var source = new AdoSourceBuilder(id, () => new SqliteConnection(text), id)
                .Dialect(DialectProfiles.Sqlite)
                .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite, maxInList: 1))
                .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
                .DiscoverTables();
            return (more is null ? source : more(source)).Build();
        }
    }
}
