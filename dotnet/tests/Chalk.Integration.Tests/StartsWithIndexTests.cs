using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// Design 88 §5: <c>STARTS_WITH(col, p)</c> over an in-process table is answered from an index on
/// <c>col</c>, ordered or prefix, as <c>col LIKE 'p%'</c> is. A literal prefix's <c>%</c>,
/// <c>_</c> and backslash match themselves, and a parameter's value is a prefix the lookup
/// re-checks. Every answer is the one the same table answers with no index.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class StartsWithIndexTests(SharedSidecar sidecar)
{
    private sealed record Item(int Id, string Sku);

    // The awkward ones, among enough others that a lookup is worth more than reading them all.
    private static readonly Item[] Rows =
    [
        new(1, "KB_1"), new(2, "KBx2"), new(3, "KB%3"), new(4, "kb_4"), new(5, "KB\\5"),
        new(6, "K"), new(7, ""), new(8, "KB"), new(9, "LB_9"), new(10, "KB_10"),
        .. Enumerable.Range(100, 4000).Select(i => new Item(i, "X" + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture))),
    ];

    private static readonly string[] Prefixes = ["KB_", "KB%", "KB\\", "KB", "K", "", "kb", "Z", "KB_1"];

    // A PREFIX index is a structure a host supplies; the planner's tests cover it over the corpus.
    public static TheoryData<IndexKind> Kinds() => [IndexKind.Ordered];

    /// <summary>The control: a prefix LIKE over the same table takes the same index.</summary>
    [Fact]
    public async Task A_prefix_like_over_the_same_table_takes_the_index()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var indexed = await EngineAsync("control", Table(IndexKind.Ordered));
        var prepared = await indexed.PrepareAsync(
            "SELECT id FROM items WHERE sku LIKE 'KB%'", ct: TestContext.Current.CancellationToken);
        Assert.True(PlanWalker.Has(prepared.Plan, Rel.KindOneofCase.IndexLookup));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_literal_prefix_is_answered_from_the_index_as_with_none(IndexKind kind)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var plain = await EngineAsync("plain", Table(null));
        await using var indexed = await EngineAsync("indexed-" + kind, Table(kind));

        foreach (var prefix in Prefixes)
        {
            var sql = $"SELECT id FROM items WHERE STARTS_WITH(sku, '{prefix.Replace("'", "''", StringComparison.Ordinal)}')";
            // An empty prefix matches every row, and reading them all is the cheaper plan for it.
            var prepared = await indexed.PrepareAsync(sql, ct: ct);
            Assert.True(
                prefix.Length == 0 || PlanWalker.Has(prepared.Plan, Rel.KindOneofCase.IndexLookup),
                $"{kind}: {sql} reads no index");
            Assert.Equal(await IdsAsync(plain, sql, [], ct), await IdsAsync(indexed, sql, [], ct));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_parameter_prefix_is_answered_from_the_index_and_rechecked(IndexKind kind)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var plain = await EngineAsync("plain", Table(null));
        await using var indexed = await EngineAsync("indexed-" + kind, Table(kind));
        const string sql = "SELECT id FROM items WHERE STARTS_WITH(sku, CAST(? AS VARCHAR))";

        var prepared = await indexed.PrepareAsync(sql, ct: ct);
        Assert.True(PlanWalker.Has(prepared.Plan, Rel.KindOneofCase.IndexLookup), $"{kind}: the parameter reads no index");
        foreach (var prefix in Prefixes)
        {
            Assert.Equal(await IdsAsync(plain, sql, [prefix], ct), await IdsAsync(indexed, sql, [prefix], ct));
        }
    }

    private static ISourceRuntime Table(IndexKind? kind)
    {
        var builder = new PocoSourceBuilder("mem").NamingPolicy(PocoNamingPolicy.SnakeCase);
        builder = kind is { } k
            ? builder.AddTable("items", Rows, t => t.Index("ix_items_sku", k, unique: false, x => x.Sku))
            : builder.AddTable("items", Rows);
        return builder.Build();
    }

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "starts-with-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });

    private static async Task<List<int>> IdsAsync(
        ChalkEngine engine, string sql, IReadOnlyList<object?> parameters, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, parameters, ct: ct);
        var ids = new List<int>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                ids.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(r => Convert.ToInt32(r[0])));
            }
        }

        ids.Sort();
        return ids;
    }
}
