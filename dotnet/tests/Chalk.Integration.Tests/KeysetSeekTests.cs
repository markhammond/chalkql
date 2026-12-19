using System.Globalization;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// D393 (design 90): a keyset page over an in-process index starts at its cursor. Every way a page is
/// written — forwards, backwards as a Relay <c>last</c>/<c>before</c> page asks, in a mixed order over
/// an index that descends, and under a pinned tenant — walks the whole ordered list with nothing
/// skipped and nothing twice, and a page deep in one client reads about a page of rows, where it used
/// to read every row of that client before the cursor.
/// </summary>
public sealed class KeysetSeekTests(SharedSidecar sidecar, ITestOutputHelper output) : IClassFixture<SharedSidecar>
{
    private const int Clients = 4;
    private const int PerClient = 5_000;
    private const int Page = 200;

    public sealed record Order(string Client, long Id, int Tenant);

    private static readonly Order[] Orders =
    [
        .. Enumerable.Range(0, Clients * PerClient)
            // Not in key order, so nothing passes by being read in the order it was added.
            .Select(i => (i * 7_919) % (Clients * PerClient))
            .Select(i => new Order($"c{i / PerClient}", i % PerClient, Tenant: i % 2)),
    ];

    [Fact]
    public async Task Forward_pages_join_up_and_start_at_their_cursor()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var first = await engine.PrepareAsync(
            $"SELECT client, id FROM orders ORDER BY client, id LIMIT {Page}", ct: ct);
        var next = await engine.PrepareAsync(
            $"SELECT client, id FROM orders WHERE (client, id) > (?, ?) ORDER BY client, id LIMIT {Page}", ct: ct);
        Assert.True(IsLexicographic(next.Plan), "the page's lookup starts at its cursor");

        var seen = await WalkAsync(engine, first, next, ct);

