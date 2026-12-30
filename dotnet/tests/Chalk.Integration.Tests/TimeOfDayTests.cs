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
        await using var engine = await _places.EngineAsync(place, "shifts", Shifts, Table);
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

    /// <summary>
    /// A <c>TIME</c> of three digits or fewer is moved and read as any other. In process it was taken to count
    /// milliseconds, as a <c>TIMESTAMP</c> of so few digits does, where every <c>TIME</c> counts microseconds: an
    /// hour after one o'clock was a minute past midnight, and its hour was 16.
    /// </summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_time_of_few_digits_is_moved_and_read_as_any_other(string place)
    {
        await using var engine = await _places.EngineAsync(
            place, "shifts", Shifts, place == "sqlite" ? Table.Replace("TIME", "TIME(6)", StringComparison.Ordinal) : Table);
        var wrong = new List<string>();

        foreach (var digits in new[] { 0, 3, 6 })
        {
            var start = $"CAST(\"start\" AS TIME({digits}))";
            await Expect($"SELECT {start} + INTERVAL '2' HOUR FROM shifts ORDER BY id", "11:04 01:30 02:15");
            await Expect($"SELECT {start} - INTERVAL '1' HOUR FROM shifts ORDER BY id", "08:04 22:30 23:15");
            await Expect($"SELECT TIMESTAMPADD(MINUTE, id, {start}) FROM shifts ORDER BY id", "09:05 23:32 00:18");
            await Expect($"SELECT EXTRACT(HOUR FROM {start}) FROM shifts ORDER BY id", "9 23 0");
            await Expect($"SELECT EXTRACT(MINUTE FROM {start}) FROM shifts ORDER BY id", "4 30 15");
            await Expect($"SELECT id FROM shifts WHERE {start} + INTERVAL '2' HOUR < TIME '03:00:00' ORDER BY id", "2 3");
            await Expect($"SELECT id FROM shifts WHERE EXTRACT(HOUR FROM {start}) = 23", "2");
        }

        // Written out, with no digits of a second.
        const string Bells = "(VALUES (1, TIME '01:00:00'), (2, TIME '23:15:00')) AS b(id, rung)";
        await Expect($"SELECT rung + INTERVAL '1' HOUR FROM {Bells} ORDER BY id", "02:00 00:15");
        await Expect($"SELECT EXTRACT(HOUR FROM rung) FROM {Bells} ORDER BY id", "1 23");
        await Expect($"SELECT id FROM {Bells} WHERE rung + INTERVAL '1' HOUR = TIME '02:00:00'", "1");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    /// <summary>
    /// SQLite keeps a time as the text it was given, with as many digits as that has. It was sent
    /// <c>'09:04:07.000000'</c> to compare with it, which only a time stored with six digits is equal to. A column
    /// declared with no digits was read as having nine, which no <c>TIME</c> has, and its table was refused.
    /// </summary>
    [Theory]
    [InlineData("TIME(6)")]
    [InlineData("TIME")]
    [InlineData("TIME WITHOUT TIME ZONE")]
    public async Task A_time_kept_as_text_is_found_however_many_digits_it_has(string declared)
    {
        var bells =
            $"CREATE TABLE bells(id INTEGER NOT NULL, rung {declared} NOT NULL); INSERT INTO bells VALUES "
            + "(1, '09:04:07'), (2, '09:04:07.000000'), (3, '09:04:07.5'), (4, '09:04:07.500000'), (5, '09:04:08')";
        await using var engine = await _places.EngineAsync("sqlite", "bells", Array.Empty<Shift>(), bells);
        var wrong = new List<string>();
        var seven = new TimeOnly(9, 4, 7);

        await Expect("SELECT id FROM bells WHERE rung = TIME '09:04:07' ORDER BY id", "1 2");
        await Expect("SELECT id FROM bells WHERE rung = TIME '09:04:07.5' ORDER BY id", "3 4");
        await Expect("SELECT id FROM bells WHERE rung = @at ORDER BY id", "1 2", seven);
        await Expect("SELECT id FROM bells WHERE rung <> TIME '09:04:07' ORDER BY id", "3 4 5");
        await Expect("SELECT id FROM bells WHERE rung > TIME '09:04:07' ORDER BY id", "3 4 5");
        await Expect("SELECT id FROM bells WHERE rung >= TIME '09:04:07.5' ORDER BY id", "3 4 5");
        await Expect("SELECT id FROM bells WHERE rung >= TIME '09:04:08' ORDER BY id", "5");
        await Expect("SELECT id FROM bells WHERE rung < TIME '09:04:07.5' ORDER BY id", "1 2");
        await Expect("SELECT id FROM bells WHERE rung IN (TIME '09:04:07', TIME '09:04:08') ORDER BY id", "1 2 5");
        await Expect("SELECT id FROM bells WHERE rung NOT IN (TIME '09:04:07', TIME '09:04:08') ORDER BY id", "3 4");
        await Expect("SELECT id FROM bells WHERE rung BETWEEN TIME '09:04:07' AND TIME '09:04:07.5' ORDER BY id", "1 2 3 4");
        await Expect("SELECT id FROM bells WHERE rung IS NOT NULL AND id < 3 ORDER BY id", "1 2");
        await Expect("SELECT CASE WHEN rung = TIME '09:04:07' THEN 1 ELSE 0 END FROM bells ORDER BY id", "1 1 0 0 0");
        await Expect("SELECT COUNT(*) FILTER (WHERE rung = TIME '09:04:07') FROM bells", "2");
        await Expect("SELECT a.id FROM bells AS a JOIN bells AS b ON a.rung = b.rung WHERE b.id = 1 ORDER BY a.id", "1 2");
        await Expect("SELECT COUNT(*) FROM bells GROUP BY rung ORDER BY rung", "2 2 1");
        await Expect("SELECT COUNT(DISTINCT rung) FROM bells", "3");
        await Expect("SELECT COUNT(*) FROM (SELECT DISTINCT rung FROM bells) AS t", "3");
        await Expect("SELECT id FROM bells WHERE rung = (SELECT MIN(rung) FROM bells) ORDER BY id", "1 2");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer, params object?[] values) =>
            TablePlaces.ExpectAsync(engine, wrong, sql, answer, values);
    }

    /// <summary>
    /// So is a date and a time, whatever digits its column declares. With three or fewer, a statement's own was sent
    /// with as many as it wrote, and the same moment kept with more or fewer was not equal to it.
    /// </summary>
    [Theory]
    [InlineData("TIMESTAMP(3)")]
    [InlineData("TIMESTAMP(0)")]
    [InlineData("TIMESTAMP(6)")]
    public async Task A_timestamp_kept_as_text_is_found_however_many_digits_it_has(string declared)
    {
        var rings =
            $"CREATE TABLE rings(id INTEGER NOT NULL, rung {declared} NOT NULL); INSERT INTO rings VALUES "
            + "(1, '2024-03-31 09:04:07'), (2, '2024-03-31 09:04:07.000'), (3, '2024-03-31 09:04:08'), (4, '2024-03-31 09:04:08.000000')";
        await using var engine = await _places.EngineAsync("sqlite", "rings", Array.Empty<Shift>(), rings);
        var wrong = new List<string>();
        const string Seven = "TIMESTAMP '2024-03-31 09:04:07'", Eight = "TIMESTAMP '2024-03-31 09:04:08'";

        await Expect($"SELECT id FROM rings WHERE rung = {Seven} ORDER BY id", "1 2");
        await Expect("SELECT id FROM rings WHERE rung = @at ORDER BY id", "1 2", new DateTime(2024, 3, 31, 9, 4, 7));
        await Expect($"SELECT id FROM rings WHERE rung <> {Seven} ORDER BY id", "3 4");
        await Expect($"SELECT id FROM rings WHERE rung > {Seven} ORDER BY id", "3 4");
        await Expect($"SELECT id FROM rings WHERE rung <= {Seven} ORDER BY id", "1 2");
        await Expect($"SELECT id FROM rings WHERE rung IN ({Seven}, {Eight}) ORDER BY id", "1 2 3 4");
        await Expect($"SELECT id FROM rings WHERE rung BETWEEN {Eight} AND {Eight} ORDER BY id", "3 4");
        await Expect($"SELECT CASE WHEN rung = {Seven} THEN 1 ELSE 0 END FROM rings ORDER BY id", "1 1 0 0");
        await Expect($"SELECT COUNT(*) FILTER (WHERE rung = {Seven}) FROM rings", "2");
        await Expect("SELECT a.id FROM rings AS a JOIN rings AS b ON a.rung = b.rung WHERE b.id = 1 ORDER BY a.id", "1 2");
        await Expect("SELECT COUNT(*) FROM rings GROUP BY rung ORDER BY rung", "2 2");
        await Expect("SELECT COUNT(DISTINCT rung) FROM rings", "2");
        await Expect("SELECT id FROM rings WHERE rung = (SELECT MIN(rung) FROM rings) ORDER BY id", "1 2");
        await Expect("SELECT id FROM rings ORDER BY rung DESC, id", "3 4 1 2");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer, params object?[] values) =>
            TablePlaces.ExpectAsync(engine, wrong, sql, answer, values);
    }
}
