using Chalk.Catalog;
using IndexKind = Chalk.Ir.IndexKind;
using SortDirection = Chalk.Ir.SortDirection;

namespace Chalk.Sources.Poco.Tests;

/// <summary>
/// D393 (design 90): a built-in ordered index answers a lexicographic range by searching each side
/// from a whole key, so a keyset page starts at its cursor rather than at its first value. The bar
/// is the row comparison the range stands for: the rows it returns, in key order, hold every row
/// <c>(Group, Rank) &gt; (cursor)</c> keeps.
/// </summary>
public sealed class PocoLexicographicRangeTests
{
    private sealed record Point(string Group, int? Rank, double Value);

    private static readonly Point[] Points =
    [
        new("a", 1, 1.5),
        new("a", 3, 2.5),
        new("b", 2, 3.5),
        new("b", 5, 4.5),
        new("c", null, 5.5),
        new("a", 2, 6.5),
        new("c", 4, 7.5),
    ];

    private static PocoSource Source(Action<PocoTableBuilder<Point>> configure) =>
        new PocoSourceBuilder("mem").AddTable("points", Points, configure).Build();

    private static IndexDescriptor Descriptor(PocoSource source) =>
        PocoTestSupport.Describe(source, "points").Indexes[0];

    private static IPocoIndex<Point> Index(PocoSource source) =>
        source.FindIndex<Point>("points", Descriptor(source).Name)
        ?? throw new InvalidOperationException("no index on 'points'");

    private static (string, int?)[] Keys(IEnumerable<Point> points) =>
        [.. points.Select(p => (p.Group, p.Rank))];

    private static IndexKeyRange After(object? group, object? rank, bool inclusive = false) =>
        new() { Lower = [group, rank], LowerInclusive = inclusive, Upper = [], Lexicographic = true };

    private static IndexKeyRange Before(object? group, object? rank, bool inclusive = false) =>
        new() { Lower = [], Upper = [group, rank], UpperInclusive = inclusive, Lexicographic = true };

    [Fact]
    public void An_ordered_index_declares_lexicographic_ranges()
    {
        Assert.True(Descriptor(Source(t => t.Index(p => p.Group, p => p.Rank))).LexicographicRanges);
    }

    [Fact]
    public void A_clustered_index_declares_lexicographic_ranges()
    {
        Assert.True(Descriptor(Source(t => t.ClusteredIndex(p => p.Group, p => p.Rank))).LexicographicRanges);
    }

    [Fact]
    public void A_hash_index_does_not()
    {
        var source = Source(t => t.Index(
            "ix_hash", IndexKind.Hash, unique: false, [], p => p.Group, p => p.Rank));

        Assert.False(Descriptor(source).LexicographicRanges);
    }

    /// <summary>
    /// After <c>(a, 2)</c>: the rest of <c>a</c>, then every later group, a NULL rank included —
    /// <c>(c, NULL) &gt; (a, 2)</c> is true, because its first pair decides.
    /// </summary>
    [Fact]
    public void After_the_cursor_reads_from_the_cursor_to_the_end_in_key_order()
    {
        var index = Index(Source(t => t.Index(p => p.Group, p => p.Rank)));

        Assert.Equal(
            [("a", 3), ("b", 2), ("b", 5), ("c", 4), ("c", null)],
            Keys(index.Lookup(After("a", 2))));
    }

    [Fact]
    public void At_or_after_the_cursor_includes_it()
    {
        var index = Index(Source(t => t.Index(p => p.Group, p => p.Rank)));

        Assert.Equal(("a", 2), Keys(index.Lookup(After("a", 2, inclusive: true)))[0]);
    }

    [Fact]
    public void A_cursor_between_keys_starts_at_the_next_one()
    {
        var index = Index(Source(t => t.Index(p => p.Group, p => p.Rank)));

        Assert.Equal([("b", 5), ("c", 4), ("c", null)], Keys(index.Lookup(After("b", 3))));
    }

    /// <summary>Relay's <c>last</c>/<c>before</c>: the keys before the cursor, read back from it.</summary>
    [Fact]
    public void Before_the_cursor_read_backwards_starts_next_to_it()
    {
        var index = (IReversiblePocoIndex<Point>)Index(Source(t => t.Index(p => p.Group, p => p.Rank)));

        Assert.Equal(
            [("b", 2), ("a", 3), ("a", 2), ("a", 1)],
            Keys(index.LookupReversed(Before("b", 5))));
    }

    /// <summary>A pinned first column: from the cursor to the end of that group, no further.</summary>
    [Fact]
    public void A_pinned_group_ends_with_the_group()
    {
        var index = Index(Source(t => t.Index(p => p.Group, p => p.Rank)));
        var range = new IndexKeyRange
        {
            Lower = ["a", 1], LowerInclusive = false, Upper = ["a"], UpperInclusive = true,
            Lexicographic = true,
        };

        Assert.Equal([("a", 2), ("a", 3)], Keys(index.Lookup(range)));
    }

