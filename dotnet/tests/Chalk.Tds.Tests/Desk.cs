using Chalk.Client;
using Chalk.Sources.Poco;

namespace Chalk.Tds.Tests;

/// <summary>A trade, with one column of each type the endpoint sends, as it is held or as text.</summary>
public sealed record Trade(
    int Id,
    string Symbol,
    long Qty,
    decimal Price,
    double Score,
    bool Live,
    DateOnly Day,
    DateTime At,
    DateTimeOffset Stamped,
    Guid Ref,
    string? Note,
    TimeSpan Span,
    int[] Tags,
    byte[] Blob,
    TimeOnly Clock,
    short Lots,
    float Ratio);

/// <summary>An engine over in-process trades.</summary>
public static class Desk
{
    public static readonly DateTime Open = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Unspecified);

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Trade TradeOf(int i) => new(
        Id: i,
        Symbol: (i % 3) switch { 0 => "EUR", 1 => "JPY", _ => "GBP" },
        Qty: i * 100L,
        Price: 1.25m + i,
        Score: i / 4.0,
        Live: i % 2 == 0,
        Day: new DateOnly(2026, 12, 1).AddDays(i % 5),
        At: Open.AddMinutes(i).AddTicks(1230 * i),
        Stamped: new DateTimeOffset(Open.AddMinutes(i), TimeSpan.Zero),
        Ref: new Guid(i, 2, 3, [4, 5, 6, 7, 8, 9, 10, (byte)i]),
        Note: i % 4 == 0 ? null : "n" + i + " \u00e9\u4e2d",
        Span: TimeSpan.FromSeconds(90_061.5 * i),
        Tags: [i, i * 10],
        Blob: [(byte)i, 0, 255],
        Clock: new TimeOnly(9, 30, i % 60, 250),
        Lots: (short)-i,
        Ratio: i / 8f);

    public static IReadOnlyList<Trade> Trades(int count) => [.. Enumerable.Range(1, count).Select(TradeOf)];

    public static async Task<ChalkEngine> EngineAsync(SharedSidecar sidecar, int count = 12, int batchSize = 4096)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .AddTable("trades", Trades(count), t => t.UniqueKey(x => x.Id))
            .Build();
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { BatchSize = batchSize },
            },
            Ct);
    }
}
