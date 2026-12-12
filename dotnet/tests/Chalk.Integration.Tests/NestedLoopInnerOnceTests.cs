using System.Data.Common;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// A nested loop reads its inner side once and holds it, as a hash join holds its build side, so a
/// database query on that side is a plan, fetched once (D384, design 85). Until D384 the planner refused
/// it after the search and the client refused it again (I-IR-20), whatever the join: EF Core's
/// <c>DefaultIfEmpty</c>, a cross join beside a window function (F320), and a cross-source join on a
/// comparison with a selective local side (F33). Over SQLite through ADO.NET, with every query the
/// database is sent recorded, and an in-process table beside it; the local-join guardrail is what may
/// still refuse one.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class NestedLoopInnerOnceTests(SharedSidecar sidecar) : IDisposable
{
    private const string Schema = """
        CREATE TABLE "Customers" ("CustomerID" TEXT NOT NULL PRIMARY KEY, "City" TEXT);
        CREATE TABLE "Orders" ("OrderID" INTEGER NOT NULL PRIMARY KEY, "CustomerID" TEXT, "Amount" INTEGER NOT NULL);
        INSERT INTO "Customers" VALUES ('A', 'Berlin'), ('B', 'Paris'), ('C', NULL);
        INSERT INTO "Orders" VALUES (1, 'A', 10), (2, 'A', 20), (3, 'B', 30), (4, NULL, 40), (5, 'C', 50)
        """;

    private sealed record Floor(int Id, int Level);

    private static readonly Floor[] Floors = [new(1, 25), new(2, 45)];

    private readonly List<DbConnection> _open = [];
    private readonly List<string> _sent = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// EF Core's <c>DefaultIfEmpty</c>: one row of nothing, left joined on <c>TRUE</c> to a filtered table. The
    /// table is fetched once, and an empty one gives the one row of NULLs.
    /// </summary>
    [Fact]
    public async Task A_left_join_on_true_to_a_database_query_fetches_it_once()
    {
        await using var engine = await EngineAsync();
        const string DefaultIfEmpty = """
            SELECT "o0"."OrderID" FROM (SELECT 1 AS "x") AS "e"
            LEFT JOIN (SELECT "o"."OrderID" FROM db."Orders" AS "o" WHERE "o"."OrderID" > {0}) AS "o0" ON TRUE
            """;

        var some = await RunAsync(engine, string.Format(DefaultIfEmpty, 3));
        Assert.True(some.NestedLoopOverAFetch);
        Assert.Equal(["4", "5"], Sorted(some.Rows));
        Assert.Equal(1, Fetches("Orders"));

        var none = await RunAsync(engine, string.Format(DefaultIfEmpty, 99));
        Assert.Equal([""], none.Rows);
        Assert.Equal(1, Fetches("Orders"));
    }

    /// <summary>
    /// A cross join beside a window function SQLite is not sent: the join stays in ChalkQL, a nested loop with
    /// a database query on its inner side, and each table is fetched once.
    /// </summary>
    [Fact]
    public async Task A_cross_join_beside_a_window_fetches_each_table_once()
    {
        await using var engine = await EngineAsync();

        var run = await RunAsync(engine, """
            SELECT "c"."CustomerID", "t"."OrderID" FROM db."Customers" AS "c"
            CROSS JOIN (SELECT "OrderID", ROW_NUMBER() OVER (ORDER BY "OrderID") AS "rn" FROM db."Orders") AS "t"
            WHERE "t"."rn" <= 2
            """);

        Assert.True(run.NestedLoopOverAFetch);
        Assert.Equal(["A|1", "A|2", "B|1", "B|2", "C|1", "C|2"], Sorted(run.Rows));
        Assert.Equal(1, Fetches("Customers"));
        Assert.Equal(1, Fetches("Orders"));
    }

    /// <summary>
    /// A cross-source left join on a comparison, its in-process side narrowed to a row: the database's table
    /// sits on the nested loop's inner side and is fetched once (F33).
    /// </summary>
    [Fact]
    public async Task A_cross_source_comparison_join_fetches_the_database_once()
    {
        await using var engine = await EngineAsync();

        var one = await RunAsync(engine, """
            SELECT "f"."Id", "o"."OrderID" FROM main.floors AS "f"
            LEFT JOIN db."Orders" AS "o" ON "o"."Amount" > "f"."Level"
            WHERE "f"."Id" = 1
            """);
        Assert.True(one.NestedLoopOverAFetch);
        Assert.Equal(["1|3", "1|4", "1|5"], Sorted(one.Rows));
        Assert.Equal(1, Fetches("Orders"));
    }

    /// <summary>The guardrail still refuses a nested loop whose fetched sides pass the policy's cap (D104).</summary>
    [Fact]
    public async Task The_guardrail_refuses_a_nested_loop_that_would_fetch_too_much()
    {
        await using var engine = await EngineAsync();

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => engine.PrepareAsync(
            """
            SELECT "f"."Id", "o"."OrderID" FROM main.floors AS "f"
            LEFT JOIN db."Orders" AS "o" ON "o"."Amount" > "f"."Level"
            """,
            new PrepareOptions { JoinPolicy = new Chalk.Catalog.CrossSourceJoinPolicy { LocalJoinMaxRows = 2 } },
            Ct).AsTask());

        Assert.Equal(ChalkErrorCodes.CrossSourceJoinRefused, refused.Code);
        Assert.Contains("local_join_max_rows is 2", refused.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        foreach (var connection in _open)
        {
            connection.Dispose();
        }
    }

    /// <summary>The queries sent since the statement was prepared that read <paramref name="table"/>.</summary>
    private int Fetches(string table)
    {
        lock (_sent)
        {
            return _sent.Count(sql => sql.Contains($"FROM \"{table}\"", StringComparison.Ordinal));
        }
    }

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        var connectionString = $"Data Source=chalk-nested-loop-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keepAlive = new SqliteConnection(connectionString);
        keepAlive.Open();
        _open.Add(keepAlive);
        foreach (var statement in Schema.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var command = keepAlive.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        var database = new AdoSourceBuilder("db", () => new CapturingConnection(new SqliteConnection(connectionString), _sent), "db")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables()
            .Build();
        var floors = new PocoSourceBuilder("mem")
            .AddTable("floors", Floors, t => t.UniqueKey(f => f.Id))
            .Build();
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [database, floors], Planner = sidecar.CreatePlanner() }, Ct);
    }

    private sealed record Run(List<string> Rows, bool NestedLoopOverAFetch);

    /// <summary>Prepares and runs a statement, recording only the queries its run sends.</summary>
    private async Task<Run> RunAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: Ct);
        lock (_sent)
        {
            _sent.Clear();
        }

        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows().Select(row => string.Join("|", row.Select(value => Convert.ToString(value)))));
            }
        }

        var nested = PlanWalker.Rels(prepared.Plan.Root).Any(rel =>
            rel.KindCase == Rel.KindOneofCase.NestedLoopJoin
            && PlanWalker.Rels(rel.NestedLoopJoin.Right).Any(inner => inner.KindCase == Rel.KindOneofCase.RemoteQuery));
        return new Run(rows, nested);
    }

    private static List<string> Sorted(List<string> rows) => [.. rows.Order(StringComparer.Ordinal)];
}