    /// <summary>
    /// A mixed order, <c>ORDER BY Group, Rank DESC</c>, over an index whose second column descends
    /// with NULLs first: "after (a, 2)" is the rest of <c>a</c> downwards, then every later group in
    /// the index's own order.
    /// </summary>
    [Fact]
    public void A_descending_column_is_searched_in_its_own_direction()
    {
        var index = Index(Source(t => t.Index(
            "ix_mixed",
            IndexKind.Ordered,
            unique: false,
            [SortDirection.AscNullsLast, SortDirection.DescNullsFirst],
            p => p.Group,
            p => p.Rank)));

        Assert.Equal(
            [("a", 1), ("b", 5), ("b", 2), ("c", null), ("c", 4)],
            Keys(index.Lookup(After("a", 2))));
    }

    [Fact]
    public void A_clustered_index_starts_at_the_cursor_too()
    {
        var index = Index(Source(t => t.ClusteredIndex(p => p.Group, p => p.Rank)));

        Assert.Equal([("b", 5), ("c", 4), ("c", null)], Keys(index.Lookup(After("b", 2))));
    }

    /// <summary>
    /// The same range without the flag means what D37 says: rank above 2 in each group from
    /// <c>a</c> on, not every key after <c>(a, 2)</c>.
    /// </summary>
    [Fact]
    public void Without_the_flag_the_range_keeps_its_old_meaning()
    {
        var index = Index(Source(t => t.Index(p => p.Group, p => p.Rank)));
        var range = new IndexKeyRange { Lower = ["a", 2], LowerInclusive = false, Upper = [] };

        Assert.DoesNotContain(("b", 2), Keys(index.Lookup(range)));
        Assert.Contains(("b", 2), Keys(index.Lookup(After("a", 2))));
    }

    [Fact]
    public void Contains_compares_column_by_column_and_keeps_a_null()
    {
        SortDirection[] directions = [SortDirection.AscNullsLast, SortDirection.AscNullsLast];
        var after = After("a", 2);

        Assert.True(after.Contains(["a", 3], directions));
        Assert.True(after.Contains(["b", 1], directions));
        Assert.True(after.Contains(["c", null], directions));
        Assert.True(after.Contains(["a", null], directions));
        Assert.False(after.Contains(["a", 2], directions));
        Assert.False(after.Contains(["a", 1], directions));
        Assert.True(After("a", 2, inclusive: true).Contains(["a", 2], directions));
    }

    [Fact]
    public void Every_range_the_index_returns_holds_what_a_full_scan_holds()
    {
        var index = Index(Source(t => t.Index(p => p.Group, p => p.Rank)));
        SortDirection[] directions = [SortDirection.AscNullsLast, SortDirection.AscNullsLast];

        foreach (var cursor in Points)
        {
            foreach (var inclusive in new[] { true, false })
            {
                var range = After(cursor.Group, cursor.Rank, inclusive);
                if (cursor.Rank is null)
                {
                    // The executor never sends a NULL: it ends the side there, exclusive.
                    range = new IndexKeyRange
                    {
                        Lower = [cursor.Group], LowerInclusive = false, Upper = [], Lexicographic = true,
                    };
                }

                var expected = Points
                    .Where(p => range.Contains([p.Group, p.Rank], directions))
                    .OrderBy(p => p.Group, StringComparer.Ordinal)
                    .ThenBy(p => p.Rank is null ? 1 : 0)
                    .ThenBy(p => p.Rank);

                Assert.Equal(Keys(expected), Keys(index.Lookup(range)));
            }
        }
    }

