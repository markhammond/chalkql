using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using static Chalk.Integration.Tests.TablePlaces;

namespace Chalk.Integration.Tests;

/// <summary>
/// A computed DECIMAL compared with a parameter, in process under both executors and in each database.
/// SQLite's driver sends the parameter as text, which SQLite reads as a number beside a column and beside
/// nothing else, so <c>price * 1.5 &gt; @x</c> kept no row for any value (F512).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DecimalParameterTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Item(int Id, [property: ChalkColumn(Precision = 10, Scale = 2)] decimal Price, int Qty);

    private static readonly Item[] Items =
    [
        new(1, 100.00m, 1), new(2, 100.01m, 2), new(3, 99.99m, 3), new(4, 0.01m, 4), new(5, -100.00m, 5), new(6, 2.50m, 6), new(7, 5.00m, 7),
    ];

    private static readonly string Table =
        "CREATE TABLE items(id INTEGER NOT NULL, price DECIMAL(10,2) NOT NULL, qty INTEGER NOT NULL); CREATE INDEX by_price ON items(price);"
        + " INSERT INTO items VALUES " + string.Join(", ", Items.Select(i => $"({i.Id}, {Sql(i.Price)}, {i.Qty})"));

    private readonly TablePlaces _places = new(sidecar, postgres);

    public static TheoryData<string> Places => TablePlaces.All;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    /// <summary>Each condition on a computed value, then the rows that meet it. 150, 150.015, 149.985, 0.015, -150, 3.75 and 7.5.</summary>
    private static readonly (string Condition, object?[] Values, string Ids)[] Conditions =
    [
        ("price * 1.5 = @x", [3.75m], "6"),
        ("price * 1.5 <> @x", [3.75m], "1 2 3 4 5 7"),
        ("price * 1.5 < @x", [3.75m], "4 5"),
        ("price * 1.5 <= @x", [3.75m], "4 5 6"),
        ("price * 1.5 > @x", [3.75m], "1 2 3 7"),
        ("price * 1.5 >= @x", [3.75m], "1 2 3 6 7"),
        ("@x < price * 1.5", [150m], "2"),
        ("price * 1.5 IN (@x, @y)", [3.75m, -150m], "5 6"),
        ("price * 1.5 IN (@x, @y, @x, 7.5)", [3.75m, -150m], "5 6 7"),
        ("price * 1.5 NOT IN (@x, @y)", [3.75m, -150m], "1 2 3 4 7"),
        ("price * 1.5 BETWEEN @x AND @y", [0m, 7.5m], "4 6 7"),
        ("price * 1.5 NOT BETWEEN @x AND @y", [0m, 7.5m], "1 2 3 5"),
        ("(price * 1.5, id) > (@x, @y)", [3.75m, 5], "1 2 3 6 7"),
        ("(price * 1.5, id) <= (@x, @y)", [3.75m, 5], "4 5"),
        ("(price * 1.5, id) = (@x, @y)", [3.75m, 6], "6"),
        ("(id, price * 1.5) >= (@x, @y)", [6, 7m], "7"),
        ("price * 1.5 IS DISTINCT FROM @x", [3.75m], "1 2 3 4 5 7"),
        ("price * 1.5 IS NOT DISTINCT FROM @x", [3.75m], "6"),
        ("NOT (price * 1.5 > @x)", [3.75m], "4 5 6"),
        ("price * 1.5 > @x AND price - 1 < @y OR price + 0.5 = @z", [3.75m, 10m, 3m], "6 7"),
        ("price + 0.5 > @x", [5.5m], "1 2 3"),
        ("price - 0.5 > @x", [4m], "1 2 3 7"),
        ("-price < @x", [-100m], "2"),
        ("ABS(price) = @x", [100m], "1 5"),
        ("qty * 1.5 > @x", [7.5m], "6 7"),
        ("price * qty = @x", [35m], "7"),
        ("price * 1.5 > @x * 2.00", [3.75m], "1 2 3"),
        ("price * 1.5 > CAST(@x AS DECIMAL(10, 1))", [3.7m], "1 2 3 6 7"),
        ("COALESCE(NULLIF(price, @x), 0) = @y", [2.5m, 0m], "6"),
        ("CASE WHEN qty > 3 THEN price ELSE price * 2 END = @x", [200m], "1"),
        ("(SELECT MAX(price) FROM items) > @x", [100m], "1 2 3 4 5 6 7"),
        ("price > @x", [2.5m], "1 2 3 7"),
        ("price = @x", [2.5m], "6"),
        ("price IN (@x, @y)", [2.5m, 5m], "6 7"),
        ("price * 1.5 > @x", [null], ""),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Conditions_in(string place)
    {
        await using var engine = await _places.EngineAsync(place, "items", Items, Table);
        var wrong = new List<string>();
        foreach (var (condition, values, ids) in Conditions)
        {
            await ExpectAsync(engine, wrong, $"SELECT id FROM items WHERE {condition} ORDER BY id", ids, values);
            await ExpectAsync(engine, wrong, $"SELECT COUNT(*) FILTER (WHERE {condition}) FROM items", ids.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length.ToString(), values);
        }

        AssertNone(wrong);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Clauses_in(string place)
    {
        await using var engine = await _places.EngineAsync(place, "items", Items, Table);
        var wrong = new List<string>();
        foreach (var (sql, values, answer) in new (string, object?[], string)[]
        {
            ("SELECT id FROM items GROUP BY id HAVING SUM(price) > @x ORDER BY id", [100m], "2"),
            ("SELECT id FROM items GROUP BY id HAVING MAX(price) = @x ORDER BY id", [2.5m], "6"),
            ("SELECT CASE WHEN price * 1.5 > @x THEN 'yes' ELSE 'no' END FROM items ORDER BY id", [7m], "yes yes yes no no no yes"),
            ("SELECT CASE price * 2 WHEN @x THEN 'yes' ELSE 'no' END FROM items ORDER BY id", [5m], "no no no no no yes no"),
            ("SELECT GREATEST(price, @x) FROM items ORDER BY id", [5m], "100 100.01 99.99 5 5 5 5"),
            ("SELECT COALESCE(NULLIF(price * 2, @x), 0) FROM items ORDER BY id", [5m], "200 200.02 199.98 0.02 -200 0 10"),
            ("SELECT price * 2 + @x FROM items WHERE id = 6", [0.25m], "5.25"),
            ("SELECT id FROM items ORDER BY ABS(price - @x), id LIMIT 2", [4m], "7 6"),
            ("SELECT a.id FROM items a JOIN items b ON a.id = b.id AND a.price * 1.5 > @x ORDER BY a.id", [7m], "1 2 3 7"),
            ("SELECT id FROM (SELECT id, SUM(price) OVER (PARTITION BY id) AS s FROM items) t WHERE s > @x ORDER BY id", [100m], "2"),
            ("SELECT id FROM items WHERE CAST(price AS DOUBLE) > @x ORDER BY id", [99.995m], "1 2"),
            ("SELECT id FROM items WHERE price * 1.5 > @x ORDER BY id LIMIT @n OFFSET @m", [3.75m, 2L, 1L], "2 3"),
        })
        {
            await ExpectAsync(engine, wrong, sql, answer, values);
        }

        AssertNone(wrong);
    }

    /// <summary>A list is planned for one length and written for others, whatever stands around each of its values.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task Lists_of_every_length_in(string place)
    {
        await using var engine = await _places.EngineAsync(place, "items", Items, Table);
        var wrong = new List<string>();
        foreach (var (values, ids) in new (decimal[], string)[]
        {
            ([3.75m, 7.5m, 150m], "1 6 7"), ([3.75m], "6"), ([3.75m, 7.5m], "6 7"), ([3.75m, 7.5m, 150m, -150m, 1m], "1 5 6 7"), ([], ""),
        })
        {
            await ExpectAsync(engine, wrong, "SELECT id FROM items WHERE price * 1.5 IN @xs ORDER BY id", ids, values);
            await ExpectAsync(
                engine,
                wrong,
                "SELECT id FROM items WHERE price * 1.5 NOT IN @xs ORDER BY id",
                string.Join(" ", Items.Select(i => i.Id.ToString()).Except(ids.Split(' '))),
                values);
        }

        AssertNone(wrong);
    }

    /// <summary>A parameter beside a column is written as a number too, and SQLite still seeks the column's index.</summary>
    [Theory]
    [InlineData("price > @x", "SEARCH items USING INDEX by_price (price>?)")]
    [InlineData("price = @x", "SEARCH items USING INDEX by_price (price=?)")]
    [InlineData("price BETWEEN @x AND @x", "SEARCH items USING INDEX by_price (price>? AND price<?)")]
    [InlineData("price IN (@x, @x, @x)", "SEARCH items USING INDEX by_price (price=?)")]
    [InlineData("price * 1.5 > @x", "SCAN items")]
    public async Task Sqlite_seeks_its_index_for(string condition, string seek)
    {
        var file = await _places.SqliteFileAsync(Table);
        await using var engine = await _places.EngineAsync("sqlite", null, Sqlite(file));
        var prepared = await engine.PrepareAsync($"SELECT id FROM items WHERE {condition}", ct: TestContext.Current.CancellationToken);
        var sent = Assert.Single(PlanWalker.Rels(prepared.Plan.Root), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;
        Assert.Contains("CAST(? AS DECIMAL(", sent, StringComparison.Ordinal);

        await using var connection = new SqliteConnection("Data Source=" + file);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + sent.Replace("?", "2.5", StringComparison.Ordinal);
        await using var plan = await explain.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await plan.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(seek, plan.GetString(3));
    }
}
