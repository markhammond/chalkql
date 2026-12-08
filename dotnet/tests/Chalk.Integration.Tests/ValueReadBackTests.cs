using Chalk.Arrow;
using Chalk.Client;
using Chalk.Incremental;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// Intervals and lists read back through ChalkQL's own readers as <c>ToDataTable</c> types their columns
/// (F306): a day-time interval a <see cref="TimeSpan"/>, a year-month one an <see cref="int"/> of months,
/// and a <c>LIST</c> an <c>object?[]</c> of its elements. Before, <c>ValueAt</c> gave a day-time interval
/// as its count of microseconds and threw on the other two.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ValueReadBackTests(SharedSidecar sidecar)
{
    private sealed record Basket(int Id, int[] Items, int[]? Spare);

    private struct Key
    {
        public int Id;
    }

    private struct Row
    {
        public int Count;
    }

    private static readonly Basket[] Baskets = [new(1, [7, 8], null), new(2, [], [5])];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// <c>ToRows</c> reads each interval and list as <c>ToDataTable</c> types the column: the value is
    /// of the column's type, and a list's elements are read as a column of the element type would be.
    /// </summary>
    [Fact]
    public async Task ToRows_reads_intervals_and_lists_as_ToDataTable_types_them()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        const string Sql =
            "SELECT INTERVAL '1 02:03:04' DAY TO SECOND AS days, INTERVAL '1-2' YEAR TO MONTH AS months, "
            + "ARRAY[1, 2] AS pair, items, spare FROM baskets ORDER BY id";

        var table = (await engine.PrepareAsync(Sql)).OutputSchema.ToDataTable();
        var rows = new List<object?[]>();
        await foreach (var batch in engine.QueryAsync(Sql, ct: Ct))
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        Assert.Equal([typeof(TimeSpan), typeof(int), typeof(object), typeof(object), typeof(object)],
            table.Columns.Cast<System.Data.DataColumn>().Select(c => c.DataType));
        Assert.Equal(new TimeSpan(1, 2, 3, 4), Assert.IsType<TimeSpan>(rows[0][0]));
        Assert.Equal(14, Assert.IsType<int>(rows[0][1]));
        Assert.Equal([1, 2], Assert.IsType<object?[]>(rows[0][2]));
        Assert.Equal([7, 8], Assert.IsType<object?[]>(rows[0][3]));
        Assert.Null(rows[0][4]);
        Assert.Empty(Assert.IsType<object?[]>(rows[1][3]));
        Assert.Equal([5], Assert.IsType<object?[]>(rows[1][4]));
    }

    /// <summary>A view's <c>GetValue</c> reads the same way, since it reads through the same helper.</summary>
    [Fact]
    public async Task A_views_GetValue_reads_intervals_and_lists_the_same_way()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        var read = new Dictionary<int, (object? Items, object? Days, object? Months)>();

        await using var view = await engine.MaterializeAsync(
            "SELECT id, items, INTERVAL '1 02:03:04' DAY TO SECOND AS days, INTERVAL '1-2' YEAR TO MONTH AS months "
            + "FROM baskets",
            new ViewOptions<Key, Row>
            {
                Key = ["id"],
                LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                Map = (in ViewRow row, out Key key, out Row value) =>
                {
                    var id = row.GetInt32(0);
                    read[id] = (row.GetValue(1), row.GetValue(2), row.GetValue(3));
                    key = new Key { Id = id };
                    value = new Row { Count = ((object?[])row.GetValue(1)!).Length };
                },
            },
            Ct);

        Assert.Equal([7, 8], Assert.IsType<object?[]>(read[1].Items));
        Assert.Empty(Assert.IsType<object?[]>(read[2].Items));
        Assert.Equal(new TimeSpan(1, 2, 3, 4), Assert.IsType<TimeSpan>(read[1].Days));
        Assert.Equal(14, Assert.IsType<int>(read[1].Months));
    }

    private async Task<ChalkEngine> EngineAsync() =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources =
                [
                    new PocoSourceBuilder("shop")
                        .NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("baskets", (IReadOnlyList<Basket>)Baskets)
                        .Build(),
                ],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
}
