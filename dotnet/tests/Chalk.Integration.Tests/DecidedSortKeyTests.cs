using Chalk.Arrow;
using Chalk.Client;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests;

/// <summary>
/// A sort key the keys before it decide is dropped (design 84, D383), over tables clustered on their keys: EF
/// Core's collection projection, ordered by the parent's key and again by the child's copy of it, sorts nothing
/// and keeps each parent's children in clustered order; a left join ordered by the right column first keeps
/// both keys, and orders the unmatched rows by the left one; a unique key among the keys before decides the
/// rest.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DecidedSortKeyTests(SharedSidecar sidecar)
{
    private sealed record Parent(int Id, string Name);

    private sealed record Child(int ParentId, int Seq, string Label);

    // Parents 1 to 8 have three children each; 9 to 12 have none.
    private static readonly Parent[] Parents = [.. Enumerable.Range(1, 12).Select(i => new Parent(i, $"p{i}"))];

    private static readonly Child[] Children =
        [.. Enumerable.Range(1, 8).SelectMany(p => Enumerable.Range(1, 3).Select(s => new Child(p, s, $"c{p}.{s}")))];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// EF Core's collection projection: the child's copy of the parent's key adds nothing to the order, so the
    /// merge join's order is the answer's, with no sort, and each parent's children come in clustered order.
    /// </summary>
    [Fact]
    public async Task A_collection_ordered_by_its_parents_key_twice_is_not_sorted()
    {
        await using var engine = await EngineAsync();

        var (rows, plan) = await RunAsync(engine,
            "SELECT p.Id, c.Seq, c.ParentId FROM (SELECT Id FROM parents WHERE Id < 100 ORDER BY Id FETCH FIRST 10 ROWS ONLY) AS p "
            + "LEFT JOIN children AS c ON p.Id = c.ParentId ORDER BY p.Id, c.ParentId");

        var expected = Parents.Take(10)
            .SelectMany(p => Children.Where(c => c.ParentId == p.Id) is var cs && cs.Any()
                ? cs.Select(c => R(p.Id, (int?)c.Seq, (int?)c.ParentId))
                : [R(p.Id, null, null)])
            .ToList();
        Assert.Equal(expected, rows);
        Assert.DoesNotContain("Sort", plan, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ordered by the right column first, a left join keeps both keys: every unmatched row has the right column
    /// NULL, so only the left column orders them.
    /// </summary>
    [Fact]
    public async Task A_left_join_ordered_by_its_right_column_first_keeps_the_left_column()
    {
        await using var engine = await EngineAsync();

        var (rows, _) = await RunAsync(engine,
            "SELECT c.ParentId, p.Id FROM parents AS p LEFT JOIN children AS c ON p.Id = c.ParentId AND c.Seq = 1 "
            + "ORDER BY c.ParentId, p.Id");

        Assert.Equal(
            [.. Enumerable.Range(1, 8).Select(i => R(i, i)), .. Enumerable.Range(9, 4).Select(i => R(null, i))],
            rows);
    }

    /// <summary>A unique key among the keys before decides every later key, so a scan in key order is not sorted.</summary>
    [Fact]
    public async Task A_unique_key_decides_the_keys_after_it()
    {
        await using var engine = await EngineAsync();

        var (rows, plan) = await RunAsync(engine, "SELECT Id, Name FROM parents ORDER BY Id, Name");

        Assert.Equal([.. Parents.Select(p => R(p.Id, p.Name))], rows);
        Assert.DoesNotContain("Sort", plan, StringComparison.Ordinal);
    }

    private static object?[] R(params object?[] values) => values;

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("mem")
            .AddTable("parents", Parents, t => t.OrderedBy(p => p.Id).UniqueKey(p => p.Id))
            .AddTable("children", Children, t => t.OrderedBy(c => c.ParentId).ThenBy(c => c.Seq).UniqueKey(c => c.ParentId, c => c.Seq))
            .Build();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    private static async Task<(List<object?[]> Rows, string Plan)> RunAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, new PrepareOptions { IncludePlanText = true }, Ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var rows = new List<object?[]>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        var physical = prepared.PlanText ?? string.Empty;
        var start = physical.IndexOf("-- physical", StringComparison.Ordinal);
        return (rows, start < 0 ? physical : physical[start..]);
    }
}
