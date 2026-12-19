using System.Globalization;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A page of one tenant's rows, from a table indexed both by tenant then key and by the key alone,
/// reads about a page of the tenant's own index: the lookup that pins the tenant is told how many
/// rows the limit right above it will pull. Without that it was costed for every row of the tenant,
/// reading the key's index and dropping the other tenants' rows looked cheaper, and a page of a rare
/// tenant read past most of the table to fill.
/// </summary>
public sealed class PinnedLookupRowGoalTests(SharedSidecar sidecar, ITestOutputHelper output) : IClassFixture<SharedSidecar>
{
    private const int Clients = 4;
    private const int PerClient = 5_000;
    private const int Page = 20;

    /// <summary>One row in 200 belongs to this tenant: 25 to each client, 100 in all.</summary>
    private const int Rare = 7;

    private const string ByTenant = "ix_orders_by_tenant";

    public sealed record Order(string Client, long Id, int Tenant, int Qty);

    private static readonly Order[] Orders =
    [
        .. Enumerable.Range(0, Clients * PerClient)
            // Not in key order, so nothing passes by being read in the order it was added.
            .Select(i => (i * 7_919) % (Clients * PerClient))
            .Select(i => new Order($"c{i / PerClient}", i % PerClient, Tenant: i % 200 == 0 ? Rare : 1, Qty: i % 13)),
    ];

    /// <summary>
    /// The tenant's first page: its first 20 rows in key order, client c0's ids 0, 200, … 3 800. Read
    /// from the key's own index, as before, it scanned 4 154 rows to keep 20; backwards, the same.
    /// </summary>
    [Fact]
    public async Task A_tenant_page_reads_about_a_page_of_its_own_index()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var page = await engine.PrepareAsync(
            $"SELECT client, id FROM orders WHERE tenant = ? ORDER BY tenant, client, id LIMIT {Page}", ct: ct);
        var lookup = Lookup(page.Plan);
        Assert.Equal(ByTenant, lookup.Index);
        Assert.Equal(Page, (int)lookup.RowGoal);
        Assert.False(lookup.Reverse);

        var (rows, scanned) = await RunAsync(engine, page, [Rare], ct);

        output.WriteLine($"a page of {Page} for tenant {Rare} scanned {scanned} rows");
        Assert.Equal(
            Enumerable.Range(0, Page).Select(i => new object?[] { "c0", 200L * i }),
            rows);
        Assert.InRange(scanned, Page, 4 * Page);
    }

    /// <summary>The same page from the other end: client c3's ids 4 800, 4 600, … 1 000.</summary>
    [Fact]
    public async Task A_tenant_page_read_backwards_reads_its_own_index_back()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var page = await engine.PrepareAsync(
            $"SELECT client, id FROM orders WHERE tenant = ? ORDER BY tenant DESC, client DESC, id DESC LIMIT {Page}",
            ct: ct);
        var lookup = Lookup(page.Plan);
        Assert.Equal(ByTenant, lookup.Index);
        Assert.Equal(Page, (int)lookup.RowGoal);
        Assert.True(lookup.Reverse);

        var (rows, scanned) = await RunAsync(engine, page, [Rare], ct);

        output.WriteLine($"a backward page of {Page} for tenant {Rare} scanned {scanned} rows");
        Assert.Equal(
            Enumerable.Range(0, Page).Select(i => new object?[] { "c3", 4_800L - (200L * i) }),
            rows);
        Assert.InRange(scanned, Page, 4 * Page);
    }

    /// <summary>
    /// Every column, the tenant written into the query, and the order given without it: the third
    /// page, rows 41 to 60 in key order, with each row's tenant and quantity.
    /// </summary>
    [Fact]
    public async Task Every_column_of_a_later_tenant_page_reads_its_own_index()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var page = await engine.PrepareAsync(
            $"SELECT * FROM orders WHERE tenant = {Rare} ORDER BY client, id LIMIT {Page} OFFSET {2 * Page}", ct: ct);
        var lookup = Lookup(page.Plan);
        Assert.Equal(ByTenant, lookup.Index);
        Assert.Equal(3 * Page, (int)lookup.RowGoal);

        var (rows, _) = await RunAsync(engine, page, [], ct);

        // The tenant has ids 0, 200, … 4 800 in every client, 25 each: rows 41 to 50 are client c1's
        // last ten, rows 51 to 60 client c2's first ten.
        Assert.Equal(
            [
                .. Enumerable.Range(15, 10).Select(k => Row("c1", 1, 200L * k)),
                .. Enumerable.Range(0, 10).Select(k => Row("c2", 2, 200L * k)),
            ],
            rows);

        static object?[] Row(string client, int clientNumber, long id) =>
            [client, id, Rare, (int)(((clientNumber * PerClient) + id) % 13)];
    }

    // ---- the scaffolding ----

    private static IndexLookup Lookup(Plan plan) =>
        Assert.Single(PlanWalker.Rels(plan.Root), r => r.KindCase == Rel.KindOneofCase.IndexLookup).IndexLookup;

    private async Task<ChalkEngine> EngineAsync()
    {
        var source = new PocoSourceBuilder("mem")
            .AddTable("orders", Orders, t => t
                .Index("ix_orders_by_key", IndexKind.Ordered, unique: true, o => o.Client, o => o.Id)
                .Index(ByTenant, IndexKind.Ordered, unique: true, o => o.Tenant, o => o.Client, o => o.Id))
            .Build();

        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = $"pinned-lookup-goal-{Guid.NewGuid():n}",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });
    }

    private static async Task<(List<object?[]> Rows, long Scanned)> RunAsync(
        ChalkEngine engine, PreparedQuery statement, IReadOnlyList<object?> parameters, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        await using var run = await engine.ExecuteAsync(statement, parameters, ct: ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(r =>
                    r.Select(v => v is long or int or string ? v : Convert.ToInt64(v, CultureInfo.InvariantCulture))
                        .ToArray<object?>()));
            }
        }

        return (rows, run.Stats.RowsScanned);
    }
}
