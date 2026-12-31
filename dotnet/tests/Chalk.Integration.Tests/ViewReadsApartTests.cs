using System.Data.Common;
using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Incremental;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;
using Disclosure = Chalk.Entitlements.Disclosure;
using Field = Apache.Arrow.Field;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using Schema = Apache.Arrow.Schema;
using SourcePairRule = Chalk.Catalog.SourcePairRule;

namespace Chalk.Integration.Tests;

/// <summary>
/// A standing view keeps each read of a database as that read's own, however alike two reads are: both
/// sides of a join and every branch of a union, whose tables here have the same columns, over two
/// databases and over two tables of one. Kept as each other's they gave one table's values as the
/// other's, and past the mask of a policy.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ViewReadsApartTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every statement gives its key <c>k</c>, then two numbers; a NULL is written <c>-</c>.</summary>
    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a.id AS k, a.v AS v, b.v AS w FROM west.a a JOIN east.b b ON b.id = a.id",
            ["1|10|100", "2|20|200"]),
        ("SELECT b.id AS k, b.v AS v, a.v AS w FROM east.b b JOIN west.a a ON a.id = b.id",
            ["1|100|10", "2|200|20"]),
        ("SELECT b.id AS k, b.v AS v, a.v AS w FROM east.b b LEFT JOIN west.a a ON a.id = b.id",
            ["1|100|10", "2|200|20", "3|300|-"]),
        ("SELECT id AS k, v, 0 AS w FROM west.a UNION ALL SELECT id + 10, v, 1 FROM east.b",
            ["1|10|0", "2|20|0", "11|100|1", "12|200|1", "13|300|1"]),
        ("SELECT b.id AS k, b.v AS v, 0 AS w FROM east.b b WHERE b.id IN (SELECT a.id FROM west.a a WHERE a.v > 15)",
            ["2|200|0"]),
        // One side reads a column fewer than the other.
        ("SELECT a.id AS k, b.v AS v, 0 AS w FROM west.a a JOIN east.b b ON b.id = a.id",
            ["1|100|0", "2|200|0"]),
        // Two tables of one database, which the engine joins where nothing is sent.
        ("SELECT a.id AS k, a.v AS v, c.v AS w FROM west.a a JOIN west.c c ON c.id = a.id",
            ["1|10|1000", "2|20|2000"]),
        ("SELECT a.id AS k, b.v AS v, c.v AS w FROM west.a a JOIN east.b b ON b.id = a.id JOIN west.c c ON c.id = b.id",
            ["1|100|1000", "2|200|2000"]),
        // One table twice: two reads that are the same.
        ("SELECT x.id AS k, x.v AS v, y.v AS w FROM west.a x JOIN west.a y ON y.id = x.id + 1",
            ["1|10|20"]),
    ];

    public static TheoryData<ExecutionEngine, PushdownLevel, ViewMaintenance, int> Reads
    {
        get
        {
            var data = new TheoryData<ExecutionEngine, PushdownLevel, ViewMaintenance, int>();
            for (var i = 0; i < Statements.Length; i++)
            {
                data.Add(ExecutionEngine.Vectorised, PushdownLevel.Full, ViewMaintenance.Recompute, i);
                data.Add(ExecutionEngine.Vectorised, PushdownLevel.None, ViewMaintenance.Recompute, i);
                data.Add(ExecutionEngine.Reference, PushdownLevel.None, ViewMaintenance.Recompute, i);
                data.Add(ExecutionEngine.Vectorised, PushdownLevel.Full, ViewMaintenance.Incremental, i);
                data.Add(ExecutionEngine.Vectorised, PushdownLevel.None, ViewMaintenance.Incremental, i);
            }

            return data;
        }
    }

    /// <summary>The view gives the statement's rows, when it is made and again when it replays what it kept.</summary>
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task A_view_gives_its_statements_rows(
        ExecutionEngine executor, PushdownLevel pushdown, ViewMaintenance maintenance, int statement)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (sql, rows) = Statements[statement];
        await using var world = await World.CreateAsync(sidecar, executor);

        Assert.Equal(rows, await world.AnswerAsync(await world.Engine.PrepareAsync(sql, Prepare(pushdown), Ct)));

        await using var view = await world.Engine.MaterializeAsync(sql, Options(maintenance, pushdown), Ct);
        Assert.Equal(rows, Held(view));

        // A refresh that names neither database: each read is replayed, and nobody is asked.
        var (west, east) = (world.Opened("west"), world.Opened("east"));
        await world.Engine.RefreshAsync(r => r.Version(5), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(rows, Held(view));
        Assert.Equal((west, east), (world.Opened("west"), world.Opened("east")));
    }

    /// <summary>A refresh of one database has the view read that one again, and replay what it kept of the other.</summary>
    [Theory]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.Full, ViewMaintenance.Recompute)]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.None, ViewMaintenance.Recompute)]
    [InlineData(ExecutionEngine.Reference, PushdownLevel.None, ViewMaintenance.Recompute)]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.Full, ViewMaintenance.Incremental)]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.None, ViewMaintenance.Incremental)]
    public async Task A_refresh_of_one_database_reads_that_one_again(
        ExecutionEngine executor, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var world = await World.CreateAsync(sidecar, executor);
        await using var view = await world.Engine.MaterializeAsync(
            "SELECT a.id AS k, a.v AS v, b.v AS w FROM west.a a JOIN east.b b ON b.id = a.id", Options(maintenance, pushdown), Ct);
        world.Write("west", "UPDATE a SET v = v + 1");
        world.Write("east", "UPDATE b SET v = v + 1");

        await RefreshedAsync("east");
        Assert.Equal(["1|10|101", "2|20|201"], Held(view));
        Assert.Equal(["east 2", "west 1"], view.DatabaseReads.Select(r => $"{r.SourceId} {r.Reads}"));

        await RefreshedAsync("west");
        Assert.Equal(["1|11|101", "2|21|201"], Held(view));
        Assert.Equal(["east 2", "west 2"], view.DatabaseReads.Select(r => $"{r.SourceId} {r.Reads}"));
        Assert.Equal([3, 2], view.DatabaseReads.Select(r => r.Rows));

        async Task RefreshedAsync(string database)
        {
            await world.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source(database)), Ct);
            await view.UpdateAsync(Ct);
        }
    }

    /// <summary>
    /// Under a policy: <c>a.v</c> is shown as 0 or 1, and <c>b.v</c> as it is up to a thousand. Both masks
    /// are the engine's to apply, over what it read, so a read kept as the other's would show a value of
    /// <c>a</c> through the mask of <c>b</c>.
    /// </summary>
    [Theory]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.Full, ViewMaintenance.Recompute)]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.None, ViewMaintenance.Recompute)]
    [InlineData(ExecutionEngine.Reference, PushdownLevel.None, ViewMaintenance.Recompute)]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.Full, ViewMaintenance.Incremental)]
    [InlineData(ExecutionEngine.Vectorised, PushdownLevel.None, ViewMaintenance.Incremental)]
    public async Task Each_table_keeps_its_own_mask(
        ExecutionEngine executor, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var world = await World.CreateAsync(sidecar, executor, governed: true);
        var caller = new RequestContext { Scalars = new Dictionary<string, object?> { ["least"] = 0L } };
        foreach (var (sql, rows) in new (string, string[])[]
        {
            ("SELECT a.id AS k, a.v AS v, b.v AS w FROM west.a a JOIN east.b b ON b.id = a.id",
                ["1|0|100", "2|1|200"]),
            ("SELECT b.id AS k, b.v AS v, a.v AS w FROM east.b b LEFT JOIN west.a a ON a.id = b.id",
                ["1|100|0", "2|200|1", "3|300|-"]),
            ("SELECT id AS k, v, 0 AS w FROM west.a UNION ALL SELECT id + 10, v, 1 FROM east.b",
                ["1|0|0", "2|1|0", "11|100|1", "12|200|1", "13|300|1"]),
        })
        {
            var prepared = (await world.Engine.WithEntitlements(new EntitlementsOptions())
                .PrepareAsync(sql, caller, Prepare(pushdown), Ct)).Query;
            Assert.Equal(rows, await world.AnswerAsync(prepared));

            await using var view = await world.Engine.MaterializeAsync(prepared, Options(maintenance), Ct);
            Assert.Equal(rows, Held(view));
        }
    }

    /// <summary>
    /// One database's table grows until the statement is planned anew, with its joins in another order
    /// and so each read where the other was. The view reads again the one a refresh named, and replays
    /// the other wherever it now is.
    /// </summary>
    [Theory]
    [InlineData(ViewMaintenance.Recompute)]
    [InlineData(ViewMaintenance.Incremental)]
    public async Task A_new_plan_finds_each_read_where_it_moved_to(ViewMaintenance maintenance)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var world = await World.CreateAsync(sidecar, ExecutionEngine.Vectorised, counted: true);
        world.Write("east", $"{World.Numbers} INSERT INTO b SELECT i + 3, 0 FROM n WHERE i <= 5000");
        await world.Engine.RefreshAsync(ct: Ct);
        const string Sql = """
            SELECT a.id AS k, a.v AS v, b.v AS w
            FROM west.a a JOIN main.p p ON p.id = a.id JOIN east.b b ON b.id = p.id
            """;
        var prepared = await world.Engine.PrepareAsync(Sql, Prepare(PushdownLevel.Full), Ct);
        await using var view = await world.Engine.MaterializeAsync(prepared, Options(maintenance), Ct);
        Assert.Equal(["1|10|100", "2|20|200"], Held(view));
        var planned = prepared.Plan;

        world.Write("west", $"UPDATE a SET v = v + 1; {World.Numbers} INSERT INTO a SELECT i + 3, 0 FROM n");
        await world.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source("west")), Ct);
        await world.Engine.PlanAsync(Ct);
        await view.UpdateAsync(Ct);

        Assert.NotEqual(PlacesOf(planned), PlacesOf(prepared.Plan));
        Assert.Equal(["1|11|100", "2|21|200"], Held(view));
        Assert.Equal(["east 1", "west 2"], view.DatabaseReads.Select(r => $"{r.SourceId} {r.Reads}"));
    }

    /// <summary>
    /// What was kept for a query the new plan does not send is let go before the plan runs, so that it
    /// neither counts against the view's budget nor shows among what it keeps.
    /// </summary>
    [Fact]
    public async Task A_new_plan_lets_go_of_what_it_does_not_ask()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var world = await World.CreateAsync(sidecar, ExecutionEngine.Vectorised);
        using var reads = new ViewReads(world.Engine);
        var (old, stays, comes) = (Query("SELECT id FROM a"), Query("SELECT v FROM a"), Query("SELECT v, id FROM a"));

        reads.Runs(PlanOf(old, stays));
        reads.Begin(world.Engine.Stamp, long.MaxValue);
        ReadWhole(reads, Site(old), rows: 5);
        ReadWhole(reads, Site(stays), rows: 7);
        reads.Commit();
        Assert.Equal(12, Assert.Single(reads.Summary()).Rows);

        reads.Runs(PlanOf(comes, Query("SELECT v FROM a")));

        Assert.Equal(7, Assert.Single(reads.Summary()).Rows);
        reads.Begin(world.Engine.Stamp, long.MaxValue);
        Assert.Equal(7, Assert.Single(reads.Replay(Site(Query("SELECT v FROM a")), [])!.Batches).Length);
        Assert.Null(reads.Replay(Site(comes), []));
    }

    /// <summary>
    /// Two places of a plan that ask the same may read at the same time. Neither takes the other's
    /// batches, and what one of them read is kept, once.
    /// </summary>
    [Fact]
    public async Task Two_places_that_ask_the_same_may_read_at_once()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var world = await World.CreateAsync(sidecar, ExecutionEngine.Vectorised);
        using var reads = new ViewReads(world.Engine);
        var (one, two) = (Site(Query("SELECT v FROM a")), Site(Query("SELECT v FROM a")));

        reads.Begin(world.Engine.Stamp, long.MaxValue);
        Assert.Null(reads.Replay(one, []));
        Assert.Null(reads.Replay(two, []));
        Keep(reads, one, rows: 3);
        Keep(reads, two, rows: 3);
        Keep(reads, one, rows: 2);
        reads.Kept(one, []);
        Assert.Equal([3, 2], reads.Replay(Site(Query("SELECT v FROM a")), [])!.Batches.Select(b => b.Length));
        Keep(reads, two, rows: 2);
        reads.Kept(two, []);
        reads.Commit();

        Assert.Equal(5, Assert.Single(reads.Summary()).Rows);
    }

    private static RemoteQuery Query(string text) => new() { SourceId = "west", QueryText = text };

    private static ReadSite Site(RemoteQuery query) => new(query, "west", [("west", "a")]);

    private static Plan PlanOf(RemoteQuery left, RemoteQuery right) => new()
    {
        Root = new Rel { HashJoin = new HashJoin { Left = new Rel { RemoteQuery = left }, Right = new Rel { RemoteQuery = right } } },
    };

    private static void ReadWhole(ViewReads reads, ReadSite site, int rows)
    {
        Assert.Null(reads.Replay(site, []));
        Keep(reads, site, rows);
        reads.Kept(site, []);
    }

    private static void Keep(ViewReads reads, ReadSite site, int rows)
    {
        using var batch = new RecordBatch(
            new Schema.Builder().Field(new Field("v", Int64Type.Default, nullable: false)).Build(),
            [new Int64Array.Builder().AppendRange(Enumerable.Range(0, rows).Select(i => (long)i)).Build()],
            rows);
        reads.Keep(site, [], batch);
    }

    /// <summary>The databases a plan reads, in the order it has them.</summary>
    private static string PlacesOf(Plan plan) => string.Join(
        ' ',
        PlanWalker.ExecutedRels(plan).Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).Select(r => r.RemoteQuery.SourceId));

    private static PrepareOptions Prepare(PushdownLevel pushdown) => new()
    {
        Pushdown = pushdown,
        JoinPolicy = new CrossSourceJoinPolicy
        {
            Pairs = [new SourcePairRule { Allowed = [JoinStrategy.Local], Preferred = JoinStrategy.Local }],
        },
    };

    private static ViewOptions<long, Pair> Options(ViewMaintenance maintenance, PushdownLevel? pushdown = null) => new()
    {
        Key = ["k"],
        Maintenance = maintenance,
        DatabaseReads = ViewDatabaseReads.WhenRefreshed,
        Prepare = pushdown is { } level ? new PrepareOptions { Pushdown = level } : null,
        Map = static (in ViewRow row, out long key, out Pair value) =>
        {
            key = Number(row.GetValue(0))!.Value;
            value = new Pair { V = Number(row.GetValue(1)), W = Number(row.GetValue(2)) };
        },
    };

    private static long? Number(object? value) => value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static string Text(long key, long? v, long? w) =>
        string.Create(CultureInfo.InvariantCulture, $"{key}|{(object?)v ?? "-"}|{(object?)w ?? "-"}");

    private static string[] Held(StandingView<long, Pair> view)
    {
        var rows = new Rows();
        var cursor = ViewCursor.Start;
        Assert.Equal(DrainOutcome.Complete, view.Drain(ref cursor, rows));
        return [.. rows.Held.Select(r => Text(r.Key, r.Value.V, r.Value.W))];
    }

    private sealed record Place(int Id);

    private struct Pair
    {
        public long? V;
        public long? W;
    }

    private sealed class Rows : IViewSink<long, Pair>
    {
        public SortedDictionary<long, Pair> Held { get; } = [];

        public void Reset() => Held.Clear();

        public void Upsert(in long key, in Pair row) => Held[key] = row;

        public void Delete(in long key) => Held.Remove(key);

        public void Commit(long version, uint checksum)
        {
        }
    }

    /// <summary>Two SQLite databases in memory, whose tables have the same two columns.</summary>
    private sealed class World : IAsyncDisposable
    {
        /// <summary>What gives <c>n</c>, the numbers from 1 to 50,000, to the statement after it.</summary>
        public const string Numbers = "WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000)";

        private readonly Dictionary<string, SqliteConnection> _databases = [];
        private readonly Dictionary<string, int> _opened = new() { ["west"] = 0, ["east"] = 0 };

        public ChalkEngine Engine { get; private set; } = null!;

        /// <summary>The connections the engine has opened to a database: one a round trip.</summary>
        public int Opened(string database)
        {
            lock (_opened)
            {
                return _opened[database];
            }
        }

        public static async Task<World> CreateAsync(SharedSidecar sidecar, ExecutionEngine executor, bool governed = false, bool counted = false)
        {
            var world = new World();
            world.Engine = await ChalkEngine.CreateAsync(
                new ChalkEngineOptions
                {
                    Sources =
                    [
                        world.Source(
                            "west",
                            """
                            CREATE TABLE a (id INTEGER NOT NULL PRIMARY KEY, v INTEGER NOT NULL);
                            INSERT INTO a VALUES (1, 10), (2, 20);
                            CREATE TABLE c (id INTEGER NOT NULL PRIMARY KEY, v INTEGER NOT NULL);
                            INSERT INTO c VALUES (1, 1000), (2, 2000);
                            """,
                            s => governed ? s.Entitlement("a", Masked("CASE WHEN v > 15 THEN 1 ELSE 0 END")).Entitlement("c", new()) : s,
                            counted),
                        world.Source(
                            "east",
                            """
                            CREATE TABLE b (id INTEGER NOT NULL PRIMARY KEY, v INTEGER NOT NULL);
                            INSERT INTO b VALUES (1, 100), (2, 200), (3, 300);
                            """,
                            s => governed ? s.Entitlement("b", Masked("CASE WHEN v > 1000 THEN 1000 ELSE v END")) : s,
                            counted),
                        new PocoSourceBuilder("desk")
                            .NamingPolicy(PocoNamingPolicy.SnakeCase)
                            .AddTable("p", [new Place(1), new Place(2), new Place(3)], t => t.UniqueKey(p => p.Id))
                            .Build(),
                    ],
                    Planner = sidecar.CreatePlanner(),
                    Execution = new ExecutionOptions { Engine = executor },
                },
                Ct);
            return world;
        }

        private static TableEntitlementDescriptor Masked(string mask) => new()
        {
            RowPredicate = "id > @ctx.least",
            Columns = [new() { Column = 1, Rules = [new() { When = "id > @ctx.least", Then = Disclosure.Masked }], Mask = mask }],
        };

        private ISourceRuntime Source(string id, string script, Func<AdoSourceBuilder, AdoSourceBuilder> more, bool counted)
        {
            var text = $"Data Source=views-apart-{id}-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var held = _databases[id] = new SqliteConnection(text);
            held.Open();
            Write(id, script);
            DbConnection Connect()
            {
                lock (_opened)
                {
                    _opened[id]++;
                }

                return new SqliteConnection(text);
            }

            return more(new AdoSourceBuilder(id, Connect, id)
                .Dialect(DialectProfiles.Sqlite)
                .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
                .RowCounts(counted ? AdoSourceBuilder.RowCountMode.Exact : AdoSourceBuilder.RowCountMode.Unknown)
                .DiscoverTables()).Build();
        }

        /// <summary>Changes a database behind the engine's back.</summary>
        public void Write(string database, string sql)
        {
            using var command = _databases[database].CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public async Task<string[]> AnswerAsync(PreparedQuery prepared)
        {
            var rows = new List<(long Key, long? V, long? W)>();
            await using var run = await Engine.ExecuteAsync(prepared, ct: Ct);
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(BatchReader.ToRows(batch).Select(r => (Number(r[0])!.Value, Number(r[1]), Number(r[2]))));
                }
            }

            return [.. rows.OrderBy(r => r.Key).Select(r => Text(r.Key, r.V, r.W))];
        }

        public async ValueTask DisposeAsync()
        {
            if (Engine is not null)
            {
                await Engine.DisposeAsync();
            }

            foreach (var database in _databases.Values)
            {
                database.Dispose();
            }
        }
    }
}
