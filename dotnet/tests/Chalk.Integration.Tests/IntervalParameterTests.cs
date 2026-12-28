using Chalk.Catalog;
using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An interval bound to a parameter is as long as the one written out, wherever the arithmetic runs. A
/// count of months reached PostgreSQL and DuckDB as a plain number, which each took as days: one month moved
/// a date by one day, and no error said so. DuckDB's own reader refused a <see cref="TimeSpan"/>, and its
/// driver throws for one below zero.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class IntervalParameterTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, Deals)
{
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 1, 31, 23, 59, 59, 123).AddTicks(4560), 1),
        Deal.Of(2, new DateTime(2024, 2, 29, 0, 0, 0), 12),
        Deal.Of(3, new DateTime(2025, 12, 15, 12, 0, 0), 1),
        Deal.Of(4, new DateTime(1969, 12, 31, 23, 59, 59, 999), -10),
        Deal.Of(5, new DateTime(2026, 3, 31, 1, 0, 0), -1),
        new(6, null, null, null, 3),
    ];

    private static readonly TimeSpan[] Spans =
    [
        TimeSpan.Zero,
        TimeSpan.FromHours(54),
        TimeSpan.FromHours(-36),
        TimeSpan.FromMicroseconds(-1),
        new TimeSpan(400, 1, 2, 3, 456),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_time_span_moves_a_timestamp_by_its_length(string place)
    {
        await using var engine = await EngineAsync(place);
        var types = new[] { ChalkType.IntervalDay(nullable: true) };
        foreach (var span in Spans)
        {
            Assert.Equal(
                Deals.Select(d => $"{d.Id}|{Text(d.At + span)}|{Text(d.At - span)}|{Text(d.Zoned + span)}"),
                await RowsAsync(engine, "SELECT id, at_time + @x, at_time - @x, zoned + @x FROM deals ORDER BY id", types, span));

            // In a filter, so that a database computes it where it can.
            var end = new DateTime(2026, 2, 1);
            Assert.Equal(
                Deals.Where(d => d.At > end - span).Select(d => $"{d.Id}"),
                await RowsAsync(engine, "SELECT id FROM deals WHERE at_time > TIMESTAMP '2026-02-01 00:00:00.000000' - @x ORDER BY id", types, span));
            Assert.Equal(
                Deals.Where(d => end - d.At > span).Select(d => $"{d.Id}"),
                await RowsAsync(engine, "SELECT id FROM deals WHERE (TIMESTAMP '2026-02-01 00:00:00' - at_time) DAY TO SECOND > @x ORDER BY id", null, span));
        }

        Assert.Empty(await RowsAsync(engine, "SELECT id FROM deals WHERE at_time > at_time - @x", types, [null]));
    }

    /// <summary>What is moved may be the parameter, and NULL, which has no type of its own.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_date_that_is_a_parameter_is_moved(string place)
    {
        await using var engine = await EngineAsync(place);
        var to = new DateTime(2026, 2, 1);
        foreach (var (where, keeps) in new (string, Func<Deal, bool>)[]
        {
            ("at_time < @x + INTERVAL '1' DAY", d => d.At < to.AddDays(1)),
            ("at_time < TIMESTAMPADD(DAY, 1, @x)", d => d.At < to.AddDays(1)),
            ("at_time >= DATE_TRUNC('month', @x) - INTERVAL '2' DAY", d => d.At >= to.AddDays(-2)),
            ("TIMESTAMPDIFF(HOUR, @x, at_time) BETWEEN -1 AND 1", d => d.At is { } at && Math.Abs((at - to).TotalHours) < 2),
            ("@x IS NOT NULL AND EXTRACT(HOUR FROM CAST(@x AS TIMESTAMP)) = 0", _ => true),
        })
        {
            var sql = $"SELECT id FROM deals WHERE {where} ORDER BY id";
            Assert.Equal((where, string.Join(",", Deals.Where(keeps).Select(d => d.Id))), (where, string.Join(",", await RowsAsync(engine, sql, null, to))));
            Assert.Empty(await RowsAsync(engine, sql, null, [null]));
        }
    }

    /// <summary>A month is as long as the one it starts from, and ends where a shorter one does.</summary>
    [Theory]
    [InlineData("duckdb")]
    [InlineData("duckdb-arrow")]
    [InlineData("postgresql")]
    public async Task A_count_of_months_moves_a_date_by_months(string place)
    {
        await using var engine = await EngineAsync(place);
        var types = new[] { ChalkType.IntervalYear(nullable: true) };
        foreach (var months in new[] { 0, 1, -1, 13, -25 })
        {
            Assert.Equal(
                Deals.Select(d => $"{d.Id}|{Text(d.Day?.AddMonths(months))}|{Text(d.At?.AddMonths(months))}|{Text(d.At?.AddMonths(-months))}"),
                await RowsAsync(engine, "SELECT id, day + @x, at_time + @x, at_time - @x FROM deals ORDER BY id", types, months));
            Assert.Equal(
                Deals.Where(d => d.Day > new DateOnly(2026, 2, 28).AddMonths(-months)).Select(d => $"{d.Id}"),
                await RowsAsync(engine, "SELECT id FROM deals WHERE day > DATE '2026-02-28' - @x ORDER BY id", types, months));
        }

        // Or the statement says what it is.
        Assert.Equal(
            Deals.Select(d => $"{Text(d.Day?.AddMonths(2))}"),
            await RowsAsync(engine, "SELECT day + CAST(@x AS INTERVAL MONTH) FROM deals ORDER BY id", null, 2));
        Assert.Empty(await RowsAsync(engine, "SELECT id FROM deals WHERE day > day - @x", types, [null]));
    }

    /// <summary>ChalkQL adds no months itself, and says so rather than add another length.</summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    [InlineData("sqlite")]
    public async Task A_count_of_months_is_refused_where_no_database_adds_it(string place)
    {
        await using var engine = await EngineAsync(place);
        var refusal = await Assert.ThrowsAnyAsync<ChalkException>(() => RowsAsync(
            engine, "SELECT id FROM deals WHERE day > DATE '2026-02-28' - @x", [ChalkType.IntervalYear(nullable: true)], 1));
        Assert.Contains("month arithmetic is not implemented", refusal.Message, StringComparison.Ordinal);
    }

    private static async Task<List<string>> RowsAsync(ChalkEngine engine, string sql, ChalkType[]? types, params object?[] values)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, new PrepareOptions { ParameterTypes = types }, ct);
        await using var run = await engine.ExecuteAsync(prepared, new Dictionary<string, object?> { ["x"] = values[0] }, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join("|", row.Select(Text))));
            }
        }

        return rows;
    }
}
