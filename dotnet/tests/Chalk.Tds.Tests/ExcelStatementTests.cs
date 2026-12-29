using System.Globalization;
using Chalk.Client;
using Chalk.Sources.Poco;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Every data statement recorded from Excel's SQL Server connector, sent word for word through the
/// endpoint. The rows wanted are worked out here from the trades themselves, by the step a person took in
/// Excel, and not taken from what the endpoint returned.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ExcelStatementTests(SharedSidecar sidecar)
{
    /// <summary>The recorder's own tables: the desk's trades, and the names of four currencies, one of which nobody traded.</summary>
    private const int Count = 200;

    private sealed record Currency(string Code, string Name);

    private static readonly Currency[] Currencies = [new("EUR", "Euro"), new("GBP", "Pound sterling"), new("JPY", "Yen"), new("CHF", "Swiss franc")];

    /// <summary>What a statement returns: its rows, whether their order is asked for, and which columns are compared.</summary>
    private sealed record Wanted(IEnumerable<object?[]> Rows, bool Ordered, Func<object?[], object?[]>? Of = null);

    private static readonly IReadOnlyList<Trade> All = Trades(Count);

    /// <summary>A whole trade, by the columns that tell one from another; each column's own value is <c>ValueTests</c>' to check.</summary>
    private static Wanted Whole(IEnumerable<Trade> trades) =>
        new(trades.Select(t => new object?[] { 17, t.Id, t.Symbol, t.Qty, t.Note }), Ordered: true, r => [r.Length, r[0], r[1], r[2], r[10]]);

    private static Wanted Merged(IEnumerable<(Trade? Trade, Currency? Currency)> pairs) =>
        new(pairs.Select(p => new object?[] { 18, p.Trade?.Id, p.Trade?.Symbol, p.Currency?.Name }), Ordered: false, r => [r.Length, r[0], r[1], r[17]]);

    private static IEnumerable<(Trade? Trade, Currency? Currency)> Matches =>
        All.Select(t => ((Trade?)t, (Currency?)Currencies.Single(c => c.Code == t.Symbol)));

    private static IEnumerable<object?[]> Grouped(Func<IGrouping<string, Trade>, object?[]> of) => All.GroupBy(t => t.Symbol).Select(of);

    private static DateTime Midnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue);

    private static string Text(decimal price) => price.ToString("0.0000000000", CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, Wanted> Steps = new(StringComparer.Ordinal)
    {
        ["open-table"] = Whole(All),
        ["skip-and-take"] = Whole(All),
        ["read-whole-table"] = Whole(All),
        ["choose-columns"] = new(All.Select(t => new object?[] { t.Id, Midnight(t.Day), t.At }), Ordered: true),
        ["sort"] = new(All.OrderByDescending(t => t.Price).ThenBy(t => t.Id).Select(t => new object?[] { t.Id, t.Price }), Ordered: true),
        ["top-five-sorted"] = Whole(All.OrderByDescending(t => t.Price)),
        ["distinct"] = new(new object?[][] { ["EUR"], ["GBP"], ["JPY"] }, Ordered: false),
        ["row-count"] = new([[(long)Count]], Ordered: true),

        // Excel asks for a binary column's place and not its value, with a constant of three bytes.
        ["top-five"] = new(
            All.OrderByDescending(t => t.Price).Take(5).Select(t => new object?[] { 17, t.Id, t.Price, "D34D34" }),
            Ordered: true,
            r => [r.Length, r[0], r[3], Convert.ToHexString((byte[])r[13]!)]),

        ["filter-number-text-date"] = Whole(All.Where(t => t.Qty > 500 && t.Symbol == "EUR" && t.Day >= new DateOnly(2026, 12, 10))),
        ["filter-this-month"] = new(
            All.Where(t => t.Day.Month == 12).Select(t => new object?[] { t.Id, Midnight(t.Day) }), Ordered: true),
        ["filter-contains-and-not-blank"] = new(
            All.Where(t => t.Symbol.Contains('P') && t.Note is not null).Select(t => new object?[] { t.Id, t.Symbol, t.Note }), Ordered: true),
        ["filter-list-and-date-time"] = Whole(All.Where(t =>
            t.Symbol is "EUR" or "JPY" && t.At >= Open.AddHours(1) && t.At < Open.AddHours(2.5)
            && t.Note is not null && t.Note.StartsWith('n') && !t.Symbol.EndsWith('X') && t.Live)),
        ["append-first"] = new(All.Where(t => t.Id < 4).Select(t => new object?[] { t.Id, t.Symbol }), Ordered: true),
        ["append-second"] = new(All.Where(t => t.Id > 197).Select(t => new object?[] { t.Id, t.Symbol }), Ordered: true),

        ["group"] = new(
            Grouped(g => [g.Key, (long)g.Count(), g.Sum(t => t.Qty), g.Max(t => t.Price), g.Min(t => t.Price), (double)g.Average(t => t.Price)]), Ordered: false),
        ["load-group"] = new(
            Grouped(g => [g.Key, (long)g.Count(), g.Sum(t => t.Qty), (double)g.Average(t => t.Price)]), Ordered: false),
        ["filter-after-group"] = new(
            Grouped(g => [g.Key, g.Sum(t => t.Qty)]).Where(r => (long)r[1]! > 665_000), Ordered: false),
        ["pivot"] = new(
            All.GroupBy(t => t.Day).Select(d => new object?[] { Midnight(d.Key), Sum(d, "EUR"), Sum(d, "GBP"), Sum(d, "JPY") }), Ordered: false),
        ["unpivot"] = new(
            All.SelectMany(t => new object?[][] { [t.Id, "Price", (double)t.Price], [t.Id, "Score", t.Score] }), Ordered: true),

        ["merge-left"] = Merged(Matches),
        ["merge-inner"] = Merged(Matches),
        ["merge-right"] = Merged(Matches.Append((null, Currencies[3]))),
        ["merge-full"] = Merged(Matches.Append((null, Currencies[3]))),
        ["merge-anti"] = new([["CHF", "Swiss franc"]], Ordered: true),

        ["conditional-column"] = new(
            All.Select(t => new object?[] { t.Id, t.Qty, t.Live, t.Qty >= 10_000 ? "Large" : t.Live ? "Small live" : "Small" }), Ordered: false),
        ["replace-blank"] = new(All.Select(t => new object?[] { t.Id, t.Note, t.Note ?? "none" }), Ordered: false),
        ["arithmetic"] = new(
            All.Select(t => new object?[]
            {
                t.Id, t.Qty, t.Price, t.Score, t.Qty * t.Price, Math.Round(t.Price / t.Qty, 6, MidpointRounding.AwayFromZero), Math.Floor(t.Price), Math.Ceiling(t.Price), t.Qty % 7,
            }),
            Ordered: false,
            r => [r[0], r[1], r[2], r[3], r[4], Math.Round((decimal)r[5]!, 6, MidpointRounding.AwayFromZero), r[6], r[7], Convert.ToInt64(r[8], CultureInfo.InvariantCulture)]),
        ["number-functions"] = new(
            All.Select(t => new object?[] { t.Id, t.Price, Math.Round(t.Price, 1, MidpointRounding.AwayFromZero), t.Price }), Ordered: false),
        ["text-functions"] = new(
            All.Select(t => new object?[] { t.Id, t.Symbol, t.Symbol.ToUpperInvariant(), t.Symbol[..1], 3L }), Ordered: false, Lengths(4)),
        ["text-functions-more"] = new(
            All.Select(t => new object?[]
            {
                t.Id, t.Symbol, t.Note, t.Symbol.ToLowerInvariant(), t.Symbol[^2..], t.Symbol[1..2], t.Note?.Trim(),
                t.Symbol.Replace('P', 'Q'), t.Note is null ? null : t.Symbol + "-" + t.Note,
            }),
            Ordered: false),
        ["date-functions"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), (long)t.Day.Year, (long)t.Day.Month, Midnight(t.Day.AddDays(7)) }), Ordered: false, Lengths(2, 3)),
        ["day-and-hour"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), t.At, (long)t.Day.Day, (long)t.At.Hour }), Ordered: false, Lengths(3, 4)),
        ["start-of-month"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), new DateTime(t.Day.Year, t.Day.Month, 1) }), Ordered: false),
        ["add-months-quarters-years"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), Midnight(t.Day.AddMonths(1)), Midnight(t.Day.AddMonths(3)), Midnight(t.Day.AddYears(-1)) }), Ordered: false),
        ["add-months-to-date-time"] = new(
            All.Select(t => new object?[] { t.Id, t.At, t.Stamped, t.At.AddMonths(2), t.Stamped.AddMonths(-1) }), Ordered: false),
        ["end-of-month"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), new DateTime(t.Day.Year, t.Day.Month, DateTime.DaysInMonth(t.Day.Year, t.Day.Month)) }), Ordered: false),
        ["start-and-end-of-year"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), new DateTime(t.Day.Year, 1, 1), new DateTime(t.Day.Year, 12, 31) }), Ordered: false),
        ["start-of-quarter"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), new DateTime(t.Day.Year, ((t.Day.Month - 1) / 3 * 3) + 1, 1) }), Ordered: false),
        ["filter-added-months"] = new(
            All.Where(t => t.Day.AddMonths(t.Id) < new DateOnly(2027, 3, 4)).Select(t => new object?[] { t.Id, Midnight(t.Day) }), Ordered: true),
        ["change-type-to-text"] = new(
            All.Select(t => new object?[] { t.Id, t.Qty, t.Price, t.Id.ToString(CultureInfo.InvariantCulture), t.Qty, Text(t.Price) }), Ordered: false),
        ["change-type-of-dates"] = new(
            All.Select(t => new object?[] { t.Id, Midnight(t.Day), t.At, Midnight(t.Day), t.At.Date }), Ordered: false),
    };

    public static TheoryData<string> Names => [.. Steps.Keys.Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_recorded_statement_returns_the_rows_its_step_asks_for(string name)
    {
        await using var engine = await EngineAsync();
        await using var host = await TdsHost.StartAsync(engine);
        var wanted = Steps[name];

        var rows = await host.QueryAsync(File.ReadAllText(Path.Combine(Folder, name + ".sql")));

        var actual = rows.Select(wanted.Of ?? (r => r)).Select(Written);
        var expected = wanted.Rows.Select(Written);
        Assert.Equal(
            wanted.Ordered ? expected : expected.Order(StringComparer.Ordinal),
            wanted.Ordered ? actual : actual.Order(StringComparer.Ordinal));
    }

    /// <summary>A statement added to the recordings and not to the table above would be one nothing checks.</summary>
    [Fact]
    public void Every_recorded_statement_is_checked() =>
        Assert.Equal(
            Directory.GetFiles(Folder, "*.sql").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal),
            Steps.Keys.Order(StringComparer.Ordinal));

    private static long? Sum(IEnumerable<Trade> trades, string symbol)
    {
        var quantities = trades.Where(t => t.Symbol == symbol).Select(t => t.Qty).ToList();
        return quantities.Count == 0 ? null : quantities.Sum();
    }

    /// <summary>A count or a part of a date, as the number it is whichever integer it came as.</summary>
    private static Func<object?[], object?[]> Lengths(params int[] columns) =>
        row => [.. row.Select((v, i) => columns.Contains(i) ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : v)];

    /// <summary>A row in text, each value with its type, and a number without the noughts at its end.</summary>
    private static string Written(object?[] row) =>
        string.Join(" | ", row.Select(v => v switch
        {
            null => "null",
            decimal d => $"decimal {d / 1.0000000000000000000000000000m}",
            double d => "double " + Math.Round(d, 9).ToString("R", CultureInfo.InvariantCulture),
            DateTime d => "datetime " + d.ToString("O", CultureInfo.InvariantCulture),
            _ => v.GetType().Name + " " + Convert.ToString(v, CultureInfo.InvariantCulture),
        }));

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("main")
            .AddTable("trades", All, t => t.UniqueKey(x => x.Id))
            .AddTable("currencies", Currencies, t => t.UniqueKey(x => x.Code))
            .Build();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    private static readonly string Folder = Find();

    private static string Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var folder = Path.Combine(directory.FullName, "corpus", "excel-sqlserver", "mac-16.118", "data");
            if (Directory.Exists(folder))
            {
                return folder;
            }
        }

        throw new InvalidOperationException("the recorded statements are not above the test's build output");
    }
}
