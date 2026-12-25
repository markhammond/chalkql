using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A timestamp cast to fewer digits of a second is cut to them, towards the past, wherever its table is.
/// PostgreSQL and DuckDB round such a cast, so <c>CAST(ts AS TIMESTAMP)</c>, which keeps whole seconds,
/// came back from them a second later than it did in process.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class TimestampCutTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, Deals)
{
    /// <summary>Digits a rounding would carry, into the next year for one; and before 1970, where a cut is not towards zero.</summary>
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 3, 7, 12, 0, 0, 987).AddTicks(6540), 1),
        Deal.Of(2, new DateTime(2025, 12, 31, 23, 59, 59, 999).AddTicks(9990), 1),
        Deal.Of(3, new DateTime(1969, 12, 31, 23, 59, 58, 600).AddTicks(9990), 1),
        Deal.Of(4, new DateTime(1900, 1, 1, 0, 0, 0, 500), 1),
        Deal.Of(5, new DateTime(2026, 3, 7, 12, 0, 0), 1),
        new(6, null, null, null, 1),
    ];

    private static DateTime Cut(DateTime at, int digits)
    {
        var unit = TimeSpan.TicksPerSecond / (long)Math.Pow(10, digits);
        return at.AddTicks(-(at.Ticks % unit));
    }

    private static DateTimeOffset Utc(DateTime at) => new(at, TimeSpan.Zero);

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_cast_to_fewer_digits_cuts_them(string place)
    {
        await using var engine = await EngineAsync(place);
        List<(string Written, Func<DateTime, object?> Worth)> casts = [("CAST(at_time AS TIMESTAMP)", at => Cut(at, 0))];
        for (var digits = 0; digits <= 6; digits++)
        {
            var kept = digits;
            casts.Add(($"CAST(at_time AS TIMESTAMP({kept}))", at => Cut(at, kept)));
            casts.Add(($"CAST(zoned AS TIMESTAMP({kept}))", at => Cut(at, kept)));
            casts.Add(($"CAST(zoned AS TIMESTAMP({kept}) WITH LOCAL TIME ZONE)", at => Utc(Cut(at, kept))));
            casts.Add(($"CAST(at_time AS TIMESTAMP({kept}) WITH LOCAL TIME ZONE)", at => Utc(Cut(at, kept))));
        }

        // The time of day, written out: a time's own text shows no seconds.
        casts.Add(("CAST(CAST(at_time AS TIME) AS VARCHAR)", at => at.ToString("HH:mm:ss", null)));
        casts.Add(("CAST(CAST(zoned AS TIME) AS VARCHAR)", at => at.ToString("HH:mm:ss", null)));

        foreach (var (written, worth) in casts)
        {
            var expected = Deals.Select(d => $"{d.Id}|{Text(d.At is { } at ? worth(at) : null)}");
            var answered = await RowsAsync(engine, $"SELECT id, {written} FROM deals ORDER BY id");
            Assert.Equal((written, string.Join("  ", expected)), (written, string.Join("  ", answered)));
        }
    }

    /// <summary>In a condition and a grouping, whose wrong answers would be other rows and nothing said.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_condition_and_a_group_cut_them_too(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Equal(
            ["1", "5"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE CAST(at_time AS TIMESTAMP) = TIMESTAMP '2026-03-07 12:00:00' ORDER BY id"));
        Assert.Equal(
            ["1", "5"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE CAST(zoned AS TIMESTAMP) = TIMESTAMP '2026-03-07 12:00:00' ORDER BY id"));
        Assert.Equal(
            ["2", "3", "4"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE CAST(at_time AS TIMESTAMP(3)) < TIMESTAMP '2026-01-01 00:00:00' ORDER BY id"));
        Assert.Equal(
            ["2025-12-31 23:59:59.000000|1", "2026-03-07 12:00:00.000000|2"],
            await RowsAsync(
                engine,
                "SELECT CAST(at_time AS TIMESTAMP) AS second_of, COUNT(*) FROM deals WHERE at_time > TIMESTAMP '2000-01-01 00:00:00' "
                + "GROUP BY CAST(at_time AS TIMESTAMP) ORDER BY second_of"));
    }

    /// <summary>The databases still do it for whole seconds and milliseconds, which they have a unit for.</summary>
    [Theory]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task A_database_is_asked_to_cut_seconds_and_milliseconds(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Contains("DATE_TRUNC('second', \"at_time\")", await SentAsync(engine, "SELECT id, CAST(at_time AS TIMESTAMP) FROM deals"));
        Assert.Contains(
            "DATE_TRUNC('milliseconds', \"at_time\") > ",
            await SentAsync(engine, "SELECT id FROM deals WHERE CAST(at_time AS TIMESTAMP(3)) > TIMESTAMP '2026-01-01 00:00:00'"));
        Assert.Contains(
            "(DATE_TRUNC('second', (\"zoned\" AT TIME ZONE 'UTC')) AT TIME ZONE 'UTC')",
            await SentAsync(engine, "SELECT id, CAST(zoned AS TIMESTAMP(0) WITH LOCAL TIME ZONE) FROM deals"));
        Assert.DoesNotContain("CAST(", await SentAsync(engine, "SELECT id, CAST(at_time AS TIMESTAMP(1)) FROM deals"));
    }
}
