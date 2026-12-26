using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>A timestamp's date is the same date wherever its table is, in a select list and in a condition.</summary>
[Collection(SidecarCollection.Name)]
public sealed class TimestampDateTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, Deals)
{
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 3, 7, 12, 0, 0, 987).AddTicks(6540), 1),
        Deal.Of(2, new DateTime(2025, 12, 31, 23, 59, 59, 999).AddTicks(9990), 1),
        Deal.Of(3, new DateTime(1969, 12, 31, 23, 59, 58, 600).AddTicks(9990), 1),
        Deal.Of(4, new DateTime(2026, 3, 7), 1),
        new(5, null, null, null, 1),
    ];

    /// <summary>
    /// A cast to a date drops the time of day. SQLite has no dates and read one as the number 2026, so a filter
    /// on it kept no row there.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_timestamp_s_date_is_a_date_everywhere(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Equal(
            Deals.Select(d => $"{d.Id}|{Text(d.Day)}|{Text(d.Day?.ToDateTime(TimeOnly.MinValue))}"),
            await RowsAsync(engine, "SELECT id, CAST(at_time AS DATE), CAST(day AS TIMESTAMP(3)) FROM deals ORDER BY id"));
        Assert.Equal(
            ["1", "4"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE CAST(at_time AS DATE) = DATE '2026-03-07' ORDER BY id"));
        Assert.Equal(
            ["1", "4"],
            await RowsAsync(engine, "SELECT id FROM deals WHERE day > TIMESTAMP '2026-03-06 12:00:00' ORDER BY id"));
    }
}
