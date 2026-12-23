using System.Globalization;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// Months, quarters and years added to a date or a timestamp, wherever its table is: the same day of the
/// month and time of day, or the last day of a shorter month, as .NET's <see cref="DateTime.AddMonths"/>
/// has it. ChalkQL once refused to work one out itself, so whether a statement ran depended on whether a
/// database could be sent it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class MonthArithmeticTests(SharedSidecar sidecar, SharedPostgres postgres)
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

    /// <summary>Each way of writing it, and the months it moves a row by.</summary>
    private static readonly (string Written, Func<Deal, int?> Months)[] Sums =
    [
        ("{0} + INTERVAL '1' MONTH", _ => 1),
        ("{0} - INTERVAL '1' MONTH", _ => -1),
        ("INTERVAL '2' MONTH + {0}", _ => 2),
        ("{0} + INTERVAL '1' YEAR", _ => 12),
        ("{0} - INTERVAL '1-2' YEAR TO MONTH", _ => -14),
        ("{0} + months * INTERVAL '1' MONTH", d => d.Months),
        ("{0} - months * INTERVAL '1' YEAR", d => -12 * d.Months),
        ("TIMESTAMPADD(MONTH, 1, {0})", _ => 1),
        ("TIMESTAMPADD(QUARTER, -1, {0})", _ => -3),
        ("TIMESTAMPADD(YEAR, 4, {0})", _ => 48),
        ("TIMESTAMPADD(MONTH, months, {0})", d => d.Months),
        ("TIMESTAMPADD(QUARTER, months, {0})", d => 3 * d.Months),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Months_quarters_and_years_move_a_date_as_dotnet_moves_one(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (written, months) in Sums)
        {
            var day = string.Format(CultureInfo.InvariantCulture, written, "day");
            var at = string.Format(CultureInfo.InvariantCulture, written, "at_time");
            var zoned = string.Format(CultureInfo.InvariantCulture, written, "zoned");

            Assert.Equal(
                Deals.Select(d => $"{d.Id}|{Text(Moved(d.Day, months(d)))}|{Text(Moved(d.At, months(d)))}|{Text(Moved(d.Zoned, months(d)))}"),
                await RowsAsync(engine, $"SELECT id, {day}, {at}, {zoned} FROM deals ORDER BY id"));
        }
    }

    /// <summary>Each unit an interval can be written in, below zero and in several fields, and what it adds.</summary>
    private static readonly (string Written, Func<DateTime, int?, DateTime?> Sum)[] Intervals =
    [
        ("at_time + INTERVAL '3' QUARTER", (at, _) => at.AddMonths(9)),
        ("at_time - INTERVAL '3' QUARTER", (at, _) => at.AddMonths(-9)),
        ("TIMESTAMPADD(QUARTER, -1, at_time)", (at, _) => at.AddMonths(-3)),
        ("at_time + INTERVAL '1-2' YEAR TO MONTH", (at, _) => at.AddMonths(14)),
        ("at_time + INTERVAL -'1' MONTH", (at, _) => at.AddMonths(-1)),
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

    /// <summary>
    /// An interval is as long in a database as it is in ChalkQL. Three quarters reached DuckDB as nine and
    /// two weeks as fourteen, and one below zero was a statement neither database could read.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task An_interval_is_as_long_wherever_it_is_added(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (written, sum) in Intervals)
        {
            var expected = Deals.Select(d => $"{d.Id}|{Text(d.At is { } at ? sum(at, d.Months) : null)}");
            var answered = await RowsAsync(engine, $"SELECT id, {written} FROM deals ORDER BY id");
            Assert.Equal((written, string.Join("  ", expected)), (written, string.Join("  ", answered)));
        }
    }

    /// <summary>In a filter, sent to a database that has intervals or kept from one that does not.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_filter_on_a_moved_date_keeps_the_same_rows_everywhere(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Equal(
            Deals.Where(d => Moved(d.Day, 1) < new DateOnly(2026, 3, 1)).Select(d => $"{d.Id}"),
            await RowsAsync(engine, "SELECT id FROM deals WHERE day + INTERVAL '1' MONTH < DATE '2026-03-01' ORDER BY id"));
        Assert.Equal(
            Deals.Where(d => d.At > Moved(new DateTime(2026, 3, 31, 12, 0, 0), -1)).Select(d => $"{d.Id}"),
            await RowsAsync(engine, "SELECT id FROM deals WHERE at_time > TIMESTAMP '2026-03-31 12:00:00' - INTERVAL '1' MONTH ORDER BY id"));
        Assert.Equal(
            Deals.Where(d => Moved(d.At, d.Months) >= new DateTime(2026, 2, 28)).Select(d => $"{d.Id}"),
            await RowsAsync(engine, "SELECT id FROM deals WHERE TIMESTAMPADD(MONTH, months, at_time) >= TIMESTAMP '2026-02-28 00:00:00' ORDER BY id"));
    }

    /// <summary>What the planner works out from constants is what the executor works out from the same values.</summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    public async Task A_constant_is_moved_as_a_column_is(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (written, months) in Sums.Where(s => !s.Written.Contains("months", StringComparison.Ordinal)))
        {
            foreach (var deal in Deals.Where(d => d.At is not null))
            {
                var day = string.Format(CultureInfo.InvariantCulture, written, $"DATE '{deal.Day:yyyy-MM-dd}'");
                var at = string.Format(CultureInfo.InvariantCulture, written, $"TIMESTAMP '{deal.At:yyyy-MM-dd HH:mm:ss.ffffff}'");

                Assert.Equal(
                    [$"{Text(Moved(deal.Day, months(deal)))}|{Text(Moved(deal.At, months(deal)))}"],
                    await RowsAsync(engine, $"SELECT {day}, {at}"));
            }
        }
    }

    /// <summary>
    /// A month before 30 March 23:00 is later than a month before 31 March 01:00, so rows in order of
    /// the column are not in order of the sum, and have to be sorted.
    /// </summary>
    [Theory]
    [InlineData("at_time - INTERVAL '1' MONTH")]
    [InlineData("(at_time - INTERVAL '1' MONTH) + INTERVAL '1' HOUR")]
    [InlineData("TIMESTAMPADD(MONTH, -1, at_time)")]
    public async Task An_order_on_a_moved_timestamp_is_sorted_for(string sum)
    {
        await using var engine = await EngineAsync("vectorised");
        var hours = sum.Contains("HOUR", StringComparison.Ordinal) ? 1 : 0;

        var rows = await RowsAsync(engine, $"SELECT {sum} AS moved FROM ordered ORDER BY moved");
        var numbered = await RowsAsync(engine, $"SELECT {sum} AS moved, ROW_NUMBER() OVER (ORDER BY {sum}) AS n FROM ordered ORDER BY n");

        var wanted = Deals.Where(d => d.At is not null).Select(d => d.At!.Value.AddMonths(-1).AddHours(hours)).Order().ToArray();
        Assert.Equal(wanted.Select(w => Text(w)), rows);
        Assert.Equal(wanted.Select((w, i) => $"{Text(w)}|{i + 1}"), numbered);
    }

    /// <summary>A result no timestamp holds is an error, never another date.</summary>
    [Theory]
    [InlineData("SELECT TIMESTAMPADD(YEAR, months * 1000, CAST(at_time AS TIMESTAMP(9))) FROM deals WHERE id = 1")]
    [InlineData("SELECT TIMESTAMPADD(MONTH, months * 2000000000, day) FROM deals WHERE id = 1")]
    [InlineData("SELECT TIMESTAMPADD(YEAR, months * 2000000000, day) FROM deals WHERE id = 1")]
    public async Task A_result_that_does_not_fit_is_an_error(string sql)
    {
        await using var engine = await EngineAsync("vectorised");

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => RowsAsync(engine, sql));

        Assert.Contains("overflow", failure.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static DateOnly? Moved(DateOnly? day, int? months) => months is { } by ? day?.AddMonths(by) : null;

    private static DateTime? Moved(DateTime? at, int? months) => months is { } by ? at?.AddMonths(by) : null;

    private static DateTimeOffset? Moved(DateTimeOffset? at, int? months) => months is { } by ? at?.AddMonths(by) : null;
}
