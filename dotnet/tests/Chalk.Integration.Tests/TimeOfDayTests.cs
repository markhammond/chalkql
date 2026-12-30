using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A time of day moved past midnight comes round, either way, as PostgreSQL's and DuckDB's do. In process it used
/// to go on to 25:30, which no reader takes, and a condition on it kept the wrong rows.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class TimeOfDayTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Shift(int Id, TimeOnly Start, TimeOnly? Pause);

    private static readonly Shift[] Shifts =
        [new(1, new(9, 4), null), new(2, new(23, 30), new(0, 0)), new(3, new(0, 15), new(12, 0))];

    private const string Table =
        "CREATE TABLE shifts(id INTEGER NOT NULL, start TIME NOT NULL, pause TIME); "
        + "INSERT INTO shifts VALUES (1, '09:04:00', NULL), (2, '23:30:00', '00:00:00'), (3, '00:15:00', '12:00:00')";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_time_of_day_comes_round_at_midnight(string place)
    {
        await using var engine = await _places.EngineAsync(
            place, "shifts", Shifts, place == "sqlite" ? Table.Replace("TIME", "TIME(6)", StringComparison.Ordinal) : Table);
        var wrong = new List<string>();

        await Expect("SELECT \"start\" + INTERVAL '2' HOUR FROM shifts ORDER BY id", "11:04 01:30 02:15");
        await Expect("SELECT \"start\" - INTERVAL '2' HOUR FROM shifts ORDER BY id", "07:04 21:30 22:15");
        await Expect("SELECT \"start\" + INTERVAL '30' MINUTE FROM shifts ORDER BY id", "09:34 00:00 00:45");
        await Expect("SELECT pause - INTERVAL '1' MINUTE FROM shifts ORDER BY id", "null 23:59 11:59");
        await Expect("SELECT \"start\" + INTERVAL '2' DAY FROM shifts ORDER BY id", "09:04 23:30 00:15");
        await Expect("SELECT \"start\" + INTERVAL '50' HOUR FROM shifts ORDER BY id", "11:04 01:30 02:15");
        await Expect("SELECT \"start\" - INTERVAL '50' HOUR FROM shifts ORDER BY id", "07:04 21:30 22:15");
        await Expect("SELECT TIMESTAMPADD(HOUR, 2, \"start\") FROM shifts ORDER BY id", "11:04 01:30 02:15");
        await Expect("SELECT \"start\" + INTERVAL '1' HOUR * CAST(@n AS INTEGER) FROM shifts ORDER BY id", "11:04 01:30 02:15", 2);

        // In each clause, where the time is compared and not only shown.
        await Expect("SELECT id FROM shifts WHERE \"start\" + INTERVAL '2' HOUR < TIME '03:00:00' ORDER BY id", "2 3");
        await Expect("SELECT id FROM shifts WHERE \"start\" - INTERVAL '1' HOUR > TIME '22:00:00' ORDER BY id", "2 3");
        await Expect("SELECT id FROM shifts ORDER BY \"start\" + INTERVAL '2' HOUR", "2 3 1");
        await Expect("SELECT MIN(\"start\" + INTERVAL '2' HOUR) FROM shifts", "01:30");
        await Expect("SELECT COUNT(*) FROM shifts GROUP BY \"start\" + INTERVAL '2' HOUR < TIME '03:00:00' ORDER BY 1", "1 2");
        await Expect("SELECT CASE WHEN \"start\" + INTERVAL '2' HOUR = TIME '01:30:00' THEN 'late' ELSE 'not' END FROM shifts ORDER BY id", "not late not");
        await Expect("SELECT a.id FROM shifts AS a JOIN shifts AS b ON a.\"start\" + INTERVAL '45' MINUTE = b.\"start\"", "2");
        await Expect("SELECT EXTRACT(HOUR FROM \"start\" + INTERVAL '2' HOUR) FROM shifts ORDER BY id", "11 1 2");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer, params object?[] values) =>
            TablePlaces.ExpectAsync(engine, wrong, sql, answer, values);
    }
}
