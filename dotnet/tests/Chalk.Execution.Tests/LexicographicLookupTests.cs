using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using CatalogContext = Chalk.Catalog.CatalogContext;
using IrField = Chalk.Ir.Field;
using IrType = Chalk.Ir.Type;

namespace Chalk.Execution.Tests;

/// <summary>
/// D393 (design 90): a lexicographic range, bound and sent to the index that declared it. What the
/// operator binds a cursor to, NULLs included, and what the compiler refuses.
/// </summary>
public sealed class LexicographicLookupTests
{
    private sealed record Point(string Group, int? Rank);

    private static readonly Point[] Points =
    [
        new("a", 1),
        new("a", 3),
        new("b", 2),
        new("b", 5),
        new("c", null),
        new("a", 2),
        new("c", 4),
    ];

    private const string Index = "ix_points_Group_Rank";

    private static readonly IrType GroupType = IrBuilder.Str(nullable: true);
    private static readonly IrType RankType = IrBuilder.I32(nullable: true);

    /// <summary>After <c>(a, 2)</c>: the rest of <c>a</c> and everything after, read from there.</summary>
    [Fact]
    public async Task A_cursor_is_read_from_and_only_what_follows_it_is_scanned()
    {
        var (rows, stats) = await RunAsync(After(), ["a", 2]);

        Assert.Equal([("a", 3), ("b", 2), ("b", 5), ("c", 4), ("c", null)], rows);
        Assert.Equal(5, stats.RowsScanned);
    }

    /// <summary>
    /// <c>(Group, Rank) &gt; ('a', NULL)</c> holds every row whose group is past <c>a</c>, and none of
    /// <c>a</c>'s: the side ends at the NULL, exclusive.
    /// </summary>
    [Fact]
    public async Task A_null_after_the_first_value_ends_the_side_there()
    {
        var (rows, _) = await RunAsync(After(inclusive: true), ["a", null]);

        Assert.Equal([("b", 2), ("b", 5), ("c", 4), ("c", null)], rows);
    }

    /// <summary>A NULL first value: nothing is past it, so nothing is read.</summary>
    [Fact]
    public async Task A_null_first_value_reads_nothing()
    {
        var (rows, stats) = await RunAsync(After(), [null, 2]);

        Assert.Empty(rows);
        Assert.Equal(0, stats.RowsScanned);
    }

    [Fact]
    public async Task A_cursor_on_the_upper_side_reads_up_to_it()
    {
        var range = IrBuilder.Range(
            [], [Param(0, GroupType), Param(1, RankType)], upperInclusive: false);
        range.Lexicographic = true;

        var (rows, _) = await RunAsync(range, ["b", 5]);

        Assert.Equal([("a", 1), ("a", 2), ("a", 3), ("b", 2)], rows);
    }

    [Fact]
    public async Task An_index_that_does_not_declare_it_is_refused_at_compilation()
    {
        var source = new PocoSourceBuilder("mem")
            .AddTable("points", Points, t => t.Index(
                new ScanIndex(new Chalk.Catalog.IndexDescriptor
                {
                    Name = Index,
                    Kind = IndexKind.Ordered,
                    Columns = [0, 1],
                    Unique = false,
                })))
            .Build();

        var error = await Assert.ThrowsAsync<InvalidPlanException>(
            () => RunAsync(After(), ["a", 2], source));

        Assert.Contains("I-IR-6", error.Message, StringComparison.Ordinal);
        Assert.Contains("does not declare lexicographic ranges", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lexicographic_prefix_is_refused_at_compilation()
    {
        var range = After();
        range.Prefix = true;

        var error = await Assert.ThrowsAsync<InvalidPlanException>(() => RunAsync(range, ["a", 2]));

        Assert.Contains("both lexicographic and a LIKE prefix", error.Message, StringComparison.Ordinal);
    }

    // ---- the scaffolding ----

    private static IndexRange After(bool inclusive = false)
    {
        var range = IrBuilder.Range(
            [Param(0, GroupType), Param(1, RankType)], [], lowerInclusive: inclusive);
        range.Lexicographic = true;
        return range;
    }

    private static Expr Param(int index, IrType type) => IrBuilder.Param(index, type);

    private static PocoSource Source() =>
        new PocoSourceBuilder("mem")
            .AddTable("points", Points, t => t.Index(p => p.Group, p => p.Rank))
            .Build();

    private static async Task<(List<(string, int?)> Rows, ExecutionStats Stats)> RunAsync(
        IndexRange range, IReadOnlyList<object?> parameters, PocoSource? source = null)
    {
        source ??= Source();
        var table = source.DescribeSchema().FindTable("points")!;
        var row = new RowType();
        foreach (var column in new[] { 0, 1 })
        {
            row.Fields.Add(new IrField
            {
                Name = table.Columns[column].Name,
                Type = table.Columns[column].Type.ToProto(),
            });
        }

        var plan = IrBuilder.Plan(
            IrBuilder.IndexLookup("points", Index, row, [range]),
            parameterTypes: [GroupType, RankType]);
        var catalog = new CatalogContext
        {
            ContextId = "test",
            Epoch = 1,
            Schemas = [source.DescribeSchema()],
        };
        var compiled = PlanCompiler.Compile(
            plan,
            catalog,
            new Dictionary<string, ISourceRuntime> { ["mem"] = source },
            new ExecutionSettings { BatchSize = 4096 });

        var stats = new ExecutionStats();
        using var arena = new ExecutionArena();
        var rows = new List<(string, int?)>();
        await foreach (var batch in compiled.ExecuteAsync(
            parameters, stats, arena, TestContext.Current.CancellationToken))
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToStorageRows([batch])
                    .Select(r => ((string)r[0]!, r[1] is null ? (int?)null : Convert.ToInt32(r[1]))));
            }
        }

        return (rows, stats);
    }

    /// <summary>A host structure that answers by scanning and declares nothing more.</summary>
    private sealed class ScanIndex(Chalk.Catalog.IndexDescriptor descriptor) : IPocoIndex<Point>
    {
        public Chalk.Catalog.IndexDescriptor Descriptor { get; } = descriptor;

        public long BytesPerRow => -1;

        public long? DistinctCount(int keyPositions) => null;

        public IEnumerable<Point> Lookup(IndexKeyRange range) =>
            Points.Where(p => range.Contains(
                [p.Group, p.Rank], [SortDirection.AscNullsLast, SortDirection.AscNullsLast]));
    }
}
