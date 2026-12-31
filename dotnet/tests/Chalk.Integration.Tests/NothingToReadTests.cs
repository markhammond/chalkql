using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An aggregate over no rows, and a window function whose frame has no row to read, are NULL however sure the
/// column is to have a value. <c>PERCENTILE_DISC</c>, <c>NTH_VALUE</c> and <c>ARRAY_AGG</c> were said never to be,
/// so <c>COALESCE</c> gave the NULL back, <c>IS NULL</c> was false and <c>COUNT</c> counted it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class NothingToReadTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Mark(int Id, string Grp, int Qty);

    private static readonly Mark[] Marks = [new(1, "a", 10), new(2, "a", 20), new(3, "b", 40), new(4, "c", 80)];

    private const string Table =
        "CREATE TABLE marks(id INTEGER NOT NULL, grp VARCHAR(9) NOT NULL, qty INTEGER NOT NULL); "
        + "INSERT INTO marks VALUES (1, 'a', 10), (2, 'a', 20), (3, 'b', 40), (4, 'c', 80)";

    private const string Median = "PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY qty)";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task An_aggregate_of_no_rows_is_NULL(string place)
    {
        await using var engine = await _places.EngineAsync(place, "marks", Marks, Table);
        var wrong = new List<string>();

        foreach (var aggregate in new[]
        {
            Median, "PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY qty)", "MODE(qty)", "ANY_VALUE(qty)", "MAX_BY(qty, id)",
            "MIN_BY(qty, id)", "MAX(qty)", "MIN(qty)", "SUM(qty)", "AVG(qty)", "STDDEV(qty)",
        })
        {
            await Expect($"SELECT COALESCE({aggregate}, -1) FROM marks WHERE id < 0", "-1");
            await Expect($"SELECT {aggregate} IS NULL FROM marks WHERE id < 0", "True");
            await Expect($"SELECT COALESCE({aggregate} FILTER (WHERE id < 0), -1) FROM marks", "-1");
            await Expect($"SELECT COALESCE({aggregate} FILTER (WHERE id < 0), -1) FROM marks GROUP BY grp", "-1 -1 -1");
            await Expect($"SELECT grp FROM marks GROUP BY grp HAVING {aggregate} FILTER (WHERE id < 0) IS NULL ORDER BY grp", "a b c");
            await Expect($"SELECT COUNT(m) FROM (SELECT {aggregate} AS m FROM marks WHERE id < 0) AS t", "0");
        }

        foreach (var list in new[] { "ARRAY_AGG(id)", "ARRAY_AGG(id ORDER BY id DESC)", "LISTAGG(grp, ',')", "LISTAGG(grp, ',') WITHIN GROUP (ORDER BY id)" })
        {
            await Expect($"SELECT {list} IS NULL FROM marks WHERE id < 0", "True");
            await Expect($"SELECT {list} FILTER (WHERE id < 0) IS NULL FROM marks", "True");
            await Expect($"SELECT {list} FILTER (WHERE id < 0) IS NULL FROM marks GROUP BY grp", "True True True");
            await Expect($"SELECT {list} FILTER (WHERE id < 3) IS NULL FROM marks GROUP BY grp ORDER BY grp", "False True True");
            await Expect($"SELECT COUNT(m) FROM (SELECT {list} AS m FROM marks WHERE id < 0) AS t", "0");
        }

        // Where there are rows, the answer is the one it was.
        await Expect($"SELECT {Median} FROM marks", "20");
        await Expect($"SELECT {Median} FROM marks GROUP BY grp ORDER BY grp", "10 40 80");
        await Expect($"SELECT COALESCE({Median} FILTER (WHERE id > 2), -1) FROM marks GROUP BY grp ORDER BY grp", "-1 40 80");
        await Expect("SELECT CARDINALITY(ARRAY_AGG(id)) FROM marks GROUP BY grp ORDER BY grp", "2 1 1");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_frame_with_no_row_to_read_is_NULL(string place)
    {
        await using var engine = await _places.EngineAsync(place, "marks", Marks, Table);
        var wrong = new List<string>();
        const string Before = "ORDER BY id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING";
        const string After = "ORDER BY id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING";

        foreach (var (function, before, after) in new[]
        {
            ("FIRST_VALUE(id)", "-1 1 1 2", "2 3 4 -1"),
            ("LAST_VALUE(id)", "-1 1 2 3", "3 4 4 -1"),
            ("NTH_VALUE(id, 1)", "-1 1 1 2", "2 3 4 -1"),
            ("NTH_VALUE(id, 2)", "-1 -1 2 3", "3 4 -1 -1"),
            ("MAX(id)", "-1 1 2 3", "3 4 4 -1"),
            ("SUM(id)", "-1 1 3 5", "5 7 4 -1"),
            ("CARDINALITY(ARRAY_AGG(id)", "-1 1 2 2", "2 2 1 -1"),
        })
        {
            var close = function.StartsWith("CARDINALITY", StringComparison.Ordinal) ? ")" : "";
            await Expect($"SELECT COALESCE({function} OVER ({Before}){close}, -1) FROM marks ORDER BY id", before);
            await Expect($"SELECT COALESCE({function} OVER ({After}){close}, -1) FROM marks ORDER BY id", after);
        }

        await Expect("SELECT COALESCE(LAG(id) OVER (ORDER BY id), -1) FROM marks ORDER BY id", "-1 1 2 3");
        await Expect("SELECT COALESCE(LEAD(id) OVER (ORDER BY id), -1) FROM marks ORDER BY id", "2 3 4 -1");
        await Expect("SELECT COALESCE(LAG(id, 2) OVER (ORDER BY id), -1) FROM marks ORDER BY id", "-1 -1 1 2");
        await Expect("SELECT COALESCE(LAG(id, 1, 9) OVER (ORDER BY id), -1) FROM marks ORDER BY id", "9 1 2 3");

        // NTH_VALUE in the frame a window has when none is written, and in each place its answer is asked about.
        const string Second = "NTH_VALUE(qty, 2) OVER (ORDER BY id)";
        await Expect($"SELECT COALESCE({Second}, -1) FROM marks ORDER BY id", "-1 20 20 20");
        await Expect("SELECT COALESCE(NTH_VALUE(qty, 9) OVER (), -1) FROM marks", "-1 -1 -1 -1");
        await Expect("SELECT COALESCE(NTH_VALUE(qty, 2) OVER (PARTITION BY grp), -1) FROM marks ORDER BY id", "20 20 -1 -1");
        await Expect($"SELECT id FROM (SELECT id, {Second} AS s FROM marks) AS t WHERE s IS NULL", "1");
        await Expect($"SELECT id FROM (SELECT id, {Second} AS s FROM marks) AS t WHERE s IS NOT NULL ORDER BY id", "2 3 4");
        await Expect($"SELECT COUNT(s) FROM (SELECT {Second} AS s FROM marks) AS t", "3");
        await Expect($"SELECT CASE WHEN {Second} IS NULL THEN 'none' ELSE 'some' END FROM marks ORDER BY id", "none some some some");
        await Expect($"SELECT id FROM marks ORDER BY {Second} IS NULL, id", "2 3 4 1");
        await Expect(
            $"SELECT a.id FROM marks AS a JOIN (SELECT id, {Second} AS s FROM marks) AS b ON a.id = b.id AND COALESCE(b.s, a.qty) = a.qty ORDER BY a.id",
            "1 2");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    /// <summary>A host reads from the columns whether to expect a NULL, before there is a row.</summary>
    [Theory]
    [InlineData($"SELECT {Median} FROM marks", true)]
    [InlineData($"SELECT {Median} FILTER (WHERE id > 2) FROM marks GROUP BY grp", true)]
    [InlineData($"SELECT {Median} FROM marks GROUP BY grp", false)]
    [InlineData("SELECT NTH_VALUE(qty, 2) OVER (ORDER BY id) FROM marks", true)]
    [InlineData("SELECT ARRAY_AGG(qty) FROM marks", true)]
    [InlineData("SELECT ARRAY_AGG(qty) FROM marks GROUP BY grp", true)]
    public async Task A_column_that_may_be_NULL_says_so(string sql, bool nullable)
    {
        await using var engine = await _places.EngineAsync("vectorised", "marks", Marks, Table);
        var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
        Assert.Equal(nullable, Assert.Single(prepared.OutputSchema.FieldsList).IsNullable);
    }
}