    /// <summary>
    /// A host's factory that declares lexicographic ranges must make an index that can answer them;
    /// a product that cannot is refused when the snapshot is made, not when a page goes wrong.
    /// </summary>
    [Fact]
    public void A_host_product_that_cannot_answer_what_its_registration_declares_is_refused()
    {
        var declared = new IndexDescriptor
        {
            Name = "ix_points_group_rank",
            Kind = IndexKind.Ordered,
            Columns = [0, 1],
            Unique = false,
            LexicographicRanges = true,
        };
        var builder = new PocoSourceBuilder("mem")
            .AddTable("points", () => Points, t => t.Index(declared, rows => new ScanIndex(declared, rows)));

        var refusal = Assert.Throws<CatalogVerificationException>(() => builder.Build());

        Assert.Contains("ix_points_group_rank", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("ILexicographicPocoIndex", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An instance registered directly says for itself: one that implements the interface declares
    /// lexicographic ranges, one that does not is sent the ranges it always was.
    /// </summary>
    [Fact]
    public void A_host_instance_declares_what_it_implements()
    {
        var descriptor = new IndexDescriptor
        {
            Name = "ix_points_group_rank",
            Kind = IndexKind.Ordered,
            Columns = [0, 1],
            Unique = false,
        };

        var plain = Source(t => t.Index(new ScanIndex(descriptor, Points)));
        var lexicographic = Source(t => t.Index(new LexicographicScanIndex(descriptor, Points)));

        Assert.False(Descriptor(plain).LexicographicRanges);
        Assert.True(Descriptor(lexicographic).LexicographicRanges);
    }

    /// <summary>
    /// The source refuses a lexicographic range for an index that did not declare it, rather than
    /// answer it as a range of D37's kind and drop the rows after the cursor's first value.
    /// </summary>
    [Fact]
    public async Task A_lexicographic_range_for_an_index_that_did_not_declare_it_is_refused()
    {
        var descriptor = new IndexDescriptor
        {
            Name = "ix_points_group_rank",
            Kind = IndexKind.Ordered,
            Columns = [0, 1],
            Unique = false,
        };
        var source = Source(t => t.Index(new ScanIndex(descriptor, Points)));
        var described = PocoTestSupport.Describe(source, "points");
        var projection = Enumerable.Range(0, described.Columns.Count).ToArray();
        var request = new IndexLookupRequest
        {
            Table = "points",
            Index = descriptor.Name,
            Projection = projection,
            OutputSchema = ArrowTypeMapping.ToArrowSchema(described, projection),
            BatchSize = 4,
            Ranges = [After("a", 2)],
        };

        var refusal = await Assert.ThrowsAsync<SourceContractException>(async () =>
        {
            await foreach (var batch in source.IndexLookupAsync(
                request, PocoTestSupport.Context(), TestContext.Current.CancellationToken))
            {
                batch.Dispose();
            }
        });

        Assert.Contains("does not declare lexicographic ranges", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A factory registered by member names declares lexicographic ranges in the call, and its
    /// product is held to the interface the declaration calls for.
    /// </summary>
    [Fact]
    public void A_member_named_factory_declares_lexicographic_ranges_and_its_product_is_held_to_them()
    {
        var declared = Source(t => t.Index(
            "ix_points_group_rank",
            IndexKind.Ordered,
            unique: false,
            [],
            Chalk.Ir.IndexReversal.Unspecified,
            lexicographicRanges: true,
            (descriptor, rows) => new LexicographicScanIndex(descriptor, rows),
            p => p.Group,
            p => p.Rank));
        Assert.True(Descriptor(declared).LexicographicRanges);

        var plain = Source(t => t.Index(
            "ix_points_group_rank",
            IndexKind.Ordered,
            unique: false,
            [],
            Chalk.Ir.IndexReversal.Unspecified,
            (descriptor, rows) => new ScanIndex(descriptor, rows),
            p => p.Group,
            p => p.Rank));
        Assert.False(Descriptor(plain).LexicographicRanges);

        var refusal = Assert.Throws<CatalogVerificationException>(() => Source(t => t.Index(
            "ix_points_group_rank",
            IndexKind.Ordered,
            unique: false,
            [],
            Chalk.Ir.IndexReversal.Unspecified,
            lexicographicRanges: true,
            (descriptor, rows) => new ScanIndex(descriptor, rows),
            p => p.Group,
            p => p.Rank)));
        Assert.Contains("ILexicographicPocoIndex", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>Only an ordered or clustered index can be searched from a whole key.</summary>
    [Fact]
    public void Lexicographic_ranges_on_a_hash_index_are_refused_at_registration()
    {
        var refusal = Assert.Throws<ArgumentException>(() => Source(t => t.Index(
            "ix_points_group_rank",
            IndexKind.Hash,
            unique: false,
            [],
            Chalk.Ir.IndexReversal.Unspecified,
            lexicographicRanges: true,
            (descriptor, rows) => new LexicographicScanIndex(descriptor, rows),
            p => p.Group,
            p => p.Rank)));

        Assert.Contains("only an ordered or clustered index", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>A host structure that answers by scanning, in key order.</summary>
    private class ScanIndex(IndexDescriptor descriptor, IReadOnlyCollection<Point> rows) : IPocoIndex<Point>
    {
        public IndexDescriptor Descriptor { get; } = descriptor;

        public long BytesPerRow => -1;

        public long? DistinctCount(int keyPositions) => null;

        public IEnumerable<Point> Lookup(IndexKeyRange range) =>
            rows
                .Where(p => range.Contains(
                    [p.Group, p.Rank], [SortDirection.AscNullsLast, SortDirection.AscNullsLast]))
                .OrderBy(p => p.Group, StringComparer.Ordinal)
                .ThenBy(p => p.Rank is null ? 1 : 0)
                .ThenBy(p => p.Rank);
    }

    private sealed class LexicographicScanIndex(IndexDescriptor descriptor, IReadOnlyCollection<Point> rows)
        : ScanIndex(descriptor, rows), ILexicographicPocoIndex<Point>;
}
