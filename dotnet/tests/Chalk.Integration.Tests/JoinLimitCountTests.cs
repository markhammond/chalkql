using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Incremental;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using CatalogContext = Chalk.Catalog.CatalogContext;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;
using Disclosure = Chalk.Entitlements.Disclosure;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using SourceCapabilities = Chalk.Catalog.SourceCapabilities;
using SourcePairRule = Chalk.Catalog.SourcePairRule;

namespace Chalk.Integration.Tests;

/// <summary>
/// What <see cref="CrossSourceJoinPolicy.LocalJoinMaxRows"/> counts: the rows one join made in ChalkQL
/// fetches from each database, and none of what it reads in memory. <c>warehouse</c> holds 3,000 sales,
/// <c>branch</c> 2,000 and <c>plain</c>, which is never sent a query, 1,000; <c>main</c> is in memory.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class JoinLimitCountTests(SharedSidecar sidecar)
{
    private const string TwoDatabases = "SELECT COUNT(*) AS n FROM warehouse.sales a JOIN branch.sales b ON b.id = a.id";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A statement, the least limit it runs under, the source that is the most, and its one row.</summary>
    public static TheoryData<string, long, string, string> Joins => new()
    {
        // Each database apart, in one join or in two.
        { TwoDatabases, 3_000, "warehouse", "2000" },
        { "SELECT COUNT(*) AS n FROM warehouse.sales a JOIN branch.sales b ON b.id = a.id JOIN main.people p ON p.id = b.id", 3_000, "warehouse", "5" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN branch.sales b ON b.id = p.id", 2_000, "branch", "5" },

        // One database read twice for one join.
        { "SELECT COUNT(*) AS n FROM plain.sales a JOIN plain.sales b ON b.id = a.id", 2_000, "plain", "1000" },
        { "SELECT COUNT(*) AS n FROM plain.sales a JOIN plain.sales b ON b.id < a.id AND a.id < 4", 2_000, "plain", "3" },

        // What is fetched, whatever is made of it here.
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT id FROM warehouse.sales UNION SELECT id FROM branch.sales) s ON s.id = p.id", 3_000, "warehouse", "5" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT id FROM warehouse.sales UNION ALL SELECT id FROM branch.sales) s ON s.id = p.id", 3_000, "warehouse", "10" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT id FROM warehouse.sales INTERSECT SELECT id FROM branch.sales) s ON s.id = p.id", 3_000, "warehouse", "5" },
        { "SELECT COUNT(s.d) AS n FROM main.people p JOIN (SELECT part, MAX(id) AS d FROM plain.sales GROUP BY part) s ON s.part = p.id", 1_000, "plain", "5" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT id, part, ROW_NUMBER() OVER (PARTITION BY part ORDER BY id) AS at FROM warehouse.sales) s ON s.part = p.id AND s.at = 1", 3_000, "warehouse", "5" },

        // A database that is never sent a query is read whole all the same.
        { "SELECT COUNT(*) AS n FROM main.people p JOIN plain.sales s ON s.id = p.id", 1_000, "plain", "5" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN plain.sales s ON s.id = p.id WHERE s.part = 2", 1_000, "plain", "1" },

        // What the database is asked for, where it is asked for less.
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT id FROM warehouse.sales ORDER BY id FETCH FIRST 10 ROWS ONLY) s ON s.id = p.id", 10, "warehouse", "5" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT id FROM plain.sales OFFSET 2 ROWS FETCH NEXT 10 ROWS ONLY) s ON s.id = p.id", 12, "plain", "3" },
        { "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT COUNT(*) AS id FROM warehouse.sales WHERE id < 4) s ON s.id = p.id", 1, "warehouse", "1" },
    };

    [Theory]
    [MemberData(nameof(Joins))]
    public async Task Each_database_is_counted_by_the_rows_it_is_asked_for(string sql, long least, string most, string row)
    {
        await using (var enough = await StartAsync(least))
        {
            Assert.Equal(row, await RowAsync(enough.Engine, await enough.Engine.PrepareAsync(sql, new PrepareOptions(), Ct)));
        }

        await using var less = await StartAsync(least - 1);
        if (least == 1)
        {
            // No limit at all.
            Assert.Equal(row, await RowAsync(less.Engine, await less.Engine.PrepareAsync(sql, new PrepareOptions(), Ct)));
            return;
        }

        var refused = await Assert.ThrowsAsync<PlanningException>(() => less.Engine.PrepareAsync(sql, new PrepareOptions(), Ct).AsTask());
        Assert.Equal(ChalkErrorCodes.CrossSourceJoinRefused, refused.Code);
        Assert.Contains($"fetch about {least} rows from '{most}' into a local", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"local_join_max_rows is {least - 1} for each source", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("counted", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>With nothing sent to any database, each is fetched whole and counted so.</summary>
    [Fact]
    public async Task A_statement_that_sends_nothing_is_held_to_it_too()
    {
        await using var world = await StartAsync(2_999);
        var none = new PrepareOptions { Pushdown = PushdownLevel.None };

        var refused = await Assert.ThrowsAsync<PlanningException>(() => world.Engine.PrepareAsync(TwoDatabases, none, Ct).AsTask());
        Assert.Contains("fetch about 3000 rows from 'warehouse'", refused.Message, StringComparison.Ordinal);

        var allowed = new PrepareOptions { Pushdown = PushdownLevel.None, JoinPolicy = new CrossSourceJoinPolicy { LocalJoinMaxRows = 3_000 } };
        Assert.Equal("2000", await RowAsync(world.Engine, await world.Engine.PrepareAsync(TwoDatabases, allowed, Ct)));
    }

    /// <summary>Tables in memory are never fetched, however many rows they have.</summary>
    [Fact]
    public async Task A_join_in_memory_is_never_refused()
    {
        await using var world = await StartAsync(1);

        var prepared = await world.Engine.PrepareAsync(
            "SELECT COUNT(*) AS n FROM main.people p JOIN main.people q ON q.id = p.id", new PrepareOptions(), Ct);

        Assert.Equal("5", await RowAsync(world.Engine, prepared));
    }

    /// <summary>
    /// A table nobody has counted is taken to have the policy's number of rows, a million unless it says, and
    /// the refusal says whose size isn't known.
    /// </summary>
    [Theory]
    [InlineData(0, 1_000_000, "SELECT COUNT(*) AS n FROM main.people p JOIN warehouse.sales s ON s.id = p.id", "5")]
    [InlineData(5_000, 5_000, "SELECT COUNT(*) AS n FROM main.people p JOIN warehouse.sales s ON s.id = p.id", "5")]
    [InlineData(5_000, 5_000, "SELECT COUNT(*) AS n FROM main.people p JOIN plain.sales s ON s.id = p.id", "5")]
    [InlineData(5_000, 5_000, TwoDatabases, "2000")]
    [InlineData(5_000, 5_000, "SELECT COUNT(*) AS n FROM main.people p JOIN (SELECT a.id FROM warehouse.sales a JOIN warehouse.sales b ON b.part = a.part) s ON s.id = p.id", "2144")]
    [InlineData(5_000, 10_000, "SELECT COUNT(*) AS n FROM plain.sales a JOIN plain.sales b ON b.id = a.id", "1000")]
    public async Task A_table_of_unknown_size_counts_as_the_policy_assumes(long assumed, long least, string sql, string row)
    {
        await using (var enough = await StartAsync(least, assumed, AdoSourceBuilder.RowCountMode.Unknown))
        {
            Assert.Equal(row, await RowAsync(enough.Engine, await enough.Engine.PrepareAsync(sql, new PrepareOptions(), Ct)));
        }

        await using var less = await StartAsync(least - 1, assumed, AdoSourceBuilder.RowCountMode.Unknown);
        var refused = await Assert.ThrowsAsync<PlanningException>(() => less.Engine.PrepareAsync(sql, new PrepareOptions(), Ct).AsTask());
        Assert.Contains($"fetch about {least} rows from '", refused.Message, StringComparison.Ordinal);
        Assert.Contains(".sales, which is taken to have " + (assumed == 0 ? 1_000_000 : assumed), refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Under a view's usual limit, which is what a table nobody has counted is taken to have, a join takes
    /// one such table of each database, or as many as the database joins itself.
    /// </summary>
    [Theory]
    [InlineData("SELECT p.id, s.part FROM main.people p JOIN warehouse.sales s ON s.id = p.id", 5)]
    [InlineData("SELECT p.id, s.part FROM main.people p JOIN (SELECT a.id, b.part FROM warehouse.sales a JOIN warehouse.sales b ON b.id = a.id) s ON s.id = p.id", 5)]
    [InlineData("SELECT a.id, b.part FROM plain.sales a JOIN plain.sales b ON b.id = a.id", null)]
    public async Task A_view_takes_one_table_of_unknown_size_from_each_database(string sql, int? rows)
    {
        await using var world = await StartAsync(0, counted: AdoSourceBuilder.RowCountMode.Unknown);
        var options = View(StandingViews.DefaultLocalJoinMaxRows);

        if (rows is not null)
        {
            await using var view = await world.Engine.MaterializeAsync(sql, options, Ct);
            Assert.Equal(rows, view.Count);
            return;
        }

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => world.Engine.MaterializeAsync(sql, options, Ct).AsTask());
        Assert.Equal(ChalkErrorCodes.CrossSourceJoinRefused, refused.Code);
        Assert.Contains("Nobody has counted plain.sales", refused.Message, StringComparison.Ordinal);
    }

    private const string OneRead = "SELECT s.id, s.part FROM main.people p JOIN plain.sales s ON s.id = p.id";

    /// <summary>
    /// A view needs no limit, and then has the engine's, which is none unless the host gives one. Its own
    /// replaces the engine's. The join fetches 1,000 rows, or a table nobody has counted.
    /// </summary>
    [Theory]
    [InlineData(0, 0, AdoSourceBuilder.RowCountMode.Unknown, true)]
    [InlineData(0, 0, AdoSourceBuilder.RowCountMode.Exact, true)]
    [InlineData(999, 0, AdoSourceBuilder.RowCountMode.Exact, false)]
    [InlineData(1_000, 0, AdoSourceBuilder.RowCountMode.Exact, true)]
    [InlineData(999, 1_000, AdoSourceBuilder.RowCountMode.Exact, true)]
    [InlineData(0, 999, AdoSourceBuilder.RowCountMode.Exact, false)]
    public async Task A_view_without_a_limit_has_the_engines(long engines, long views, AdoSourceBuilder.RowCountMode counted, bool runs)
    {
        await using var world = await StartAsync(engines, counted: counted);
        var prepared = await world.Engine.PrepareAsync(
            OneRead, new PrepareOptions { ResultKey = ["id"], JoinPolicy = new CrossSourceJoinPolicy { LocalJoinMaxRows = 9_000_000 } }, Ct);

        if (runs)
        {
            await using var view = await world.Engine.MaterializeAsync(OneRead, View(views), Ct);
            Assert.Equal(5, view.Count);
        }
        else
        {
            var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => world.Engine.MaterializeAsync(OneRead, View(views), Ct).AsTask());
            Assert.Equal(ChalkErrorCodes.CrossSourceJoinRefused, refused.Code);
        }

        // One made from a prepared statement takes it as it was planned, unless it has a limit of its own.
        if (views == 0)
        {
            await using var view = await world.Engine.MaterializeAsync(prepared, View(0), Ct);
            Assert.Equal(5, view.Count);
        }
        else
        {
            await Assert.ThrowsAsync<ArgumentException>(() => world.Engine.MaterializeAsync(prepared, View(views), Ct).AsTask());
        }
    }

    /// <summary>What a view reads is bounded by the bytes it may keep, so none is needed to be safe.</summary>
    [Fact]
    public async Task A_view_without_a_limit_stops_reading_at_its_budget()
    {
        await using var world = await StartAsync(0, counted: AdoSourceBuilder.RowCountMode.Unknown);

        var refused = await Assert.ThrowsAsync<StandingViewException>(
            () => world.Engine.MaterializeAsync(OneRead, View(0, budget: 4 << 10), Ct).AsTask());

        Assert.Equal(ChalkErrorCodes.MemoryBudgetExceeded, refused.Code);
    }

    private static ViewOptions<Id, Part> View(long most, long budget = 64L << 20) => new()
    {
        Key = ["id"],
        LocalJoinMaxRows = most,
        StateBudget = budget,
        DatabaseReads = ViewDatabaseReads.WhenRefreshed,
        Map = static (in ViewRow row, out Id key, out Part value) =>
        {
            key = new Id { Value = row.GetInt32(0) };
            value = new Part { Value = row.GetInt32(1) };
        },
    };

    /// <summary>The engine's limit, the statement's own, which replaces it, and whether the statement runs.</summary>
    public static TheoryData<long, long, bool> Limits => new()
    {
        { 2_999, 0, false },
        { 3_000, 0, true },
        { 1, 3_000, true },
        { 3_000, 2_999, false },
    };

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task The_same_is_counted_through_a_data_source(long engines, long statements, bool runs)
    {
        await using var world = await StartAsync(engines);
        await using var source = world.Engine.AsDataSource(new ChalkDataSourceOptions { Prepare = Most(statements) });
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var command = new ChalkCommand(TwoDatabases, connection);

        if (runs)
        {
            Assert.Equal(2_000L, await command.ExecuteScalarAsync(Ct));
            return;
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => command.ExecuteScalarAsync(Ct));
        Assert.Contains("fetch about 3000 rows from 'warehouse'", refused.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Under an access policy that hides a column, the rows fetched are the same ones.</summary>
    [Theory]
    [MemberData(nameof(Limits))]
    public async Task And_under_an_access_policy(long engines, long statements, bool runs)
    {
        await using var world = await StartAsync(engines, policy: new TableEntitlementDescriptor
        {
            Columns = [new() { Column = 1, Rules = [new() { When = "id = @ctx.own", Then = Disclosure.Full }] }],
        });
        var caller = new RequestContext { Scalars = new Dictionary<string, object?> { ["own"] = 7 } };

        Task<EntitledQuery> Prepare() => world.Engine.WithEntitlements(new EntitlementsOptions())
            .PrepareAsync("SELECT COUNT(*) AS n, COUNT(a.part) AS mine FROM warehouse.sales a JOIN branch.sales b ON b.id = a.id", caller, Most(statements), Ct)
            .AsTask();

        if (runs)
        {
            Assert.Equal("2000|1", await RowAsync(world.Engine, (await Prepare()).Query));
            return;
        }

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(Prepare);
        Assert.Equal(ChalkErrorCodes.CrossSourceJoinRefused, refused.Code);
        Assert.Contains("fetch about 3000 rows from 'warehouse'", refused.Message, StringComparison.Ordinal);
    }

    private struct Id
    {
        public int Value;
    }

    private struct Part
    {
        public int Value;
    }

    private static PrepareOptions Most(long rows) =>
        new() { JoinPolicy = rows == 0 ? null : new CrossSourceJoinPolicy { LocalJoinMaxRows = rows } };

    private Task<World> StartAsync(
        long most,
        long assumed = 0,
        AdoSourceBuilder.RowCountMode counted = AdoSourceBuilder.RowCountMode.Exact,
        TableEntitlementDescriptor? policy = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return World.CreateAsync(
            sidecar,
            new CrossSourceJoinPolicy
            {
                LocalJoinMaxRows = most,
                UnknownRowCountAssumption = assumed,
                Pairs = [new SourcePairRule { Allowed = [JoinStrategy.Local] }],
            },
            counted,
            policy);
    }

    private static async Task<string> RowAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        var rows = new List<string>();
        await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>?)null, ct: Ct);
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch)
                    .Select(row => string.Join('|', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))));
            }
        }

        return Assert.Single(rows);
    }

    private sealed record Person(int Id, string Name);

    private sealed class Fixed(CrossSourceJoinPolicy policy) : ICrossSourceJoinPolicy
    {
        public CrossSourceJoinPolicy Build(CatalogContext catalog) => policy;
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly List<SqliteConnection> _databases = [];

        public ChalkEngine Engine { get; private set; } = null!;

        public static async Task<World> CreateAsync(
            SharedSidecar sidecar, CrossSourceJoinPolicy joins, AdoSourceBuilder.RowCountMode counted, TableEntitlementDescriptor? policy)
        {
            var world = new World();
            try
            {
                world.Engine = await ChalkEngine.CreateAsync(
                    new ChalkEngineOptions
                    {
                        Sources =
                        [
                            new PocoSourceBuilder("main")
                                .NamingPolicy(PocoNamingPolicy.SnakeCase)
                                .AddTable("people", [.. Enumerable.Range(1, 5).Select(i => new Person(i, $"p{i}"))])
                                .Build(),
                            world.Database("warehouse", 3_000, counted, AdoCapabilities.For(DialectProfiles.Sqlite), policy),
                            world.Database("branch", 2_000, counted, AdoCapabilities.For(DialectProfiles.Sqlite)),
                            world.Database("plain", 1_000, counted, null),
                        ],
                        Planner = sidecar.CreatePlanner(),
                        JoinPolicy = new Fixed(joins),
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

        private ISourceRuntime Database(
            string id, int rows, AdoSourceBuilder.RowCountMode counted, SourceCapabilities? can, TableEntitlementDescriptor? policy = null)
        {
            var text = $"Data Source=limit-{id}-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var held = new SqliteConnection(text);
            _databases.Add(held);
            held.Open();
            using (var create = held.CreateCommand())
            {
                create.CommandText =
                    $"""
                    CREATE TABLE sales (id INTEGER NOT NULL, part INTEGER NOT NULL);
                    WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {rows})
                    INSERT INTO sales SELECT i, i % 7 FROM n;
                    """;
                create.ExecuteNonQuery();
            }

            var source = new AdoSourceBuilder(id, () => new SqliteConnection(text), id)
                .Dialect(DialectProfiles.Sqlite)
                .RowCounts(counted)
                .DiscoverTables();
            source = policy is null ? source : source.Entitlement("sales", policy);
            return (can is null ? source : source.Capabilities(can)).Build();
        }
    }
}
