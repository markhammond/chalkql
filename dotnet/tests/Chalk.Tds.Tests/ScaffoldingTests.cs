// The tool's own classes are public and in namespaces named Internal, since only the tool is meant to call them.
#pragma warning disable EF1001

using System.Reflection;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.TestKit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.EntityFrameworkCore.Scaffolding.Metadata;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.Tds.Tests.Desk;
using static Chalk.Tds.Tests.SystemTableTests;

namespace Chalk.Tds.Tests;

/// <summary>
/// Entity Framework Core's own scaffolding, which reads a SQL Server through <c>sys</c> and writes classes for its
/// tables, run against the endpoint. What runs is what <c>dotnet ef dbcontext scaffold</c> runs, with Microsoft's
/// provider; only the command line around it is not.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ScaffoldingTests(SharedSidecar sidecar)
{
    private const string Provider = "Microsoft.EntityFrameworkCore.SqlServer";

    /// <summary>
    /// Reads the host's rows into memory, for <c>Same</c> to ask one query of both and compare the answers.
    /// </summary>
    private const string Compared = """
            var trades = await db.Trades.Include(t => t.SymbolNavigation).Include(t => t.Fills).ThenInclude(f => f.VenueNavigation).ToListAsync();
            var held = new Sets(trades.AsQueryable(), trades.SelectMany(t => t.Fills).AsQueryable(), (await db.Currencies.ToListAsync()).AsQueryable(), (await db.Venues.ToListAsync()).AsQueryable());
            Said.Add(trades.Count + " trades, " + held.Fills.Count() + " fills, " + held.Currencies.Count() + " currencies");
            async Task Same<T>(string name, Func<Sets, IQueryable<T>> ask)
            {
                var (sent, here) = (ask(new Sets(db.Trades, db.Fills, db.Currencies, db.Venues)), ask(held));
                var ordered = sent.Expression.ToString().Contains("OrderBy", StringComparison.Ordinal);
                IEnumerable<string> Written(IEnumerable<T> rows) => ordered ? rows.Select(v => Write(v)) : rows.Select(v => Write(v)).Order(StringComparer.Ordinal);
                var (told, expected) = (string.Join(" ; ", Written(await sent.ToListAsync())), string.Join(" ; ", Written(here)));
                Said.Add(expected.Length > 0 && told == expected ? "same" : name + ": " + told + " and in memory " + expected);
            }

            var (least, part, day, guid) = (400L, "u", new DateOnly(2026, 12, 2), trades[3].Ref);
            string? none = null;
            var (symbols, many) = (new[] { "EUR", "GBP" }, Enumerable.Range(5, 60).ToArray());
            """;

    private const string Sets = "private sealed record Sets(IQueryable<Trade> Trades, IQueryable<Fill> Fills, IQueryable<Currency> Currencies, IQueryable<Venue> Venues);";

    /// <summary>What the tool warns of here, and all it warns of: a caller cannot be told that they see everything.</summary>
    private const string Warning = "The database user has not been granted 'VIEW DEFINITION' rights.";

    [Fact]
    public async Task The_tool_reads_the_tables_the_host_has()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var (model, warnings) = Read(host.ConnectionString());

        Assert.StartsWith(Warning, Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal("chalk", model.DatabaseName);
        Assert.Equal("main", model.DefaultSchema);
        Assert.Empty(model.Sequences);
        Assert.All(model.Tables, t => Assert.IsNotType<DatabaseView>(t));
        Assert.Equal(
            """
            main.currencies
              Code nvarchar(max) not null
              Name nvarchar(max) not null
              key PK_currencies (Code)
            main.fills
              TradeId int not null
              Number int not null
              Venue nvarchar(max)
              Price decimal(28, 10) not null
              key PK_fills (TradeId, Number)
              FK_fills_venues (Venue) to ref.venues (Code)
              fk_fills_trades_0 (TradeId) to main.trades (Id)
              index by_venue (Venue)
            main.trades
              Id int not null
              Symbol nvarchar(max) not null
              Qty bigint not null
              Price decimal(28, 10) not null
              Score float not null
              Live bit not null
              Day date not null
              At datetime2 not null
              Stamped datetimeoffset not null
              Ref uniqueidentifier not null
              Note nvarchar(max)
              Span nvarchar(max) not null
              Tags nvarchar(max)
              Blob varbinary(max) not null
              Clock time not null
              Lots smallint not null
              Ratio real not null
              key PK_trades (Id)
              fk_trades_currencies_0 (Symbol) to main.currencies (Code)
              index by_day (Day down, Symbol)
            ref.venues
              Code nvarchar(max) not null
              Country nvarchar(max) not null
              key PK_venues (Code)
            """,
            Text(model));
    }

    /// <summary>The tool's <c>--schema</c> and <c>--table</c>, which it writes into every statement it sends.</summary>
    [Theory]
    [InlineData("ref", "", "ref.venues", "")]
    [InlineData("main", "", "main.currencies main.fills main.trades", "FK_fills_venues")]
    [InlineData("", "trades", "main.trades", "fk_trades_currencies_0")]
    [InlineData("", "main.fills venues", "main.fills ref.venues", "fk_fills_trades_0")]
    [InlineData("ref", "[main].[trades]", "main.trades ref.venues", "fk_trades_currencies_0")]
    [InlineData("nowhere", "nothing", "", "nowhere nothing")]
    public async Task The_tool_reads_only_the_tables_it_is_asked_for(string schemas, string tables, string expected, string warned)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var (model, warnings) = Read(host.ConnectionString(), tables.Split(' ', StringSplitOptions.RemoveEmptyEntries), schemas.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(expected, string.Join(' ', model.Tables.Select(t => $"{t.Schema}.{t.Name}").Order(StringComparer.Ordinal)));
        // It warns of each relation to a table it was not asked for, and of each name it did not find.
        var names = warned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1 + names.Length, warnings.Count);
        Assert.All(names, n => Assert.Contains(warnings, w => w.Contains(n, StringComparison.Ordinal)));
        var (all, _) = Read(host.ConnectionString());
        foreach (var table in model.Tables)
        {
            var whole = all.Tables.Single(t => t.Schema == table.Schema && t.Name == table.Name);
            Assert.Equal(Text(whole, whole.ForeignKeys.Where(f => model.Tables.Any(t => t.Name == f.PrincipalTable.Name))), Text(table, table.ForeignKeys));
        }
    }

    /// <summary>
    /// The classes the tool writes compile as they are, and read the host's rows through Microsoft's provider. Each query is
    /// asked twice, of the host and of the same rows in memory, where LINQ itself answers it, and the answers are the same.
    /// </summary>
    [Fact]
    public async Task The_classes_it_writes_compile_and_answer_as_LINQ_does_in_memory()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var answers = await AskAsync(host.ConnectionString(), "DeskContext", Compared + """

            await Same("every column", d => d.Trades.Select(t => new { t.Id, t.Symbol, t.Qty, t.Price, t.Score, t.Live, t.Day, t.At, t.Stamped, t.Ref, t.Note, t.Span, t.Tags, t.Blob, t.Clock, t.Lots, t.Ratio }));
            await Same("a constant", d => d.Trades.Where(t => t.Id == 3).Select(t => t.Symbol));
            await Same("a value", d => d.Trades.Where(t => t.Qty > least && t.Id < 9).Select(t => t.Id));
            await Same("a day", d => d.Trades.Where(t => t.Day == day).Select(t => t.Id));
            await Same("a guid", d => d.Trades.Where(t => t.Ref == guid).Select(t => t.Id));
            await Same("NULL", d => d.Trades.Where(t => t.Note == null).Select(t => t.Id));
            await Same("a value that is NULL", d => d.Trades.Where(t => t.Note != none).Select(t => t.Id));
            await Same("not equal to a column with NULLs", d => d.Trades.Where(t => t.Note != t.Symbol).Select(t => t.Id));
            await Same("a list", d => d.Trades.Where(t => symbols.Contains(t.Symbol)).Select(t => t.Id));
            await Same("a long list", d => d.Trades.Where(t => many.Contains(t.Id)).Select(t => t.Id));
            await Same("not in a list", d => d.Trades.Where(t => !symbols.Contains(t.Symbol)).Select(t => t.Id));
            await Same("a prefix", d => d.Currencies.Where(c => c.Name.StartsWith("Pound")).Select(c => c.Code));
            await Same("a part", d => d.Currencies.Where(c => c.Name.Contains(part)).Select(c => c.Code));
            await Same("an end", d => d.Currencies.Where(c => c.Name.EndsWith("n")).Select(c => c.Code));
            await Same("text functions", d => d.Currencies.Select(c => new { U = c.Name.ToUpper(), N = c.Name.Length, S = c.Name.Substring(1, 2), R = c.Name.Replace("e", "3") }));
            await Same("a date later", d => d.Trades.Select(t => t.At.AddDays(1)));
            await Same("a branch", d => d.Trades.Select(t => t.Qty > 200 ? "big" : "small"));
            await Same("instead of NULL", d => d.Trades.OrderBy(t => t.Id).Select(t => t.Note ?? "none"));
            await Same("arithmetic", d => d.Trades.Select(t => t.Id * 2 + t.Qty));
            await Same("distinct", d => d.Trades.Select(t => t.Symbol).Distinct());
            await Same("an order", d => d.Trades.OrderBy(t => t.Symbol).ThenByDescending(t => t.Price).Select(t => t.Id));
            await Same("a first page", d => d.Trades.OrderBy(t => t.Id).Take(3).Select(t => t.Id));
            await Same("a later page", d => d.Trades.OrderByDescending(t => t.Qty).Skip(2).Take(3).Select(t => t.Id));
            await Same("a join", d => from t in d.Trades join c in d.Currencies on t.Symbol equals c.Code orderby t.Id select c.Name);
            await Same("a relation", d => d.Fills.OrderBy(f => f.Price).Select(f => f.Trade.SymbolNavigation.Name));
            await Same("a relation that may be missing", d => d.Fills.OrderBy(f => f.Price).Select(f => f.VenueNavigation == null ? "-" : f.VenueNavigation.Country));
            await Same("the other way", d => from t in d.Trades from f in t.Fills orderby f.Price select t.Id);
            await Same("some of a relation", d => d.Trades.Where(t => t.Fills.Any(f => f.Price > 1.55m)).Select(t => t.Id));
            await Same("all of a relation", d => d.Trades.Where(t => t.Fills.All(f => f.Price > 1.55m)).Select(t => t.Id));
            await Same("the first of a relation", d => d.Trades.OrderBy(t => t.Id).Take(3).Select(t => t.Fills.OrderByDescending(f => f.Number).Select(f => f.Price).FirstOrDefault()));
            await Same("groups", d => d.Trades.GroupBy(t => t.Symbol).OrderBy(g => g.Key).Select(g => new { g.Key, N = g.LongCount(), S = g.Sum(t => t.Qty), A = g.Average(t => t.Price), L = g.Max(t => t.At) }));
            await Same("groups with many", d => d.Trades.GroupBy(t => t.Day).Where(g => g.Count() > 2).Select(g => g.Key));
            await Same("either", d => d.Trades.Where(t => t.Id < 3).Select(t => t.Id).Union(d.Fills.Select(f => f.TradeId)));
            await Same("both", d => d.Trades.Where(t => t.Id < 3).Select(t => t.Id).Concat(d.Fills.Select(f => f.TradeId)));

            db.ChangeTracker.Clear();
            Said.Add(string.Join(",", (await db.Trades.Include(t => t.Fills).AsSplitQuery().OrderBy(t => t.Id).Take(2).ToListAsync()).SelectMany(t => t.Fills).Select(f => f.TradeId + "/" + f.Number).Order()));
            Said.Add(await db.Trades.LongCountAsync() + " " + await db.Trades.MaxAsync(t => t.Qty) + " " + await db.Trades.SumAsync(t => t.Id) + " " + await db.Trades.SumAsync(t => t.Qty));
            Said.Add((await db.Trades.FindAsync(4))!.Symbol + " " + (await db.Currencies.SingleAsync(c => c.Code == "JPY")).Name + " " + (await db.Trades.FromSql($"SELECT * FROM trades WHERE Id = {5}").SingleAsync()).Qty);
            """,
            Sets);

        Assert.Equal("12 trades, 3 fills, 3 currencies", answers[0]);
        Assert.Equal(34, answers.Count - 4);
        Assert.All(answers.Skip(1).SkipLast(3), a => Assert.Equal("same", a));
        Assert.Equal(["1/1,1/2,2/1", "12 1200 78 7800", "JPY Yen 500"], answers.TakeLast(3));
    }

    /// <summary>
    /// What is a <c>bit</c>, an <c>int</c> or a text in SQL Server is one here: flags and conditions, counts, the parts of a
    /// date, operators on bits, and values written as text, in whichever clause LINQ puts them.
    /// </summary>
    [Fact]
    public async Task Flags_counts_dates_bits_and_texts_answer_as_LINQ_does_in_memory()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var answers = await AskAsync(host.ConnectionString(), "DeskContext", Compared + """

            var (yes, stamp, clock) = (true, trades[3].Stamped, trades[3].Clock);
            var (blob, small, ratio, notes) = (trades[4].Blob, (short)0, 1f, new string?[] { "n1", null });

            await Same("a flag that is on", d => d.Trades.Where(t => t.Live).Select(t => t.Id));
            await Same("a flag that is off", d => d.Trades.Where(t => !t.Live).Select(t => t.Id));
            await Same("a flag and a comparison", d => d.Trades.Where(t => t.Live == (t.Id > 4)).Select(t => t.Id));
            await Same("a flag by a value", d => d.Trades.Where(t => t.Live == yes).Select(t => t.Id));
            await Same("a flag turned over", d => d.Trades.Select(t => new { t.Id, X = !t.Live }));
            await Same("a comparison as a value", d => d.Trades.Select(t => new { t.Id, X = t.Qty > 300 }));
            await Same("an equality as a value", d => d.Trades.Select(t => new { t.Id, X = t.Id == 3 }));
            await Same("an equality of longs as a value", d => d.Trades.Select(t => new { t.Id, X = t.Qty == 300L }));
            await Same("an inequality as a value", d => d.Trades.Select(t => new { t.Id, X = t.Id != 3 }));
            await Same("an equality of texts as a value", d => d.Trades.Select(t => new { t.Id, X = t.Symbol == "EUR" }));
            await Same("whether it is NULL", d => d.Trades.Select(t => new { t.Id, X = t.Note == null }));
            await Same("both as a value", d => d.Trades.Select(t => new { t.Id, X = t.Live && t.Id > 3 }));
            await Same("either as a value", d => d.Trades.Select(t => new { t.Id, X = t.Live || t.Id > 3 }));
            await Same("whether a relation has any", d => d.Trades.Select(t => new { t.Id, X = t.Fills.Any() }));
            await Same("whether all of a relation", d => d.Trades.Select(t => new { t.Id, X = t.Fills.All(f => f.Number > 1) }));
            await Same("whether a list has it", d => d.Trades.Select(t => new { t.Id, X = symbols.Contains(t.Symbol) }));
            await Same("a flag written out", d => d.Trades.Select(t => new { t.Id, X = true }));
            await Same("a branch on a flag", d => d.Trades.Select(t => new { t.Id, X = t.Live ? 1 : 0 }));
            await Same("an order by a flag", d => d.Trades.OrderBy(t => t.Live).ThenBy(t => t.Id).Select(t => t.Id));
            await Same("groups by a flag", d => d.Trades.GroupBy(t => t.Live).OrderBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }));
            await Same("groups by a condition", d => d.Trades.GroupBy(t => t.Qty > 300).Select(g => new { g.Key, N = g.Count() }));
            await Same("how many a relation has", d => d.Trades.OrderBy(t => t.Id).Select(t => t.Fills.Count));
            await Same("how many of a relation", d => d.Trades.OrderBy(t => t.Id).Select(t => t.Fills.Count(f => f.Number > 1)));
            await Same("groups and how many", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, N = g.Count() }));
            await Same("groups and how many of them", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, N = g.Count(t => t.Live) }));
            await Same("groups and how many different", d => d.Trades.GroupBy(t => t.Live).Select(g => new { g.Key, N = g.Select(t => t.Symbol).Distinct().Count() }));
            await Same("groups in order of how many", d => d.Trades.GroupBy(t => t.Day).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => new { g.Key, N = g.Count() }));
            await Same("the largest groups", d => d.Trades.GroupBy(t => t.Day).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(2).Select(g => g.Key));
            await Same("groups of more than two", d => d.Trades.GroupBy(t => t.Day).Where(g => g.Count() > 2).Select(g => new { g.Key, N = g.Count() }));
            await Same("arithmetic on a count", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, N = g.Count() * 2 + 1 }));
            await Same("a filter on a count", d => d.Trades.GroupBy(t => t.Symbol).Select(g => g.Count()).Where(n => n > 1));
            await Same("a sum of ints", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, S = g.Sum(t => t.Id) }));
            await Same("a sum of shorts", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, S = g.Sum(t => t.Lots) }));
            await Same("an average of ints", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, S = g.Average(t => t.Id) }));
            await Same("groups by two columns", d => d.Trades.GroupBy(t => new { t.Symbol, t.Live }).Select(g => new { g.Key.Symbol, g.Key.Live, N = g.Count() }));
            await Same("groups by a year", d => d.Trades.GroupBy(t => t.At.Year).Select(g => new { g.Key, N = g.Count() }));
            await Same("groups by a year and a month", d => d.Trades.GroupBy(t => new { t.Day.Year, t.Day.Month }).Select(g => new { g.Key.Year, g.Key.Month, N = g.Count() }));
            await Same("a group as a list", d => d.Trades.GroupBy(t => t.Symbol).Select(g => new { g.Key, X = string.Join(",", g.OrderBy(t => t.Id).Select(t => t.Symbol)) }));
            await Same("a year", d => d.Trades.Select(t => t.At.Year));
            await Same("a month", d => d.Trades.Select(t => t.At.Month));
            await Same("a day of the month", d => d.Trades.Select(t => t.At.Day));
            await Same("an hour", d => d.Trades.Select(t => t.At.Hour));
            await Same("a minute", d => d.Trades.Select(t => t.At.Minute));
            await Same("a second", d => d.Trades.Select(t => t.At.Second));
            await Same("a millisecond", d => d.Trades.Select(t => t.At.Millisecond));
            await Same("a day of the year", d => d.Trades.Select(t => t.At.DayOfYear));
            await Same("a date's parts", d => d.Trades.Select(t => new { t.Day.Year, t.Day.Month, t.Day.Day, t.Day.DayOfYear }));
            await Same("a time's parts", d => d.Trades.Select(t => new { t.Clock.Hour, t.Clock.Minute, t.Clock.Second }));
            await Same("an instant's parts", d => d.Trades.Select(t => new { t.Stamped.Year, t.Stamped.Hour }));
            await Same("a filter by a year and a month", d => d.Trades.Where(t => t.At.Year == 2026 && t.At.Month == 12).Select(t => t.Id));
            await Same("arithmetic on a year", d => d.Trades.Select(t => t.At.Year * 100 + t.At.Month));
            await Same("the date of a moment", d => d.Trades.Select(t => t.At.Date));
            await Same("a moment as a date", d => d.Trades.Select(t => DateOnly.FromDateTime(t.At)));
            await Same("a moment as a time", d => d.Trades.Select(t => TimeOnly.FromDateTime(t.At)));
            await Same("a month later", d => d.Trades.Select(t => t.Day.AddMonths(1)));
            await Same("hours later", d => d.Trades.Select(t => t.At.AddHours(2)));
            await Same("a moment written out", d => d.Trades.Where(t => t.At > new DateTime(2026, 12, 8, 9, 5, 0)).Select(t => t.Id));
            await Same("an instant", d => d.Trades.Where(t => t.Stamped > stamp).Select(t => t.Id));
            await Same("a time", d => d.Trades.Where(t => t.Clock > clock).Select(t => t.Id));
            await Same("a text and an int", d => d.Trades.Select(t => t.Symbol + t.Id));
            await Same("a text and a long", d => d.Trades.Select(t => t.Symbol + " " + t.Qty));
            await Same("an interpolated text", d => d.Trades.Select(t => $"{t.Symbol}-{t.Id}"));
            await Same("an int as text", d => d.Trades.Select(t => t.Id.ToString()));
            await Same("a long as text", d => d.Trades.Select(t => t.Qty.ToString()));
            await Same("a short as text", d => d.Trades.Select(t => t.Lots.ToString()));
            await Same("a flag as text", d => d.Trades.Select(t => t.Live.ToString()));
            await Same("a text and NULL", d => d.Trades.Select(t => t.Symbol + t.Note));
            await Same("a text as an int", d => d.Trades.Select(t => Convert.ToInt32(t.Id.ToString())));
            await Same("a long as an int", d => d.Trades.Select(t => (int)t.Qty));
            await Same("a decimal as an int", d => d.Trades.Select(t => (int)t.Price));
            await Same("an int as a double", d => d.Trades.Select(t => (double)t.Id / 4));
            await Same("a division of ints", d => d.Trades.Select(t => t.Id / 5));
            await Same("a remainder", d => d.Trades.Select(t => t.Id % 5));
            await Same("bits", d => d.Trades.Select(t => new { A = t.Id & 6, O = t.Id | 6, X = t.Id ^ 6, N = ~t.Id }));
            await Same("a filter by a bit", d => d.Trades.Where(t => (t.Id & 1) == 1).Select(t => t.Id));
            await Same("whole numbers near a decimal", d => d.Trades.Select(t => new { F = Math.Floor(t.Price), C = Math.Ceiling(t.Price), T = Math.Truncate(t.Price) }));
            await Same("powers", d => d.Trades.Select(t => new { P = Math.Pow(t.Id, 2), Q = Math.Sqrt(t.Id) }));
            await Same("a size without its sign", d => d.Trades.Select(t => Math.Abs(t.Qty - 500)));
            await Same("the greater of two", d => d.Trades.Select(t => Math.Max(t.Id, 5)));
            await Same("where a text is", d => d.Currencies.Select(c => c.Name.IndexOf("u")));
            await Same("NULL or empty", d => d.Trades.Where(t => string.IsNullOrEmpty(t.Note)).Select(t => t.Id));
            await Same("NULL or spaces", d => d.Trades.Where(t => string.IsNullOrWhiteSpace(t.Note)).Select(t => t.Id));
            await Same("lower case", d => d.Currencies.Where(c => c.Name.ToLower() == "yen").Select(c => c.Code));
            await Same("a first character", d => d.Currencies.Select(c => c.Name.FirstOrDefault()));
            await Same("spaces cut off", d => d.Currencies.Select(c => new { A = c.Name.Trim(), B = c.Name.TrimStart(), C = c.Name.TrimEnd() }));
            await Same("texts in order", d => d.Currencies.Where(c => c.Name.CompareTo("P") > 0).Select(c => c.Code));
            await Same("the first of each relation", d => d.Trades.SelectMany(t => t.Fills.OrderBy(f => f.Number).Take(1)).Select(f => new { f.TradeId, f.Number }));
            await Same("the most of a relation", d => d.Trades.OrderBy(t => t.Id).Select(t => t.Fills.Max(f => (decimal?)f.Price)));
            await Same("a sum of a relation", d => d.Trades.OrderBy(t => t.Id).Select(t => t.Fills.Sum(f => f.Price)));
            await Same("a left join", d => d.Fills.LeftJoin(d.Venues, f => f.Venue, v => v.Code, (f, v) => new { f.Price, C = v == null ? "-" : v.Country }));
            await Same("every pair", d => from a in d.Currencies from b in d.Currencies select a.Code + b.Code);
            await Same("a table with itself", d => from a in d.Trades join b in d.Trades on a.Symbol equals b.Symbol where a.Id < b.Id select new { A = a.Id, B = b.Id });
            await Same("the ones that are not in another", d => d.Trades.Select(t => t.Id).Except(d.Fills.Select(f => f.TradeId)));
            await Same("the ones that are in both", d => d.Trades.Select(t => t.Id).Intersect(d.Fills.Select(f => f.TradeId)));
            await Same("in a query", d => d.Trades.Where(t => d.Fills.Select(f => f.TradeId).Contains(t.Id)).Select(t => t.Id));
            await Same("not in a query", d => d.Trades.Where(t => !d.Fills.Select(f => f.TradeId).Contains(t.Id)).Select(t => t.Id));
            await Same("above the average", d => d.Trades.Where(t => t.Price > d.Trades.Average(x => x.Price)).Select(t => t.Id));
            await Same("a page of different ones", d => d.Trades.Select(t => t.Symbol).Distinct().OrderBy(s => s).Skip(1).Take(1));
            await Same("a page of a page", d => d.Trades.OrderBy(t => t.Id).Take(6).OrderByDescending(t => t.Id).Take(2).Select(t => t.Id));
            await Same("a page and its relation", d => d.Fills.OrderBy(f => f.Price).Take(2).Select(f => f.Trade.Symbol));
            await Same("a list with NULL", d => d.Trades.Where(t => notes.Contains(t.Note)).Select(t => t.Id));
            await Same("bytes", d => d.Trades.Where(t => t.Blob == blob).Select(t => t.Id));
            await Same("a short", d => d.Trades.Where(t => t.Lots < small).Select(t => t.Id));
            await Same("a float", d => d.Trades.Where(t => t.Ratio > ratio).Select(t => t.Id));
            await Same("a chain of branches", d => d.Trades.Select(t => t.Id < 3 ? "a" : t.Id < 6 ? "b" : "c"));
            await Same("an order by a branch", d => d.Trades.OrderBy(t => t.Symbol == "JPY" ? 0 : 1).ThenBy(t => t.Id).Select(t => t.Id));
            await Same("an order with NULLs", d => d.Trades.OrderBy(t => t.Note).ThenBy(t => t.Id).Select(t => t.Id));
            await Same("an order down with NULLs", d => d.Trades.OrderByDescending(t => t.Note).ThenBy(t => t.Id).Select(t => t.Id));

            void One(string name, object told, object expected) => Said.Add(Write(told) == Write(expected) ? "same" : name + ": " + Write(told) + " and in memory " + Write(expected));
            One("how many", await db.Trades.CountAsync(), trades.Count);
            One("how many of them", await db.Trades.CountAsync(t => t.Live), trades.Count(t => t.Live));
            One("whether there are any", await db.Trades.AnyAsync(t => t.Id == 4), true);
            One("whether there are none", await db.Trades.AnyAsync(t => t.Id == 400), false);
            One("whether it is so of all", await db.Trades.AllAsync(t => t.Qty > 0), trades.All(t => t.Qty > 0));
            One("whether one is there", await db.Trades.Select(t => t.Id).ContainsAsync(3), true);
            One("the average", await db.Trades.AverageAsync(t => t.Id), trades.Average(t => t.Id));
            One("a sum of shorts", await db.Trades.SumAsync(t => t.Lots), trades.Sum(t => t.Lots));
            One("an id as text, which SQL Server writes in upper case", await db.Trades.OrderBy(t => t.Id).Select(t => t.Ref.ToString()).FirstAsync(), trades.MinBy(t => t.Id)!.Ref.ToString().ToUpperInvariant());
            """,
            Sets);

        Assert.Equal("12 trades, 3 fills, 3 currencies", answers[0]);
        Assert.Equal(108 + 9, answers.Count - 1);
        Assert.All(answers.Skip(1), a => Assert.Equal("same", a));
    }

    /// <summary>
    /// What Microsoft's provider writes that this endpoint does not read, or that it could not read of SQL Server either: each
    /// is an error, and none is answered with something else. The guide lists them.
    /// </summary>
    [Theory]
    [InlineData("the sign of a long, a bigint there too", "db.Trades.Select(t => Math.Sign(t.Qty)).ToListAsync()")]
    [InlineData("a millisecond of a time", "db.Trades.Select(t => t.Clock.Millisecond).ToListAsync()")]
    [InlineData("a collation", "db.Currencies.Where(c => EF.Functions.Collate(c.Name, \"Latin1_General_CI_AS\") == \"yen\").ToListAsync()")]
    [InlineData("a transaction", "db.Database.BeginTransactionAsync()")]
    public async Task What_the_classes_cannot_ask_is_an_error(string what, string asked)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var answers = await AskAsync(host.ConnectionString(), "DeskContext", $$"""
            try { await {{asked}}; Said.Add("answered"); } catch (Exception e) { Said.Add(e.GetType().Name + ": " + e.Message); }
            """);

        Assert.True(Assert.Single(answers).Contains("Exception: ", StringComparison.Ordinal), $"{what} is {answers[0]}");
    }

    /// <summary>
    /// For every caller of the policy's fixture, the tool finds what SQL Server's procedures tell that caller: the same
    /// tables and columns, and no key, relation or index beside.
    /// </summary>
    [Fact]
    public async Task Each_caller_scaffolds_what_the_policy_lets_them_see()
    {
        await using var engine = await SystemTablePolicyTests.EngineAsync(sidecar);
        await using var host = await SystemTablePolicyTests.HostAsync(engine);
        var found = new List<string>();
        foreach (var caller in PolicyCorpus.Callers.Append(SystemTablePolicyTests.Bare))
        {
            var (model, warnings) = Read(host.ConnectionString(caller));
            await using var connection = await host.OpenAsync(caller);
            async Task<IEnumerable<string>> AskAsync(string sql, Func<object?[], string> row) =>
                (await TdsHost.QueryAsync(connection, sql)).Select(row).Order(StringComparer.Ordinal);

            Assert.Equal(
                await AskAsync("EXEC sp_columns_100 '%'", r => $"{r[1]}.{r[2]}.{r[3]}"),
                model.Tables.SelectMany(t => t.Columns.Select(c => $"{t.Schema}.{t.Name}.{c.Name}")).Order(StringComparer.Ordinal));
            Assert.StartsWith(Warning, warnings[0], StringComparison.Ordinal);
            foreach (var table in model.Tables)
            {
                Assert.Equal(
                    await AskAsync($"EXEC sp_pkeys '{table.Name}', '{table.Schema}'", r => $"{r[3]}"),
                    (table.PrimaryKey?.Columns.Select(c => c.Name) ?? []).Order(StringComparer.Ordinal));
                Assert.Equal(
                    await AskAsync($"EXEC sp_fkeys @fktable_name = '{table.Name}', @fktable_owner = '{table.Schema}'", r => $"{r[7]} {r[1]}.{r[2]}.{r[3]}"),
                    table.ForeignKeys.SelectMany(f => f.Columns.Zip(f.PrincipalColumns, (c, p) => $"{c.Name} {f.PrincipalTable.Schema}.{f.PrincipalTable.Name}.{p.Name}")).Order(StringComparer.Ordinal));
            }

            found.Add(Text(model));
        }

        Assert.Contains(string.Empty, found);
        Assert.True(found.Distinct().Count() > 2, $"{found.Distinct().Count()} different models");
    }

    /// <summary>Two callers of one policy scaffold and ask alike, and each is given the rows the policy gives them.</summary>
    [Fact]
    public async Task Each_callers_classes_read_that_callers_rows()
    {
        await using var engine = await SystemTablePolicyTests.EngineAsync(sidecar);
        await using var host = await SystemTablePolicyTests.HostAsync(engine);
        var seen = new List<string>();
        foreach (var caller in new[] { "u1", "u2" })
        {
            await using var connection = await host.OpenAsync(caller);
            var expected = (await TdsHost.QueryAsync(connection, "SELECT id, last_name FROM members")).Select(r => $"{r[0]} {r[1]}").Order(StringComparer.Ordinal);

            var answers = await AskAsync(host.ConnectionString(caller), "MembersContext", """
                foreach (var m in await db.Members.Select(m => new { m.Id, m.LastName }).ToListAsync()) Said.Add(m.Id + " " + m.LastName);
                if (await db.Members.CountAsync() != Said.Count || await db.Members.AnyAsync() != Said.Count > 0) Said.Add("another count");
                """);

            Assert.Equal(expected, answers.Order(StringComparer.Ordinal));
            seen.Add(string.Join('\n', answers.Order(StringComparer.Ordinal)));
        }

        Assert.All(seen, Assert.NotEmpty);
        Assert.NotEqual(seen[0], seen[1]);
    }

    /// <summary>What the classes try to change is refused, and says why.</summary>
    [Fact]
    public async Task A_change_through_the_classes_is_refused()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var answers = await AskAsync(host.ConnectionString(), "DeskContext", """
            db.Currencies.Add(new Currency { Code = "CHF", Name = "Swiss franc" });
            try { await db.SaveChangesAsync(); Said.Add("saved"); } catch (DbUpdateException e) { Said.Add(e.InnerException!.Message); }
            Said.Add("count: " + await db.Currencies.LongCountAsync());
            """);

        Assert.Equal(2, answers.Count);
        Assert.Contains("The INSERT statement is not supported", answers[0], StringComparison.Ordinal);
        Assert.Equal("count: 3", answers[1]);
    }

    /// <summary>Without the option the tool is refused at its first statement, by the name of what is not there.</summary>
    [Fact]
    public async Task A_host_without_the_tables_refuses_the_tool_by_name()
    {
        Assert.SkipWhen(TdsHost.SystemTablesEverywhere, "Every host has the tables in this run.");
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var refused = Assert.Throws<SqlException>(() => Read(host.ConnectionString()));

        Assert.Contains("DB_NAME", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>What the tool finds, and what it warns of.</summary>
    private static (DatabaseModel Model, IReadOnlyList<string> Warnings) Read(string connection, string[]? tables = null, string[]? schemas = null)
    {
        var warnings = new List<string>();
        var here = typeof(ScaffoldingTests).Assembly;
        using var tool = (ServiceProvider)new DesignTimeServicesBuilder(here, here, Reporter(warnings), []).Build(Provider);
        using var scope = tool.CreateScope();
        return (scope.ServiceProvider.GetRequiredService<IDatabaseModelFactory>().Create(connection, new DatabaseModelFactoryOptions(tables, schemas)), warnings);
    }

    private static OperationReporter Reporter(List<string> warnings) =>
        new(new OperationReportHandler(errorHandler: warnings.Add, warningHandler: warnings.Add));

    private static string Text(DatabaseModel model) =>
        string.Join('\n', model.Tables.OrderBy(t => $"{t.Schema}.{t.Name}", StringComparer.Ordinal).Select(t => Text(t, t.ForeignKeys)));

    private static string Text(DatabaseTable table, IEnumerable<DatabaseForeignKey> relations) => string.Join('\n',
    [
        $"{table.Schema}.{table.Name}",
        .. table.Columns.Select(c => $"  {c.Name} {c.StoreType}{(c.IsNullable ? string.Empty : " not null")}{(c.DefaultValueSql ?? c.ComputedColumnSql ?? c.Collation ?? c.ValueGenerated?.ToString()) switch { null => string.Empty, var more => " " + more }}"),
        .. table.PrimaryKey is { } key ? [$"  key {key.Name} ({string.Join(", ", key.Columns.Select(c => c.Name))})"] : Array.Empty<string>(),
        .. relations.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"  {f.Name} ({string.Join(", ", f.Columns.Select(c => c.Name))}) to {f.PrincipalTable.Schema}.{f.PrincipalTable.Name} ({string.Join(", ", f.PrincipalColumns.Select(c => c.Name))})"),
        .. table.UniqueConstraints.OrderBy(u => u.Name, StringComparer.Ordinal).Select(u => $"  unique {u.Name} ({string.Join(", ", u.Columns.Select(c => c.Name))})"),
        .. table.Indexes.OrderBy(i => i.Name, StringComparer.Ordinal).Select(i =>
            $"  {(i.IsUnique ? "unique " : string.Empty)}index {i.Name} ({string.Join(", ", i.Columns.Zip(i.IsDescending, (c, down) => c.Name + (down ? " down" : string.Empty)))})"),
    ]);

    /// <summary>
    /// Has the tool write its classes, as its command line does, compiles them with <paramref name="body"/> beside them,
    /// and gives what that said. <paramref name="more"/> is what else its class has.
    /// </summary>
    private static async Task<IReadOnlyList<string>> AskAsync(string connection, string context, string body, string more = "")
    {
        var folder = Directory.CreateTempSubdirectory("chalk-scaffold-");
        try
        {
            var warnings = new List<string>();
            var here = typeof(ScaffoldingTests).Assembly;
            new DatabaseOperations(Reporter(warnings), here, here, folder.FullName, "Made", "C#", nullable: true, []).ScaffoldContext(
                Provider, connection, outputDir: null, outputContextDir: null, context, schemas: [], tables: [], modelNamespace: "Made", contextNamespace: "Made",
                useDataAnnotations: false, overwriteFiles: false, useDatabaseNames: false, suppressOnConfiguring: true, noPluralize: false);
            Assert.StartsWith(Warning, Assert.Single(warnings), StringComparison.Ordinal);
            var written = folder.GetFiles("*.cs", SearchOption.AllDirectories).Select(f => File.ReadAllText(f.FullName)).ToList();
            Assert.DoesNotContain(written, w => w.Contains(TdsHost.Key, StringComparison.Ordinal));

            var asking = $$"""
                using System;
                using System.Collections.Generic;
                using System.Globalization;
                using System.Linq;
                using System.Threading.Tasks;
                using Microsoft.EntityFrameworkCore;

                namespace Made;

                public static class Asking
                {
                    private static readonly List<string> Said = new();

                    public static async Task<List<string>> RunAsync(string connection)
                    {
                        await using var db = new {{context}}(new DbContextOptionsBuilder<{{context}}>().UseSqlServer(connection).Options);
                        {{body}}
                        return Said;
                    }

                    /// <summary>A row's values as text that is the same for the same values.</summary>
                    private static string Write(object? value) => value switch
                    {
                        null => "NULL",
                        string text => text,
                        decimal d => d.ToString("0.######", CultureInfo.InvariantCulture),
                        byte[] b => Convert.ToHexString(b),
                        IFormattable f and (DateOnly or DateTime or DateTimeOffset or TimeOnly) => f.ToString("O", CultureInfo.InvariantCulture),
                        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                        bool flag => flag.ToString(),
                        _ => string.Join(" ", value.GetType().GetProperties().Select(p => Write(p.GetValue(value)))),
                    };

                    {{more}}
                }
                """;
            using var made = new MemoryStream();
            var compiled = CSharpCompilation.Create(
                "Made" + Guid.NewGuid().ToString("N"),
                written.Append(asking).Select(source => CSharpSyntaxTree.ParseText(source, cancellationToken: Ct)),
                ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)).Emit(made, cancellationToken: Ct);
            Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

            var run = Assembly.Load(made.ToArray()).GetType("Made.Asking")!.GetMethod("RunAsync")!;
            return await (Task<List<string>>)run.Invoke(null, [connection])!;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
