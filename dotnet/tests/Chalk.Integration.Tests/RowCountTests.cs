using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A number of rows written with a point: <c>2.0</c> is 2, and <c>1.5</c> is refused. <c>LAG(x, 1.0)</c> was read as
/// 10 rows and <c>ROWS 2.00 PRECEDING</c> as 200, and <c>LIMIT 1.5</c> took one.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class RowCountTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Step(int Id, long Big, int Qty);

    private static readonly Step[] Steps = [new(1, 1, 10), new(2, 2, 20), new(3, 3, 40), new(4, 4, 80)];

    private const string Table =
        "CREATE TABLE steps(id INTEGER NOT NULL, big BIGINT NOT NULL, qty INTEGER NOT NULL); "
        + "INSERT INTO steps VALUES (1, 1, 10), (2, 2, 20), (3, 3, 40), (4, 4, 80)";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_whole_number_of_rows_may_have_a_point(string place)
    {
        await using var engine = await _places.EngineAsync(place, "steps", Steps, Table);
        var wrong = new List<string>();

        await Expect("SELECT LAG(qty, 1.0) OVER (ORDER BY id) FROM steps ORDER BY id", "null 10 20 40");
        await Expect("SELECT LEAD(qty, 2.00) OVER (ORDER BY id) FROM steps ORDER BY id", "40 80 null null");
        await Expect("SELECT LAG(qty, 0.5 + 0.5) OVER (ORDER BY id) FROM steps ORDER BY id", "null 10 20 40");
        await Expect("SELECT NTH_VALUE(qty, 1.0) OVER (ORDER BY id) FROM steps ORDER BY id", "10 10 10 10");
        await Expect("SELECT SUM(qty) OVER (ORDER BY id ROWS 2.00 PRECEDING) FROM steps ORDER BY id", "10 30 70 140");
        await Expect("SELECT SUM(qty) OVER (ORDER BY id ROWS BETWEEN 1.0 PRECEDING AND 1.0 FOLLOWING) FROM steps ORDER BY id", "30 70 140 120");
        await Expect("SELECT id FROM steps ORDER BY id LIMIT 2.0", "1 2");
        await Expect("SELECT id FROM steps ORDER BY id OFFSET 1.0 ROWS FETCH NEXT 2.0 ROWS ONLY", "2 3");
        await Expect("SELECT qty FROM (SELECT qty, LAG(qty, 1.0) OVER (ORDER BY id) AS l FROM steps) AS t WHERE l = 40", "80");

        // A range is a distance and not a count, so it may have a part after its point.
        await Expect("SELECT SUM(qty) OVER (ORDER BY big RANGE 1.0 PRECEDING) FROM steps ORDER BY id", "10 30 60 120");
        await Expect("SELECT SUM(qty) OVER (ORDER BY big RANGE 1.5 PRECEDING) FROM steps ORDER BY id", "10 30 60 120");
        await Expect("SELECT SUM(qty) OVER (ORDER BY id RANGE 1.0 PRECEDING) FROM steps ORDER BY id", "10 30 60 120");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    [Theory]
    [InlineData("SELECT LAG(qty, 1.5) OVER (ORDER BY id) FROM steps", "LAG counts rows, so 1.5 has to be a whole number")]
    [InlineData("SELECT LEAD(qty, 0.5) OVER (ORDER BY id) FROM steps", "LEAD counts rows, so 0.5 has to be a whole number")]
    [InlineData("SELECT NTH_VALUE(qty, 1.5) OVER (ORDER BY id) FROM steps", "NTH_VALUE counts rows, so 1.5 has to be a whole number")]
    [InlineData("SELECT LAG(qty, 1.0 + 0.5) OVER (ORDER BY id) FROM steps", "It counts rows, so it has to be a whole number.")]
    [InlineData("SELECT SUM(qty) OVER (ORDER BY id ROWS 2.5 PRECEDING) FROM steps", "ROWS value must be a non-negative integral constant")]
    [InlineData("SELECT id FROM steps LIMIT 1.5", "LIMIT counts rows, so 1.5 has to be a whole number")]
    [InlineData("SELECT id FROM steps ORDER BY id OFFSET 0.5 ROWS", "OFFSET counts rows, so 0.5 has to be a whole number")]
    [InlineData("SELECT * FROM (SELECT id FROM steps ORDER BY id FETCH FIRST 1.5 ROWS ONLY) AS t", "LIMIT counts rows, so 1.5 has to be a whole number")]
    [InlineData("SELECT id FROM steps UNION ALL SELECT id FROM steps LIMIT 1.5", "LIMIT counts rows, so 1.5 has to be a whole number")]
    public async Task Part_of_a_row_is_refused_by_name(string sql, string said)
    {
        await using var engine = await _places.EngineAsync("vectorised", "steps", Steps, Table);
        Assert.Contains(said, await TablePlaces.AnswerAsync(engine, sql), StringComparison.Ordinal);
    }
}
