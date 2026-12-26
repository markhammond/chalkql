using System.Globalization;
using Chalk.Client;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests;

/// <summary>
/// An interval added to a constant timestamp, which the planner works out, gives what it gives over a
/// column, which the executor works out. The planner used whole milliseconds, so the digits past them were
/// lost, and microseconds added nothing, even to a column.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConstantTimestampTests(SharedSidecar sidecar)
{
    private static readonly DateTime At = new DateTime(2026, 1, 31, 23, 59, 59, 123).AddTicks(4560);

    private sealed record Mark(int Id, DateTime AtTime);

    [Theory]
    [InlineData("{0} + INTERVAL '1' DAY", 864_000_000_000)]
    [InlineData("{0} - INTERVAL '1 02:03:04.005' DAY TO SECOND", -937_840_050_000)]
    [InlineData("TIMESTAMPADD(MICROSECOND, 5, {0})", 50)]
    [InlineData("TIMESTAMPADD(MICROSECOND, -1500, {0})", -15_000)]
    [InlineData("TIMESTAMPADD(MILLISECOND, 1, {0})", 10_000)]
    [InlineData("TIMESTAMPADD(HOUR, 6, {0})", 216_000_000_000)]
    public async Task A_constant_timestamp_keeps_its_microseconds(string written, long ticks)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var source = new PocoSourceBuilder("db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("marks", new[] { new Mark(1, At) })
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, ct);
        string[] operands =
            ["at_time", "TIMESTAMP '2026-01-31 23:59:59.123456'", "CAST('2026-01-31 23:59:59.123456' AS TIMESTAMP(6))"];

        foreach (var operand in operands)
        {
            var sum = string.Format(CultureInfo.InvariantCulture, written, operand);
            var prepared = await engine.PrepareAsync($"SELECT {sum} AS moved FROM marks", ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, ct: ct);
            var values = new List<object?>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    values.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => row[0]));
                }
            }

            Assert.Equal((operand, At.AddTicks(ticks)), (operand, Assert.IsType<DateTime>(Assert.Single(values))));
        }
    }
}
