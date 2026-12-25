using System.Globalization;
using Chalk.TestKit;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A timestamp with a time zone read on a calendar: its date, its wall clock, a comparison with either,
/// and the day or the month after it. ChalkQL reads one in UTC wherever its table is. PostgreSQL and
/// DuckDB read one in their session's time zone unless the statement says which, so the databases here
/// are given a session in New York, where the clocks went forward on 8 March 2026 and back on 1 November.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ZonedTimestampTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, Deals)
{
    /// <summary>
    /// Another date in New York; the day before its clocks go forward; the day they go back; before 1970;
    /// and none. <c>at_time</c> is the wall clock <c>zoned</c> is in UTC, and <c>day</c> its date.
    /// </summary>
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 2, 1, 2, 30, 0), 1),
        Deal.Of(2, new DateTime(2026, 3, 7, 12, 0, 0, 987).AddTicks(6540), 1),
        Deal.Of(3, new DateTime(2026, 11, 1, 12, 0, 0), -1),
        Deal.Of(4, new DateTime(1969, 12, 31, 23, 59, 58, 600), 2),
        new(5, null, null, null, 3),
    ];

    private static DateTimeOffset Utc(DateTime at) => new(at, TimeSpan.Zero);

    private static DateTime Seconds(DateTime at) => at.AddTicks(-(((at.Ticks % TimeSpan.TicksPerSecond) + TimeSpan.TicksPerSecond) % TimeSpan.TicksPerSecond));

    /// <summary>What is written, and what it is worth for a row whose timestamp is this wall clock in UTC.</summary>
    private static readonly (string Written, Func<DateTime, int, object?> Worth)[] Columns =
    [
        ("CAST(zoned AS DATE)", (at, _) => DateOnly.FromDateTime(at)),
        ("CAST(zoned AS TIMESTAMP(6))", (at, _) => at),
        ("CAST(zoned AS TIMESTAMP(0))", (at, _) => Seconds(at)),
        ("CAST(zoned AS TIMESTAMP(0) WITH LOCAL TIME ZONE)", (at, _) => Utc(Seconds(at))),
        ("CAST(at_time AS TIMESTAMP(6) WITH LOCAL TIME ZONE)", (at, _) => Utc(at)),
        ("CAST(at_time AS TIMESTAMP(0) WITH LOCAL TIME ZONE)", (at, _) => Utc(Seconds(at))),
        ("CAST(day AS TIMESTAMP(6) WITH LOCAL TIME ZONE)", (at, _) => Utc(at.Date)),
        ("CAST(CAST(zoned AS DATE) AS TIMESTAMP WITH LOCAL TIME ZONE)", (at, _) => Utc(at.Date)),
        ("zoned + INTERVAL '1' DAY", (at, _) => Utc(at.AddDays(1))),
        ("zoned - INTERVAL '1' DAY", (at, _) => Utc(at.AddDays(-1))),
        ("zoned + INTERVAL '30' HOUR", (at, _) => Utc(at.AddHours(30))),
        ("TIMESTAMPADD(DAY, months, zoned)", (at, months) => Utc(at.AddDays(months))),
        ("zoned + INTERVAL '1' MONTH", (at, _) => Utc(at.AddMonths(1))),
        ("TIMESTAMPADD(MONTH, months, zoned)", (at, months) => Utc(at.AddMonths(months))),
        ("CAST(zoned + INTERVAL '1' DAY AS DATE)", (at, _) => DateOnly.FromDateTime(at.AddDays(1))),
        ("CAST(day AS TIMESTAMP(6) WITH LOCAL TIME ZONE) + INTERVAL '1' MONTH", (at, _) => Utc(at.Date.AddMonths(1))),
        ("NULLIF(CAST(zoned AS DATE), DATE '2026-02-01')", (at, _) => at.Date == new DateTime(2026, 2, 1) ? null : DateOnly.FromDateTime(at)),
        ("zoned > at_time", (_, _) => false),
        ("zoned = at_time", (_, _) => true),
        ("zoned > TIMESTAMP '2026-02-01 01:00:00'", (at, _) => at > new DateTime(2026, 2, 1, 1, 0, 0)),
        ("TIMESTAMP '2026-02-01 03:00:00' > zoned", (at, _) => new DateTime(2026, 2, 1, 3, 0, 0) > at),
        ("zoned > DATE '2026-02-01'", (at, _) => at > new DateTime(2026, 2, 1)),
        ("DATE_TRUNC('hour', zoned)", (at, _) => Utc(at.Date.AddHours(at.Hour))),
        ("DATE_TRUNC('day', zoned)", (at, _) => Utc(at.Date)),
        ("DATE_TRUNC('month', zoned)", (at, _) => Utc(new DateTime(at.Year, at.Month, 1))),
        ("DATE_TRUNC('quarter', zoned)", (at, _) => Utc(new DateTime(at.Year, Quarter(at) * 3 - 2, 1))),
        ("DATE_TRUNC('day', at_time)", (at, _) => at.Date),
        ("EXTRACT(HOUR FROM zoned)", (at, _) => at.Hour),
        ("EXTRACT(DAY FROM zoned)", (at, _) => at.Day),
        ("EXTRACT(QUARTER FROM zoned)", (at, _) => Quarter(at)),
    ];

    private static int Quarter(DateTime at) => (at.Month + 2) / 3;

    /// <summary>A condition, and the rows it keeps.</summary>
    private static readonly (string Written, int[] Kept)[] Filters =
    [
        ("zoned > TIMESTAMP '2026-02-01 01:00:00'", [1, 2, 3]),
        ("zoned >= TIMESTAMP '2026-02-01 02:30:00' AND zoned < DATE '2026-03-08'", [1, 2]),
        ("zoned BETWEEN TIMESTAMP '2026-01-01 00:00:00' AND TIMESTAMP '2026-03-07 16:00:00'", [1, 2]),
        ("zoned IN (TIMESTAMP '2026-02-01 02:30:00', TIMESTAMP '2026-11-01 12:00:00')", [1, 3]),
        ("zoned >= at_time", [1, 2, 3, 4]),
        ("zoned <> at_time", []),
        ("CAST(zoned AS DATE) = DATE '2026-02-01'", [1]),
        ("CAST(zoned AS DATE) = day", [1, 2, 3, 4]),
        ("CAST(zoned AS TIMESTAMP(6)) = at_time", [1, 2, 3, 4]),
        ("CAST(zoned AS TIMESTAMP(0)) = TIMESTAMP '2026-03-07 12:00:00'", [2]),
        ("zoned + INTERVAL '1' DAY = TIMESTAMP '2026-03-08 12:00:00.987654'", [2]),
        ("zoned - INTERVAL '1' DAY = TIMESTAMP '2026-10-31 12:00:00'", [3]),
        ("zoned + INTERVAL '1' MONTH = TIMESTAMP '2026-03-01 02:30:00'", [1]),
        ("(zoned, id) > (TIMESTAMP '2026-02-01 02:30:00', 1)", [2, 3]),
        ("(zoned - at_time) DAY TO SECOND > INTERVAL '1' HOUR", []),
        ("DATE_TRUNC('day', zoned) = TIMESTAMP '2026-02-01 00:00:00'", [1]),
        ("DATE_TRUNC('month', zoned) = DATE '2026-02-01'", [1]),
        ("EXTRACT(DAY FROM zoned) = 1", [1, 3]),
        ("EXTRACT(QUARTER FROM zoned) = 4", [3, 4]),
    ];

    /// <summary>Months are added by the databases that have them; ChalkQL adds none itself and says so.</summary>
    private static bool Runs(string written, string place) =>
        !written.Contains("MONTH", StringComparison.Ordinal) || place is "duckdb" or "duckdb-arrow" or "postgresql";

    /// <summary>Read in UTC in a select list, whatever the database's session says.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_timestamp_with_a_time_zone_is_read_in_utc(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (written, worth) in Columns.Where(c => Runs(c.Written, place)))
        {
            var expected = Deals.Select(d => $"{d.Id}|{Text(d.At is { } at ? worth(at, d.Months!.Value) : null)}");
            var answered = await RowsAsync(engine, $"SELECT id, {written} FROM deals ORDER BY id");
            Assert.Equal((written, string.Join("  ", expected)), (written, string.Join("  ", answered)));
        }
    }

    /// <summary>And in a condition, whose wrong answer would be rows missing and nothing said.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_condition_reads_one_in_utc(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (written, kept) in Filters.Where(f => Runs(f.Written, place)))
        {
            var answered = await RowsAsync(engine, $"SELECT id FROM deals WHERE {written} ORDER BY id");
            Assert.Equal((written, string.Join(" ", kept)), (written, string.Join(" ", answered)));
        }
    }

    /// <summary>
    /// A bound value is read in UTC too: an instant as a date and a day before it, and a wall clock as an
    /// instant.
    /// </summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("duckdb")]
    [InlineData("duckdb-arrow")]
    [InlineData("postgresql")]
    public async Task A_bound_value_is_read_in_utc(string place)
    {
        await using var engine = await EngineAsync(place);
        var instant = new DateTimeOffset(2026, 2, 1, 2, 30, 0, TimeSpan.Zero);
        var afterTheChange = new DateTimeOffset(2026, 3, 8, 12, 0, 0, TimeSpan.Zero);
        var wallClock = new DateTime(2026, 2, 1, 2, 0, 0);

        Assert.Equal(
            ["1"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE day = CAST(CAST(? AS TIMESTAMP(6) WITH LOCAL TIME ZONE) AS DATE)", instant));
        Assert.Equal(
            ["2", "3"],
            await RowsAsync(
                engine,
                "SELECT id FROM deals WHERE zoned >= CAST(? AS TIMESTAMP(6) WITH LOCAL TIME ZONE) - INTERVAL '1' DAY ORDER BY id",
                afterTheChange));
        Assert.Equal(
            ["1", "2", "3"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE zoned > CAST(? AS TIMESTAMP(6)) ORDER BY id", wallClock));
        Assert.Equal(["1", "2", "3"], await RowsAsync(engine, "SELECT id FROM deals WHERE zoned >= ? ORDER BY id", instant));
    }

    /// <summary>
    /// The databases still do the work, and are told the zone. A comparison leaves the column as it is, so
    /// an index on it is still read.
    /// </summary>
    [Theory]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task The_statement_sent_says_which_zone(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Contains(
            "\"zoned\" > (TIMESTAMP '2026-02-01 01:00:00' AT TIME ZONE 'UTC')",
            await SentAsync(engine, "SELECT id FROM deals WHERE zoned > TIMESTAMP '2026-02-01 01:00:00'"));
        Assert.Contains(
            "CAST((\"zoned\" AT TIME ZONE 'UTC') AS DATE) = DATE '2026-02-01'",
            await SentAsync(engine, "SELECT id FROM deals WHERE CAST(zoned AS DATE) = DATE '2026-02-01'"));
        Assert.Contains(
            "(((\"zoned\" AT TIME ZONE 'UTC') + INTERVAL '1' MONTH) AT TIME ZONE 'UTC')",
            await SentAsync(engine, "SELECT id, zoned + INTERVAL '1' MONTH FROM deals"));

        // An hour is an hour in any zone, and a cast that drops digits is ChalkQL's to do.
        Assert.Contains("\"zoned\" + INTERVAL '30' HOUR", await SentAsync(engine, "SELECT id, zoned + INTERVAL '30' HOUR FROM deals"));
        Assert.DoesNotContain("CAST(", await SentAsync(engine, "SELECT id, CAST(zoned AS TIMESTAMP(0)) FROM deals"));
    }

    /// <summary>
    /// What the tests above stand on: these sessions are in New York, where the first deal is on the last day
    /// of January, so a statement that names no zone is answered otherwise.
    /// </summary>
    [Fact]
    public async Task The_databases_read_one_in_new_york_when_no_zone_is_named()
    {
        const string sql = "SELECT CAST(CAST(zoned AS DATE) AS VARCHAR(10)) FROM deals WHERE id = 1";
        var ct = TestContext.Current.CancellationToken;

        await using var duckdb = await HeldAsync(await DuckFileAsync());
        await using var duckCommand = duckdb.CreateCommand();
        duckCommand.CommandText = sql;
        Assert.Equal("2026-01-31", await duckCommand.ExecuteScalarAsync(ct));

        await using var pg = new NpgsqlConnection(await PostgresDatabaseAsync());
        await pg.OpenAsync(ct);
        await using var pgCommand = new NpgsqlCommand(sql, pg);
        Assert.Equal("2026-01-31", await pgCommand.ExecuteScalarAsync(ct));
    }
}
