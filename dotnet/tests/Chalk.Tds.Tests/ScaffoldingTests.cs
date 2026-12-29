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

        var answers = await AskAsync(host.ConnectionString(), "DeskContext", """
            var trades = await db.Trades.Include(t => t.SymbolNavigation).Include(t => t.Fills).ThenInclude(f => f.VenueNavigation).ToListAsync();
            var held = new Sets(trades.AsQueryable(), trades.SelectMany(t => t.Fills).AsQueryable(), (await db.Currencies.ToListAsync()).AsQueryable());
            Said.Add(trades.Count + " trades, " + held.Fills.Count() + " fills, " + held.Currencies.Count() + " currencies");
            async Task Same<T>(string name, Func<Sets, IQueryable<T>> ask)
            {
                var (sent, here) = (ask(new Sets(db.Trades, db.Fills, db.Currencies)), ask(held));
                var ordered = sent.Expression.ToString().Contains("OrderBy", StringComparison.Ordinal);
                IEnumerable<string> Written(IEnumerable<T> rows) => ordered ? rows.Select(v => Write(v)) : rows.Select(v => Write(v)).Order(StringComparer.Ordinal);
                var (told, expected) = (string.Join(" ; ", Written(await sent.ToListAsync())), string.Join(" ; ", Written(here)));
                Said.Add(expected.Length > 0 && told == expected ? "same" : name + ": " + told + " and in memory " + expected);
            }

            var (least, part, day, guid) = (400L, "u", new DateOnly(2026, 12, 2), trades[3].Ref);
            string? none = null;
            var (symbols, many) = (new[] { "EUR", "GBP" }, Enumerable.Range(5, 60).ToArray());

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
            "private sealed record Sets(IQueryable<Trade> Trades, IQueryable<Fill> Fills, IQueryable<Currency> Currencies);");

        Assert.Equal("12 trades, 3 fills, 3 currencies", answers[0]);
        Assert.Equal(34, answers.Count - 4);
        Assert.All(answers.Skip(1).SkipLast(3), a => Assert.Equal("same", a));
        Assert.Equal(["1/1,1/2,2/1", "12 1200 78 7800", "JPY Yen 500"], answers.TakeLast(3));
    }

    /// <summary>
    /// What Microsoft's provider writes that this endpoint does not read, or reads as another type than SQL Server gives:
    /// each is an error, and none is answered with something else. The guide lists them.
    /// </summary>
    [Theory]
    [InlineData("a count", "db.Trades.CountAsync()")]
    [InlineData("a part of a date", "db.Trades.Where(t => t.Id == 1).Select(t => t.At.Month).SingleAsync()")]
    [InlineData("a flag that is on", "db.Trades.Where(t => t.Live).ToListAsync()")]
    [InlineData("a flag that is off", "db.Trades.Where(t => !t.Live).ToListAsync()")]
    [InlineData("whether there are any", "db.Trades.AnyAsync(t => t.Id == 4)")]
    [InlineData("a number as text", "db.Trades.Where(t => t.Id == 1).Select(t => t.Symbol + t.Qty).SingleAsync()")]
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
