using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources.Poco;

namespace Chalk.Sample.FlightSql;

/// <summary>A trade on one of two desks.</summary>
public sealed record Trade(int Id, string Symbol, long Qty, decimal Price, DateOnly Day, int Desk);

/// <summary>A currency, which every desk reads.</summary>
public sealed record Currency(string Code, string Name);

/// <summary>
/// The sample's catalog: trades, each on a desk, under a policy that lets a person read their own desk's;
/// and currencies, which carry no policy. A person's desk comes from their sign-in.
/// </summary>
internal static class SampleData
{
    public static PocoSource Source() =>
        new PocoSourceBuilder("desk")
            .AddTable("trades", Trades(), t => t
                .UniqueKey(x => x.Id)
                .Entitlement(new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" }))
            .AddTable("currencies", Currencies(), t => t.UniqueKey(x => x.Code))
            .Build();

    /// <summary>The context a signed-in person's statements run with: their desk, from the sign-in's <c>desk</c> attribute.</summary>
    public static RequestContext? ContextFor(System.Security.Claims.ClaimsPrincipal user) =>
        int.TryParse(user.FindFirst("desk")?.Value, out var desk) ? RequestContext.Empty.With("desk", desk) : null;

    private static IReadOnlyList<Trade> Trades() =>
        [.. Enumerable.Range(1, 200).Select(i => new Trade(
            Id: i,
            Symbol: (i % 3) switch { 0 => "EUR", 1 => "JPY", _ => "GBP" },
            Qty: i * 100L,
            Price: Math.Round(1.25m + (i / 7m), 4),
            Day: new DateOnly(2026, 12, 1).AddDays(i % 20),
            Desk: 1 + (i % 2)))];

    private static IReadOnlyList<Currency> Currencies() =>
        [new("EUR", "Euro"), new("GBP", "Pound sterling"), new("JPY", "Yen")];
}
