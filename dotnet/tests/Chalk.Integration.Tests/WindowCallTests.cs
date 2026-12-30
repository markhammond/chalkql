using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>What a window function may be given: a default of another type, and no <c>FILTER</c>.</summary>
[Collection(SidecarCollection.Name)]
public sealed class WindowCallTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Lot(int Id, string Book, short Qty, short? Spare);

    private static readonly Lot[] Lots =
    [
        new(1, "a", 32767, null), new(2, "a", 32767, 5), new(3, "b", 32767, -3), new(4, "b", 1, null),
    ];

    private const string Table =
        "CREATE TABLE lots(id INTEGER NOT NULL, book VARCHAR(9) NOT NULL, qty SMALLINT NOT NULL, spare SMALLINT); "
        + "INSERT INTO lots VALUES (1, 'a', 32767, NULL), (2, 'a', 32767, 5), (3, 'b', 32767, -3), (4, 'b', 1, NULL)";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    /// <summary>
    /// <c>LAG</c> and <c>LEAD</c> give the value or the default in the type that holds both. A default of another type
    /// than the column's failed.
    /// </summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_default_of_LAG_may_be_of_another_type(string place)
    {
        await using var engine = await _places.EngineAsync(place, "lots", Lots, Table);
        var wrong = new List<string>();

        await Expect("SELECT LAG(qty, 1, 0) OVER (ORDER BY id) FROM lots ORDER BY id", "0 32767 32767 32767");
        await Expect("SELECT LEAD(qty, 1, -1) OVER (ORDER BY id) FROM lots ORDER BY id", "32767 32767 1 -1");
        await Expect("SELECT LAG(id, 1, 9.5) OVER (ORDER BY id) FROM lots ORDER BY id", "9.5 1 2 3");
        await Expect("SELECT LAG(id, 1, 5000000000) OVER (ORDER BY id) FROM lots ORDER BY id", "5000000000 1 2 3");
        await Expect("SELECT LAG(spare, 1, 0) OVER (ORDER BY id) FROM lots ORDER BY id", "0 null 5 -3");
        await Expect("SELECT LAG(spare, 1, 0) IGNORE NULLS OVER (ORDER BY id) FROM lots ORDER BY id", "0 0 5 -3");
        await Expect("SELECT LAG(qty, 1, NULL) OVER (ORDER BY id) FROM lots ORDER BY id", "null 32767 32767 32767");
        await Expect("SELECT LAG(book, 1, 'none') OVER (ORDER BY id) FROM lots ORDER BY id", "none a a b");
        await Expect("SELECT LAG(qty, 1, 0) OVER (PARTITION BY book ORDER BY id) FROM lots ORDER BY id", "0 32767 0 32767");
        await Expect("SELECT id FROM lots ORDER BY LAG(qty, 1, 0) OVER (ORDER BY id), id", "1 2 3 4");
        await Expect("SELECT SUM(was) FROM (SELECT LAG(qty, 1, 0) OVER (ORDER BY id) AS was FROM lots) AS t", "98301");
        await Expect("SELECT id FROM (SELECT id, LAG(qty, 1, 0) OVER (ORDER BY id) AS was FROM lots) AS t WHERE was = 0", "1");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    /// <summary>
    /// <c>FILTER</c> chooses an aggregate's rows. On a function that reads one row of its window, it is refused by name,
    /// as PostgreSQL refuses it. It was an internal error.
    /// </summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task FILTER_on_a_window_function_is_refused_by_name(string place)
    {
        await using var engine = await _places.EngineAsync(place, "lots", Lots, Table);

        foreach (var (name, call) in new[]
        {
            ("FIRST_VALUE", "FIRST_VALUE(qty)"), ("LAST_VALUE", "LAST_VALUE(qty)"), ("NTH_VALUE", "NTH_VALUE(qty, 1)"),
            ("LAG", "LAG(qty)"), ("LEAD", "LEAD(qty)"), ("ROW_NUMBER", "ROW_NUMBER()"), ("RANK", "RANK()"),
        })
        {
            var said = await TablePlaces.AnswerAsync(engine, $"SELECT {call} FILTER (WHERE id > 1) OVER (ORDER BY id) FROM lots");
            Assert.Contains($"FILTER on {name} is not supported", said, StringComparison.Ordinal);
        }

        Assert.Equal(
            "null 32767 65534 65535",
            await TablePlaces.AnswerAsync(engine, "SELECT SUM(qty) FILTER (WHERE id > 1) OVER (ORDER BY id) FROM lots ORDER BY id"));
    }
}
