using Chalk.Catalog;
using Chalk.Entitlements;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests.Data;

/// <summary>A trade, with one column of each type the ADO.NET provider's tests read (D379).</summary>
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
    int Desk);

/// <summary>An engine over in-process trades, and the ADO.NET data source over it.</summary>
public sealed class AdoNetDesk : IAsyncDisposable
{
    public required ChalkEngine Engine { get; init; }

    public required PocoSource Source { get; init; }

    public required ChalkDataSource DataSource { get; init; }

    public static readonly DateTime Open = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Unspecified);

    public static IReadOnlyList<Trade> Trades(int count) =>
        [.. Enumerable.Range(1, count).Select(i => new Trade(
            Id: i,
            Symbol: (i % 3) switch { 0 => "EUR", 1 => "JPY", _ => "GBP" },
            Qty: i * 100L,
            Price: 1.25m + i,
            Score: i / 4.0,
            Live: i % 2 == 0,
            Day: new DateOnly(2026, 12, 1).AddDays(i % 5),
            At: Open.AddMinutes(i),
            Stamped: new DateTimeOffset(Open.AddMinutes(i), TimeSpan.Zero),
            Ref: new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)i]),
            Note: i % 4 == 0 ? null : "n" + i,
            Desk: i % 2))];

    public static async Task<AdoNetDesk> CreateAsync(
        SharedSidecar sidecar,
        IReadOnlyList<Trade>? trades = null,
        ChalkDataSourceOptions? options = null,
        TableEntitlementDescriptor? entitlement = null,
        int batchSize = 4096,
        Microsoft.Extensions.Logging.ILoggerFactory? loggers = null,
        RedactionOptions? redaction = null,
        Func<IQueryPlanner, IQueryPlanner>? planner = null)
    {
        var source = new PocoSourceBuilder("desk")
            .AddTable("trades", trades ?? Trades(12), t =>
            {
                t.UniqueKey(x => x.Id);
                if (entitlement is not null)
                {
                    t.Entitlement(entitlement);
                }
            })
            .Build();
        var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [source],
                Planner = planner is null ? sidecar.CreatePlanner() : planner(sidecar.CreatePlanner()),
                Execution = new ExecutionOptions { BatchSize = batchSize },
                LoggerFactory = loggers,
                Redaction = redaction ?? new RedactionOptions(),
            },
            TestContext.Current.CancellationToken);
        return new AdoNetDesk
        {
            Engine = engine,
            Source = source,
            DataSource = options is null ? engine.AsDataSource() : engine.AsDataSource(options),
        };
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await Engine.DisposeAsync();
    }
}