        Assert.Equal(
            Orders.OrderBy(o => o.Client, StringComparer.Ordinal).ThenBy(o => o.Id).Select(Key),
            seen);
    }

    /// <summary>
    /// A cursor 4 000 rows into a client of 5 000: the page reads from the cursor. Read from the
    /// client's first row, as before, it scanned 5 220 rows to keep 200.
    /// </summary>
    [Fact]
    public async Task A_page_deep_in_a_client_reads_about_a_page()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var next = await engine.PrepareAsync(
            $"SELECT client, id FROM orders WHERE (client, id) > (?, ?) ORDER BY client, id LIMIT {Page}", ct: ct);
        var (rows, scanned) = await PageAsync(engine, next, ["c2", 4_000L], ct);

        output.WriteLine($"a page of {Page} at (c2, 4000) scanned {scanned} rows");
        Assert.Equal(Enumerable.Range(4_001, Page).Select(i => ("c2", (long)i)), rows);
        Assert.InRange(scanned, Page, 4 * Page);
    }

    /// <summary>
    /// A leading bound written beside the row at the cursor's first value, <c>client &gt;= @c</c>, as a
    /// host writing the comparisons out often keeps it: the range already holds it, so the page still
    /// starts at its cursor, in one direction and in the mixed order.
    /// </summary>
    [Theory]
    [InlineData(
        "SELECT client, id FROM orders WHERE client >= @c AND (client, id) > (@c, @i) ORDER BY client, id LIMIT 200",
        false)]
    [InlineData(
        "SELECT client, id FROM orders_mixed WHERE client >= @c AND (client, @i) > (@c, id) ORDER BY client, id DESC LIMIT 200",
        true)]
    public async Task A_leading_bound_beside_the_row_still_starts_at_the_cursor(string sql, bool mixed)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var next = await engine.PrepareAsync(sql, ct: ct);
        Assert.True(IsLexicographic(next.Plan), "the page's lookup starts at its cursor");

        // @c, then @i: the parameters in the order they are first written.
        var (rows, scanned) = await PageAsync(engine, next, ["c2", 4_000L], ct);

        var expected = mixed
            ? Enumerable.Range(0, Page).Select(i => ("c2", 3_999L - i))
            : Enumerable.Range(4_001, Page).Select(i => ("c2", (long)i));
        Assert.Equal(expected, rows);
        Assert.InRange(scanned, Page, 4 * Page);
    }

    [Fact]
    public async Task Backward_pages_join_up_and_read_back_from_their_cursor()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var last = await engine.PrepareAsync(
            $"SELECT client, id FROM orders ORDER BY client DESC, id DESC LIMIT {Page}", ct: ct);
        var before = await engine.PrepareAsync(
            $"SELECT client, id FROM orders WHERE (client, id) < (?, ?) ORDER BY client DESC, id DESC LIMIT {Page}",
            ct: ct);
        Assert.True(IsLexicographic(before.Plan), "the page's lookup reads back from its cursor");

        var seen = await WalkAsync(engine, last, before, ct);

        Assert.Equal(
            Orders.OrderByDescending(o => o.Client, StringComparer.Ordinal).ThenByDescending(o => o.Id).Select(Key),
            seen);
    }

    /// <summary>
    /// <c>ORDER BY client, id DESC</c>, paged with the row written the other way round for the
    /// descending column, over an index whose second column descends.
    /// </summary>
    [Fact]
    public async Task Mixed_order_pages_join_up_over_an_index_that_descends()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var first = await engine.PrepareAsync(
            $"SELECT client, id FROM orders_mixed ORDER BY client, id DESC LIMIT {Page}", ct: ct);
        var next = await engine.PrepareAsync(
            $"SELECT client, id FROM orders_mixed WHERE (client, @i) > (@c, id) ORDER BY client, id DESC LIMIT {Page}",
            ct: ct);
        Assert.True(IsLexicographic(next.Plan), "the page's lookup starts at its cursor");

        // The parameters are positional in the order they are written: @i, then @c.
        var seen = await WalkAsync(engine, first, next, ct, (client, id) => [id, client]);

        Assert.Equal(
            Orders.OrderBy(o => o.Client, StringComparer.Ordinal).ThenByDescending(o => o.Id).Select(Key),
            seen);
    }

    /// <summary>A tenant pinned in front of the row: every page stays in the tenant.</summary>
    [Fact]
    public async Task Pages_under_a_pinned_tenant_join_up_and_stay_in_it()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync();

        var first = await engine.PrepareAsync(
            $"SELECT client, id FROM orders_by_tenant WHERE tenant = ? ORDER BY tenant, client, id LIMIT {Page}",
            ct: ct);
        var next = await engine.PrepareAsync(
            "SELECT client, id FROM orders_by_tenant WHERE tenant = ? AND (client, id) > (?, ?)"
                + $" ORDER BY tenant, client, id LIMIT {Page}",
            ct: ct);
        Assert.True(IsLexicographic(next.Plan), "the page's lookup starts at its cursor");

        var seen = new List<(string, long)>();
        var (page, _) = await PageAsync(engine, first, [1], ct);
        while (page.Count > 0 && seen.Count <= Orders.Length)
        {
            seen.AddRange(page);
            var (client, id) = page[^1];
            (page, _) = await PageAsync(engine, next, [1, client, id], ct);
        }

        Assert.Equal(
            Orders.Where(o => o.Tenant == 1).OrderBy(o => o.Client, StringComparer.Ordinal).ThenBy(o => o.Id).Select(Key),
            seen);
    }

    // ---- the scaffolding ----

    private static (string, long) Key(Order order) => (order.Client, order.Id);

    private static bool IsLexicographic(Plan plan) =>
        PlanWalker.Rels(plan.Root).Any(r =>
            r.KindCase == Rel.KindOneofCase.IndexLookup && r.IndexLookup.Ranges.Any(range => range.Lexicographic));

    private async Task<ChalkEngine> EngineAsync()
    {
        var source = new PocoSourceBuilder("mem")
            .AddTable("orders", Orders, t => t.UniqueIndex(o => o.Client, o => o.Id))
            .AddTable("orders_mixed", Orders, t => t.Index(
                "ix_orders_mixed",
                IndexKind.Ordered,
                unique: true,
                [SortDirection.AscNullsLast, SortDirection.DescNullsFirst],
                o => o.Client,
                o => o.Id))
            .AddTable("orders_by_tenant", Orders, t => t.UniqueIndex(o => o.Tenant, o => o.Client, o => o.Id))
            .Build();

        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = $"keyset-seek-{Guid.NewGuid():n}",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });
    }

    private static async Task<List<(string, long)>> WalkAsync(
        ChalkEngine engine,
        PreparedQuery first,
        PreparedQuery next,
        CancellationToken ct,
        Func<string, long, object?[]>? cursor = null)
    {
        cursor ??= (client, id) => [client, id];
        var seen = new List<(string, long)>();
        var (page, _) = await PageAsync(engine, first, [], ct);
        while (page.Count > 0 && seen.Count <= Orders.Length)
        {
            seen.AddRange(page);
            var (client, id) = page[^1];
            (page, _) = await PageAsync(engine, next, cursor(client, id), ct);
        }

        return seen;
    }

    private static async Task<(List<(string, long)> Rows, long Scanned)> PageAsync(
        ChalkEngine engine, PreparedQuery statement, IReadOnlyList<object?> parameters, CancellationToken ct)
    {
        var rows = new List<(string, long)>();
        await using var run = await engine.ExecuteAsync(statement, parameters, ct: ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(r =>
                    ((string)r[0]!, Convert.ToInt64(r[1], CultureInfo.InvariantCulture))));
            }
        }

        return (rows, run.Stats.RowsScanned);
    }
}
