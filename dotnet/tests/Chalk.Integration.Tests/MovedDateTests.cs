using Chalk.Catalog;
using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A <c>DATE</c> moved by hours, minutes or seconds is a <c>TIMESTAMP</c>, as in PostgreSQL, DuckDB and MySQL, and one
/// moved by days or months is a <c>DATE</c>. The hours were dropped without a word. A part of a second added to a
/// <c>TIMESTAMP</c> of whole seconds is kept, written out or in a column.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class MovedDateTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Day(int Id, DateOnly On, DateOnly? Until);

    // 2024-03-31 was a Sunday, 2024-04-01 a Monday and 2024-04-06 a Saturday.
    private static readonly Day[] Days =
        [new(1, new(2024, 3, 31), new(2024, 4, 1)), new(2, new(2024, 4, 1), null), new(3, new(2024, 4, 6), new(2024, 4, 7))];

    private const string Table =
        "CREATE TABLE days(id INTEGER NOT NULL, \"on\" DATE NOT NULL, until DATE); "
        + "INSERT INTO days VALUES (1, '2024-03-31', '2024-04-01'), (2, '2024-04-01', NULL), (3, '2024-04-06', '2024-04-07')";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_date_moved_by_hours_is_a_timestamp(string place)
    {
        await using var engine = await _places.EngineAsync(place, "days", Days, Table);
        var wrong = new List<string>();

        await Text("\"on\" + INTERVAL '1' HOUR", "2024-03-31 01:00:00|2024-04-01 01:00:00|2024-04-06 01:00:00");
        await Text("INTERVAL '1' HOUR + \"on\"", "2024-03-31 01:00:00|2024-04-01 01:00:00|2024-04-06 01:00:00");
        await Text("\"on\" - INTERVAL '1' HOUR", "2024-03-30 23:00:00|2024-03-31 23:00:00|2024-04-05 23:00:00");
        await Text("until + INTERVAL '90' MINUTE", "2024-04-01 01:30:00|null|2024-04-07 01:30:00");
        await Text("\"on\" + INTERVAL '0.5' SECOND", "2024-03-31 00:00:00.5|2024-04-01 00:00:00.5|2024-04-06 00:00:00.5");
        await Text("\"on\" + INTERVAL '1 12' DAY TO HOUR", "2024-04-01 12:00:00|2024-04-02 12:00:00|2024-04-07 12:00:00");
        await Text("\"on\" + id * INTERVAL '1' HOUR", "2024-03-31 01:00:00|2024-04-01 02:00:00|2024-04-06 03:00:00");
        await Text("TIMESTAMPADD(HOUR, id, \"on\")", "2024-03-31 01:00:00|2024-04-01 02:00:00|2024-04-06 03:00:00");
        await Text("TIMESTAMPADD(MICROSECOND, 5, \"on\")", "2024-03-31 00:00:00.000005|2024-04-01 00:00:00.000005|2024-04-06 00:00:00.000005");
        await Text("DATE '2024-03-31' + INTERVAL '1' HOUR", "2024-03-31 01:00:00|2024-03-31 01:00:00|2024-03-31 01:00:00");
        await Text("TIMESTAMPADD(HOUR, -1, DATE '2024-03-31')", "2024-03-30 23:00:00|2024-03-30 23:00:00|2024-03-30 23:00:00");

        // By days and by months it is still a date.
        await Text("\"on\" + INTERVAL '1' DAY", "2024-04-01|2024-04-02|2024-04-07");
        await Text("\"on\" - INTERVAL '1' MONTH", "2024-02-29|2024-03-01|2024-03-06");
        await Text("TIMESTAMPADD(DAY, id, \"on\")", "2024-04-01|2024-04-03|2024-04-09");

        // In each clause.
        await Expect("SELECT id FROM days WHERE \"on\" + INTERVAL '25' HOUR > TIMESTAMP '2024-04-01 01:00:00' ORDER BY id", "2 3");
        await Expect("SELECT id FROM days WHERE \"on\" >= DATE '2024-04-02' - INTERVAL '24' HOUR ORDER BY id", "2 3");
        await Expect("SELECT id FROM days WHERE \"on\" > @at - INTERVAL '1' HOUR ORDER BY id", "2 3", new DateTime(2024, 4, 1));
        await Expect("SELECT COUNT(*) FROM days GROUP BY \"on\" + INTERVAL '1' HOUR > TIMESTAMP '2024-04-01 00:30:00' ORDER BY 1", "1 2");
        await Expect("SELECT id FROM days ORDER BY \"on\" + INTERVAL '1' HOUR DESC", "3 2 1");
        await Expect("SELECT EXTRACT(HOUR FROM MAX(\"on\" + INTERVAL '5' HOUR)) FROM days", "5");
        await Expect("SELECT MIN(\"on\") FROM days GROUP BY id HAVING MAX(\"on\" + INTERVAL '5' HOUR) < TIMESTAMP '2024-03-31 06:00:00'", "03/31/2024");
        await Expect("SELECT CASE WHEN \"on\" + INTERVAL '1' HOUR = TIMESTAMP '2024-04-01 01:00:00' THEN 1 ELSE 0 END FROM days ORDER BY id", "0 1 0");
        await Expect("SELECT a.id FROM days AS a JOIN days AS b ON a.until + INTERVAL '1' HOUR = b.\"on\" + INTERVAL '1' HOUR", "1");
        await Expect("SELECT a.id FROM days AS a JOIN days AS b ON a.\"on\" + INTERVAL '24' HOUR = b.\"on\"", "1");
        await Expect("SELECT EXTRACT(HOUR FROM LAG(\"on\" + INTERVAL '3' HOUR) OVER (ORDER BY id)) FROM days ORDER BY id", "null 3 3");
        await Expect("SELECT COUNT(*) FROM (SELECT \"on\" + INTERVAL '1' HOUR FROM days UNION SELECT \"on\" FROM days) AS t", "6");
        await Expect("SELECT CAST(\"on\" + INTERVAL '30' HOUR AS DATE) FROM days ORDER BY id", "04/01/2024 04/02/2024 04/07/2024");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer, params object?[] values) => TablePlaces.ExpectAsync(engine, wrong, sql, answer, values);
        Task Text(string moved, string answers) =>
            Expect($"SELECT CAST({moved} AS VARCHAR) FROM days ORDER BY id", answers.Replace('|', ' '));
    }

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task Half_a_second_added_to_whole_seconds_is_kept(string place)
    {
        await using var engine = await _places.EngineAsync(place, "days", Days, Table);
        var wrong = new List<string>();

        // Once as a constant, which the planner works out, and once over a column. Each is compared, since a constant's
        // text keeps the zeros at its end.
        foreach (var at in new[] { "TIMESTAMP '2024-03-31 00:00:00'", "CAST(\"on\" AS TIMESTAMP)" })
        {
            await Expect($"{at} + INTERVAL '0.5' SECOND", "2024-03-31 00:00:00.5");
            await Expect($"INTERVAL '0.5' SECOND + {at}", "2024-03-31 00:00:00.5");
            await Expect($"{at} - INTERVAL '0.25' SECOND", "2024-03-30 23:59:59.75");
            await Expect($"{at} + INTERVAL '0.000500' SECOND", "2024-03-31 00:00:00.0005");
            await Expect($"{at} + INTERVAL '1' SECOND", "2024-03-31 00:00:01");
            await Expect($"{at} + INTERVAL '1' SECOND / 2", "2024-03-31 00:00:00.5");
            await Expect($"TIMESTAMPADD(MILLISECOND, 500, {at})", "2024-03-31 00:00:00.5");
        }

        const string Half = "CAST(\"on\" AS TIMESTAMP) + INTERVAL '0.5' SECOND";
        await Same("SELECT id FROM days WHERE CAST(\"on\" AS TIMESTAMP) + INTERVAL '0.5' SECOND > TIMESTAMP '2024-04-01 00:00:00' ORDER BY id", "2 3");
        await Same("SELECT id FROM days WHERE CAST(\"on\" AS TIMESTAMP) > TIMESTAMP '2024-04-01 00:00:00' - INTERVAL '0.5' SECOND ORDER BY id", "2 3");
        await Same($"SELECT COUNT(*) FROM days WHERE {Half} = CAST(\"on\" AS TIMESTAMP)", "0");
        await Same($"SELECT CAST(MAX({Half}) AS VARCHAR) FROM days", "2024-04-06 00:00:00.5");

        TablePlaces.AssertNone(wrong);
        Task Same(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        Task Expect(string moved, string answer) =>
            Same($"SELECT CASE WHEN {moved} = TIMESTAMP '{answer}' THEN 'same' ELSE CAST({moved} AS VARCHAR) END FROM days WHERE id = 1", "same");
    }

    /// <summary>
    /// <c>DAYOFWEEK</c> is 1 for a Sunday, as MySQL's is, and <c>EXTRACT(DOW FROM x)</c> is 0, as PostgreSQL's and
    /// DuckDB's are. Each was the other over a constant or over a column.
    /// </summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task The_day_of_the_week_is_counted_as_its_database_counts_it(string place)
    {
        await using var engine = await _places.EngineAsync(place, "days", Days, Table);
        var wrong = new List<string>();

        foreach (var library in new SqlLibrary?[] { null, SqlLibrary.Mysql })
        {
            await Expect("SELECT DAYOFWEEK(\"on\") FROM days ORDER BY id", "1 2 7");
            await Expect("SELECT DAYOFWEEK(until) FROM days ORDER BY id", "2 null 1");
            await Expect("SELECT DAYOFWEEK(CAST(\"on\" AS TIMESTAMP)) FROM days ORDER BY id", "1 2 7");
            await Expect("SELECT {fn DAYOFWEEK(\"on\")} FROM days ORDER BY id", "1 2 7");
            await Expect("SELECT DAYOFWEEK(DATE '2024-03-31'), 1 FROM days WHERE id = 1", "1");
            await Expect("SELECT DAYOFWEEK(DATE '2024-04-06') FROM days WHERE id = 1", "7");
            await Expect("SELECT id FROM days WHERE DAYOFWEEK(\"on\") = 1", "1");
            await Expect("SELECT COUNT(*) FROM days GROUP BY DAYOFWEEK(\"on\") IN (1, 7) ORDER BY 1", "1 2");
            await Expect("SELECT id FROM days ORDER BY DAYOFWEEK(\"on\") DESC", "3 2 1");
            await Expect("SELECT MAX(DAYOFWEEK(\"on\")) FROM days", "7");

            await Expect("SELECT EXTRACT(DOW FROM \"on\") FROM days ORDER BY id", "0 1 6");
            await Expect("SELECT EXTRACT(DOW FROM DATE '2024-03-31') FROM days WHERE id = 1", "0");
            await Expect("SELECT EXTRACT(DOW FROM TIMESTAMP '2024-04-06 12:00:00') FROM days WHERE id = 1", "6");
            await Expect("SELECT id FROM days WHERE EXTRACT(DOW FROM \"on\") = EXTRACT(DOW FROM DATE '2024-03-31')", "1");

            async Task Expect(string sql, string answer)
            {
                var got = await TablePlaces.AnswerAsync(engine, library is { } named ? new PrepareOptions { Libraries = [named] } : null, sql);
                if (got != answer)
                {
                    wrong.Add($"{library} {sql}\n   answered {got}\n   not      {answer}");
                }
            }
        }

        TablePlaces.AssertNone(wrong);
    }
}
