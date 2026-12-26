using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An interval is as long in a database as it is in ChalkQL. Three quarters reached DuckDB as nine and two
/// weeks as fourteen, and one below zero was a statement neither database could read.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class IntervalLengthTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, Deals)
{
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 1, 31, 23, 59, 59, 123).AddTicks(4560), 1),
        Deal.Of(2, new DateTime(2024, 2, 29, 0, 0, 0), 12),
        Deal.Of(3, new DateTime(2024, 1, 30, 6, 30, 0), 1),
        Deal.Of(4, new DateTime(2025, 12, 15, 12, 0, 0), 1),
        Deal.Of(5, new DateTime(1969, 12, 31, 23, 59, 59, 999), -10),
        Deal.Of(6, new DateTime(1900, 3, 31, 1, 2, 3), -1),
        Deal.Of(7, new DateTime(2026, 3, 30, 23, 0, 0), -1),
        Deal.Of(8, new DateTime(2026, 3, 31, 1, 0, 0), -1),
        Deal.Of(9, new DateTime(2026, 5, 31, 8, 0, 0), null),
        new(10, null, null, null, 3),
        Deal.Of(11, new DateTime(2026, 8, 31, 8, 0, 0), 0),
    ];

    /// <summary>Each unit of a fixed length an interval can be written in, below zero and in several fields.</summary>
    private static readonly (string Written, Func<DateTime, int?, DateTime?> Sum)[] Lengths =
    [
        ("at_time + INTERVAL '2' WEEK", (at, _) => at.AddDays(14)),
        ("TIMESTAMPADD(WEEK, months, at_time)", (at, count) => count is { } n ? at.AddDays(7 * n) : null),
        ("TIMESTAMPADD(DAY, -1, at_time)", (at, _) => at.AddDays(-1)),
        ("at_time + INTERVAL '100' DAY(3)", (at, _) => at.AddDays(100)),
        ("at_time + INTERVAL '1 02' DAY TO HOUR", (at, _) => at.AddHours(26)),
        ("at_time - INTERVAL '1 02:03:04.5' DAY TO SECOND", (at, _) => at.AddMilliseconds(-93_784_500)),
        ("at_time + INTERVAL '02:03' HOUR TO MINUTE", (at, _) => at.AddMinutes(123)),
        ("at_time + INTERVAL '1.5' SECOND", (at, _) => at.AddMilliseconds(1500)),
        ("TIMESTAMPADD(SECOND, -90, at_time)", (at, _) => at.AddSeconds(-90)),
        ("TIMESTAMPADD(MILLISECOND, 5, at_time)", (at, _) => at.AddMilliseconds(5)),
        ("TIMESTAMPADD(MICROSECOND, 5, at_time)", (at, _) => at.AddMicroseconds(5)),
    ];

    /// <summary>Months, quarters and years, which ChalkQL has a database add and does not add itself.</summary>
    private static readonly (string Written, Func<DateTime, int?, DateTime?> Sum)[] Months =
    [
        ("at_time + INTERVAL '3' QUARTER", (at, _) => at.AddMonths(9)),
        ("at_time - INTERVAL '3' QUARTER", (at, _) => at.AddMonths(-9)),
        ("TIMESTAMPADD(QUARTER, -1, at_time)", (at, _) => at.AddMonths(-3)),
        ("at_time + INTERVAL '1-2' YEAR TO MONTH", (at, _) => at.AddMonths(14)),
        ("at_time + INTERVAL -'1' MONTH", (at, _) => at.AddMonths(-1)),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public Task An_interval_is_as_long_wherever_it_is_added(string place) => AddedAsync(place, Lengths);

    [Theory]
    [InlineData("duckdb")]
    [InlineData("duckdb-arrow")]
    [InlineData("postgresql")]
    public Task A_database_adds_the_months_written(string place) => AddedAsync(place, Months);

    private async Task AddedAsync(string place, (string Written, Func<DateTime, int?, DateTime?> Sum)[] intervals)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (written, sum) in intervals)
        {
            var expected = Deals.Select(d => $"{d.Id}|{Text(d.At is { } at ? sum(at, d.Months) : null)}");
            var answered = await RowsAsync(engine, $"SELECT id, {written} FROM deals ORDER BY id");
            Assert.Equal((written, string.Join("  ", expected)), (written, string.Join("  ", answered)));
        }
    }
}
