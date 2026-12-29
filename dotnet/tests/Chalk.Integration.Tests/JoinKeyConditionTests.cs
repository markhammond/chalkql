using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// A condition on the key that two tables are joined by, where one table's key may be NULL and the other's may
/// not. Planning such a statement could go on for ever, and keep a planning worker busy after the caller had
/// given up (F562, F457).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class JoinKeyConditionTests(SharedSidecar sidecar) : IDisposable
{
    private static readonly Order[] Orders = [new(1, "apple"), new(2, "avocado"), new(3, "bread"), new(4, "cocoa"), new(5, "apple")];

    private static readonly Stock[] Stocks = [new(1, "apple"), new(2, null), new(3, "bread"), new(4, "avocado"), new(5, null)];

    private static readonly Price[] Prices = [new(1, "apple"), new(2, "bread"), new(3, "cocoa")];

    private readonly List<string> _files = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Places => ["vectorised", "reference", "sqlite"];

    public static TheoryData<string, string> Statements => new()
    {
        { "SELECT o.id, s.id FROM orders o JOIN stocks s ON s.item = o.item WHERE o.item LIKE 'a%' ORDER BY 1, 2", "1|1 2|4 5|1" },
        { "SELECT o.id, s.id FROM orders o JOIN stocks s ON s.item = o.item WHERE s.item LIKE 'a%' ORDER BY 1, 2", "1|1 2|4 5|1" },
        { "SELECT o.id, s.id FROM orders o JOIN stocks s ON s.item = o.item WHERE o.item NOT LIKE 'a%' ORDER BY 1, 2", "3|3" },
        { "SELECT o.id, s.id FROM orders o LEFT JOIN stocks s ON s.item = o.item WHERE o.item LIKE '%o%' ORDER BY 1, 2", "2|4 4|" },
        { "SELECT s.id, o.id FROM stocks s LEFT JOIN orders o ON o.item = s.item WHERE s.item LIKE 'b%' ORDER BY 1, 2", "3|3" },
        { "SELECT o.id FROM orders o WHERE o.item IN (SELECT item FROM stocks) AND o.item LIKE 'a%' ORDER BY 1", "1 2 5" },
        { "SELECT o.id FROM orders o WHERE EXISTS (SELECT 1 FROM stocks s WHERE s.item = o.item) AND o.item LIKE 'b%' ORDER BY 1", "3" },
        // Three tables, and a condition that ended over two.
        { "SELECT o.id, s.id, p.id FROM orders o JOIN stocks s ON s.item = o.item JOIN prices p ON p.item = s.item WHERE o.item IN ('apple', 'bread') ORDER BY 1, 2", "1|1|1 3|3|2 5|1|1" },
        { "SELECT o.id, s.id, p.id FROM orders o JOIN stocks s ON s.item = o.item JOIN prices p ON p.item = s.item WHERE o.item BETWEEN 'b' AND 'd' ORDER BY 1, 2", "3|3|2" },
        // Two lists written out, with a NULL in one.
        { "SELECT x FROM (VALUES (1, 5), (CAST(NULL AS INT), 1)) AS t(x, y) WHERE (x, y) < SOME (SELECT a, b FROM (VALUES (2, 0), (3, 1)) AS s(a, b))", "1" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_condition_on_a_join_key_is_planned_and_answered(string sql, string answer)
    {
        List<string> answers = [];
        foreach (var place in Places)
        {
            await using var engine = await EngineAsync(place.Data);
            using var soon = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            soon.CancelAfter(TimeSpan.FromSeconds(20));
            var prepared = await engine.PrepareAsync(sql, ct: soon.Token);
            answers.Add($"{place.Data}: {await RowsAsync(engine, prepared)}");
        }

        Assert.Equal(Places.Select(place => $"{place.Data}: {answer}"), answers);
    }

    private static async Task<string> RowsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join('|', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))));
            }
        }

        return string.Join(' ', rows);
    }

    private async Task<ChalkEngine> EngineAsync(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"join-key-{place}",
                Sources = [place == "sqlite" ? await SqliteAsync() : InProcess()],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            Ct);
    }

    private static ISourceRuntime InProcess() => new PocoSourceBuilder("db")
        .NamingPolicy(PocoNamingPolicy.SnakeCase)
        .AddTable("orders", Orders, t => t.UniqueKey(x => x.Id))
        .AddTable("stocks", Stocks, t => t.UniqueKey(x => x.Id))
        .AddTable("prices", Prices, t => t.UniqueKey(x => x.Id))
        .Build();

    private async Task<ISourceRuntime> SqliteAsync()
    {
        var file = Path.Combine(Path.GetTempPath(), $"chalk-join-key-{Guid.NewGuid():N}.db");
        _files.Add(file);
        var connection = "Data Source=" + file + ";Pooling=false";
        await using var db = new SqliteConnection(connection);
        await db.OpenAsync(Ct);
        await using var create = db.CreateCommand();
        create.CommandText =
            "CREATE TABLE orders (id INTEGER NOT NULL PRIMARY KEY, item TEXT NOT NULL);"
            + "CREATE TABLE stocks (id INTEGER NOT NULL PRIMARY KEY, item TEXT);"
            + "CREATE TABLE prices (id INTEGER NOT NULL PRIMARY KEY, item TEXT NOT NULL);"
            + Insert("orders", Orders.Select(x => (x.Id, (string?)x.Item)))
            + Insert("stocks", Stocks.Select(x => (x.Id, x.Item)))
            + Insert("prices", Prices.Select(x => (x.Id, (string?)x.Item)));
        await create.ExecuteNonQueryAsync(Ct);
        return new AdoSourceBuilder("db", SqliteFactory.Instance, connection)
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private static string Insert(string table, IEnumerable<(int Id, string? Item)> rows) =>
        $"INSERT INTO {table} VALUES {string.Join(", ", rows.Select(row => $"({row.Id}, {(row.Item is null ? "NULL" : $"'{row.Item}'")})"))};";

    public void Dispose()
    {
        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    private sealed record Order(int Id, string Item);

    private sealed record Stock(int Id, string? Item);

    private sealed record Price(int Id, string Item);
}
