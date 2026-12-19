using System.Globalization;
using Akade.IndexedSet;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Sources.Akade.Tests;

/// <summary>
/// D393 over Akade: an ordered compound index answers a range over its whole tuple, which is a range
/// in key order compared column by column, so it declares lexicographic ranges and a keyset page
/// over it starts at its cursor. Forward pages and pages under a pinned tenant seek; a page read
/// backwards from its cursor is still answered, from the leading bound, because the index reads
/// backwards only to a lower bound.
/// </summary>
public sealed class AkadeKeysetSeekTests
{
    private const int Clients = 4;
    private const int PerClient = 5_000;
    private const int Page = 200;

    private sealed record Order(int Id, string Client, long Seq, int Tenant);

    private static readonly Order[] Orders =
    [
        .. Enumerable.Range(0, Clients * PerClient)
            // Not in key order, so nothing passes by being read in the order it was added.
            .Select(i => (i * 7_919) % (Clients * PerClient))
            .Select(i => new Order(i, $"c{i / PerClient}", i % PerClient, Tenant: i % 2)),
    ];

    /// <summary>
    /// A string component's CLR order is culture-aware, so an ordered key holding one is built and
    /// declared with ChalkQL's comparer for the whole tuple, as a string key alone is.
    /// </summary>
    private static IndexedSetSource<Order> Source() =>
        AkadeSource
            .From(
                "orders",
                Orders.ToIndexedSet(x => x.Id)
                    .WithRangeIndex(x => (x.Client, x.Seq), ChalkComparers.For<(string, long)>())
                    .WithRangeIndex(x => (x.Tenant, x.Client, x.Seq), ChalkComparers.For<(int, string, long)>())
                    .WithIndex(x => (x.Client, x.Tenant))
                    .Build())
            .TableName("orders")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .Comparer(x => (x.Client, x.Seq), ChalkComparers.For<(string, long)>())
            .Comparer(x => (x.Tenant, x.Client, x.Seq), ChalkComparers.For<(int, string, long)>())
            .Build();

    [Fact]
    public void An_ordered_compound_index_declares_lexicographic_ranges_and_a_hash_one_does_not()
    {
        var indexes = Source().DescribeSchema().Tables.Single().Indexes
            .ToDictionary(index => index.Name, StringComparer.Ordinal);

        Assert.True(indexes["x => (x.Client, x.Seq)"].LexicographicRanges);
        Assert.True(indexes["x => (x.Tenant, x.Client, x.Seq)"].LexicographicRanges);
        Assert.False(indexes["x => (x.Client, x.Tenant)"].LexicographicRanges);
    }

    [Fact]
    public async Task Forward_pages_join_up_and_start_at_their_cursor()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Engine.PrepareAsync(
            $"SELECT client, seq FROM orders ORDER BY client, seq LIMIT {Page}");
        var next = await fixture.Engine.PrepareAsync(
            $"SELECT client, seq FROM orders WHERE (client, seq) > (?, ?) ORDER BY client, seq LIMIT {Page}");
        Assert.True(IsLexicographic(next.Plan), "the page's lookup starts at its cursor");

        var seen = new List<(string, long)>();
        var (page, _) = await fixture.PageAsync(first, []);
        while (page.Count > 0 && seen.Count <= Orders.Length)
        {
            seen.AddRange(page);
            var (client, seq) = page[^1];
            (page, _) = await fixture.PageAsync(next, [client, seq]);
        }

        Assert.Equal(
            Orders.OrderBy(o => o.Client, StringComparer.Ordinal).ThenBy(o => o.Seq).Select(o => (o.Client, o.Seq)),
            seen);
    }

    /// <summary>A cursor 4 000 rows into a client of 5 000 reads about a page, not the 4 000 before it.</summary>
    [Fact]
    public async Task A_page_deep_in_a_client_reads_about_a_page()
    {
        await using var fixture = await Fixture.CreateAsync();
        var next = await fixture.Engine.PrepareAsync(
            $"SELECT client, seq FROM orders WHERE (client, seq) > (?, ?) ORDER BY client, seq LIMIT {Page}");

        var (rows, scanned) = await fixture.PageAsync(next, ["c2", 4_000L]);

        Assert.Equal(Enumerable.Range(4_001, Page).Select(i => ("c2", (long)i)), rows);
        Assert.InRange(scanned, Page, 4 * Page);
    }

    [Fact]
    public async Task Pages_under_a_pinned_tenant_join_up_and_stay_in_it()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Engine.PrepareAsync(
            $"SELECT client, seq FROM orders WHERE tenant = ? ORDER BY tenant, client, seq LIMIT {Page}");
        var next = await fixture.Engine.PrepareAsync(
            "SELECT client, seq FROM orders WHERE tenant = ? AND (client, seq) > (?, ?)"
                + $" ORDER BY tenant, client, seq LIMIT {Page}");
        Assert.True(IsLexicographic(next.Plan), "the page's lookup starts at its cursor");

        var seen = new List<(string, long)>();
        var (page, _) = await fixture.PageAsync(first, [1]);
        while (page.Count > 0 && seen.Count <= Orders.Length)
        {
            seen.AddRange(page);
            var (client, seq) = page[^1];
            (page, _) = await fixture.PageAsync(next, [1, client, seq]);
        }

        Assert.Equal(
            Orders.Where(o => o.Tenant == 1)
                .OrderBy(o => o.Client, StringComparer.Ordinal)
                .ThenBy(o => o.Seq)
                .Select(o => (o.Client, o.Seq)),
            seen);
    }

    /// <summary>
    /// Relay's <c>last</c>/<c>before</c>: the index cannot be read backwards from an upper bound, so
    /// the page does not seek its cursor, but it is answered, and answered right.
    /// </summary>
    [Fact]
    public async Task A_backward_page_is_answered_without_the_seek()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.Engine.PrepareAsync(
            $"SELECT client, seq FROM orders WHERE (client, seq) < (?, ?) ORDER BY client DESC, seq DESC LIMIT {Page}");

        var (rows, _) = await fixture.PageAsync(before, ["c2", 1_000L]);

        Assert.Equal(Enumerable.Range(0, Page).Select(i => ("c2", 999L - i)), rows);
    }

    private static bool IsLexicographic(Plan plan) =>
        PlanWalker.Rels(plan.Root).Any(r =>
            r.KindCase == Rel.KindOneofCase.IndexLookup && r.IndexLookup.Ranges.Any(range => range.Lexicographic));

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PlannerProcess _sidecar;

        private Fixture(PlannerProcess sidecar, ChalkEngine engine)
        {
            _sidecar = sidecar;
            Engine = engine;
        }

        public ChalkEngine Engine { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var sidecar = await PlannerProcess.StartAsync();
            try
            {
                var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
                {
                    ContextId = "akade-keyset",
                    Sources = [Source()],
                    Planner = sidecar.CreatePlanner(),
                });

                return new Fixture(sidecar, engine);
            }
            catch
            {
                await sidecar.DisposeAsync();
                throw;
            }
        }

        public async Task<(List<(string, long)> Rows, long Scanned)> PageAsync(
            PreparedQuery query, IReadOnlyList<object?> parameters)
        {
            var rows = new List<(string, long)>();
            await using var execution = await Engine.ExecuteAsync(query, parameters);
            await foreach (var batch in execution.Batches)
            {
                using (batch)
                {
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(r =>
                        ((string)r[0]!, Convert.ToInt64(r[1], CultureInfo.InvariantCulture))));
                }
            }

            return (rows, execution.Stats.RowsScanned);
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            await _sidecar.DisposeAsync();
        }
    }
}
