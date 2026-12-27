using Chalk.Catalog;
using Chalk.Client;
using Chalk.Incremental;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using static Chalk.Integration.Tests.TablePlaces;

namespace Chalk.Integration.Tests;

/// <summary>
/// DECIMALs compared, in process under both executors and in each database. Two of these columns share no
/// type of 38 digits: <c>fine</c> has 18 places and <c>whole</c> has 38 digits before the point, and what
/// Calcite types the pair as rounds 0.6 to 1. Each value is compared as it is instead (F511), and so is a
/// constant with more places than the sum it is compared with.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DecimalComparisonTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    private sealed record Amount(
        int Id,
        [property: ChalkColumn(Precision = 38, Scale = 18)] decimal? Fine,
        [property: ChalkColumn(Precision = 38, Scale = 0)] decimal? Whole,
        [property: ChalkColumn(Precision = 28, Scale = 2)] decimal Mid,
        [property: ChalkColumn(Precision = 38, Scale = 20)] decimal Finest,
        long Big,
        [property: ChalkColumn(Precision = 10, Scale = 2)] decimal Price);

    private static readonly Amount[] Amounts =
    [
        new(1, 0.6m, 1, 0.60m, 0.6m, 1, 100.00m),
        new(2, 1m, 1, 1.00m, 1m, 1, 100.01m),
        new(3, 1.0000001m, 1, 1.00m, 1.0000001m, 1, 99.99m),
        new(4, 2.4999999m, 3, 2.50m, 1.9999999m, 2, 0.01m),
        new(5, -0.4m, 0, -0.40m, -0.4m, 0, -100.00m),
        new(6, null, 2, 7.25m, 7m, 7, 2.50m),
        new(7, 5m, null, 5.00m, 5m, 5, 5.00m),
    ];

    public static TheoryData<string> Places => TablePlaces.All;

    public static TheoryData<string, JoinStrategy> Strategies()
    {
        var strategies = new TheoryData<string, JoinStrategy>();
        foreach (var place in new[] { "sqlite", "duckdb", "duckdb-arrow", "postgresql" })
        {
            strategies.Add(place, JoinStrategy.Local);
            strategies.Add(place, JoinStrategy.Lookup);
        }

        return strategies;
    }

    private static readonly string Table =
        "CREATE TABLE amounts(id INTEGER NOT NULL, fine DECIMAL(38,18), whole DECIMAL(38,0), mid DECIMAL(28,2) NOT NULL, finest DECIMAL(38,20) NOT NULL, big BIGINT NOT NULL, price DECIMAL(10,2) NOT NULL);"
        + " INSERT INTO amounts VALUES "
        + string.Join(", ", Amounts.Select(a => $"({a.Id}, {Sql(a.Fine)}, {Sql(a.Whole)}, {Sql(a.Mid)}, {Sql(a.Finest)}, {a.Big}, {Sql(a.Price)})"));

    private Task<ChalkEngine> EngineAsync(string place) => _places.EngineAsync(place, "amounts", Amounts, Table);

    private static readonly (string Sql, Func<Amount, bool?> Answer)[] Conditions =
    [
        ("fine = whole", a => Is(a.Fine, a.Whole, o => o == 0)),
        ("whole = fine", a => Is(a.Fine, a.Whole, o => o == 0)),
        ("fine <> whole", a => Is(a.Fine, a.Whole, o => o != 0)),
        ("fine < whole", a => Is(a.Fine, a.Whole, o => o < 0)),
        ("fine <= whole", a => Is(a.Fine, a.Whole, o => o <= 0)),
        ("fine > whole", a => Is(a.Fine, a.Whole, o => o > 0)),
        ("whole >= fine", a => Is(a.Whole, a.Fine, o => o >= 0)),
        ("whole = mid", a => Is(a.Whole, a.Mid, o => o == 0)),
        ("whole > mid", a => Is(a.Whole, a.Mid, o => o > 0)),
        ("fine = mid", a => Is(a.Fine, a.Mid, o => o == 0)),
        ("finest = big", a => a.Finest == a.Big),
        ("finest < big", a => a.Finest < a.Big),
        ("whole = 0.6", a => a.Whole is null ? null : false),
        ("whole > 0.5", a => Is(a.Whole, 0.5m, o => o > 0)),
        ("whole < 1.4", a => Is(a.Whole, 1.4m, o => o < 0)),
        ("1.6 < whole", a => Is(a.Whole, 1.6m, o => o > 0)),
        ("whole + 0 > 1.6", a => Is(a.Whole, 1.6m, o => o > 0)),
        ("whole BETWEEN 0.5 AND 1.5", a => a.Whole is null ? null : a.Whole is > 0.5m and < 1.5m),
        ("whole IN (0.6, 1.4, 3)", a => a.Whole is null ? null : a.Whole == 3),
        ("whole NOT IN (0.6, 1.4, 3)", a => a.Whole is null ? null : a.Whole != 3),
        ("fine IN (whole, mid)", a => a.Fine is null ? null : a.Fine == a.Mid || a.Fine == a.Whole ? true : a.Whole is null ? null : false),
        ("fine NOT IN (whole, mid)", a => a.Fine is null ? null : a.Fine == a.Mid || a.Fine == a.Whole ? false : a.Whole is null ? null : true),
        ("fine BETWEEN whole AND 5", a => a.Fine is null ? null : a.Whole is null ? null : a.Fine >= a.Whole),
        ("fine IS DISTINCT FROM whole", a => a.Fine != a.Whole),
        ("fine IS NOT DISTINCT FROM whole", a => a.Fine == a.Whole),
        ("NULLIF(fine, whole) IS NULL", a => a.Fine is null || a.Fine == a.Whole),
        ("CASE fine WHEN whole THEN 1 WHEN mid THEN 2 ELSE 3 END = 1", a => a.Fine is not null && a.Fine == a.Whole),
        ("(fine, id) < (whole, 5)", a => a.Fine is null || a.Whole is null ? null : a.Fine < a.Whole || (a.Fine == a.Whole && a.Id < 5)),
        ("(fine, id) >= (whole, 5)", a => a.Fine is null || a.Whole is null ? null : a.Fine > a.Whole || (a.Fine == a.Whole && a.Id >= 5)),
        ("(id, fine) = (id, whole)", a => Is(a.Fine, a.Whole, o => o == 0)),
        ("(id, fine) <> (id, whole)", a => Is(a.Fine, a.Whole, o => o != 0)),
        ("(fine, id) IN ((whole, 2), (mid, 5))", a => Is(a.Fine, a.Whole, o => o == 0) & (a.Id == 2) | Is(a.Fine, a.Mid, o => o == 0) & (a.Id == 5)),
        ("(whole, id) > (0.5, 2)", a => Is(a.Whole, 0.5m, o => o > 0)),
        ("ABS(fine) > ABS(whole)", a => a.Fine is null || a.Whole is null ? null : Math.Abs(a.Fine.Value) > Math.Abs(a.Whole.Value)),
        ("COALESCE(fine, 0) > COALESCE(whole, 0)", a => (a.Fine ?? 0) > (a.Whole ?? 0)),
        ("fine = (SELECT MIN(whole) + 1 FROM amounts)", a => a.Fine is null ? null : a.Fine == 1),
        ("fine IN (SELECT whole FROM amounts WHERE whole IS NOT NULL)", a => a.Fine is null ? null : a.Fine == 1),
        ("fine NOT IN (SELECT whole FROM amounts WHERE whole IS NOT NULL)", a => a.Fine is null ? null : a.Fine != 1),
        ("whole > ANY (SELECT fine FROM amounts WHERE fine > 2)", a => a.Whole is null ? null : a.Whole > 2.4999999m),
        ("fine < ALL (SELECT whole FROM amounts WHERE whole > 0)", a => a.Fine is null ? null : a.Fine < 1),
        ("EXISTS (SELECT 1 FROM amounts b WHERE b.whole = amounts.fine)", a => a.Fine == 1),
        ("NOT EXISTS (SELECT 1 FROM amounts b WHERE b.whole = amounts.fine)", a => a.Fine != 1),
    ];

    private static bool? Is(decimal? left, decimal? right, Func<int, bool> test) =>
        left is { } l && right is { } r ? test(l.CompareTo(r)) : null;

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Conditions_in(string place)
    {
        await using var engine = await EngineAsync(place);
        var wrong = new List<string>();
        foreach (var (sql, answer) in Conditions)
        {
            await ExpectAsync(engine, wrong, $"SELECT id FROM amounts WHERE {sql} ORDER BY id", string.Join(" ", Amounts.Where(a => answer(a) == true).Select(a => a.Id)));
            await ExpectAsync(engine, wrong, $"SELECT id FROM amounts WHERE NOT ({sql}) ORDER BY id", string.Join(" ", Amounts.Where(a => answer(a) == false).Select(a => a.Id)));
            await ExpectAsync(engine, wrong, $"SELECT CASE WHEN {sql} THEN 'yes' WHEN NOT ({sql}) THEN 'no' END FROM amounts ORDER BY id", string.Join(" ", Amounts.Select(a => answer(a) is { } b ? b ? "yes" : "no" : "null")));
        }

        AssertNone(wrong);
    }

    private static readonly (string Sql, string Answer)[] Clauses =
    [
        ("SELECT a.id * 10 + b.id FROM amounts a JOIN amounts b ON a.fine = b.whole ORDER BY 1", "21 22 23"),
        ("SELECT a.id * 10 + b.id FROM amounts b JOIN amounts a ON b.whole = a.fine ORDER BY 1", "21 22 23"),
        ("SELECT a.id, b.id FROM amounts a LEFT JOIN amounts b ON a.fine = b.whole ORDER BY a.id, b.id", "1 2 2 2 3 4 5 6 7"),
        ("SELECT COUNT(*) FROM amounts a FULL JOIN amounts b ON a.fine = b.whole", "13"),
        ("SELECT a.id * 10 + b.id FROM amounts a JOIN amounts b ON a.fine = b.whole AND a.id = b.id ORDER BY 1", "22"),
        ("SELECT a.id * 10 + b.id FROM amounts a JOIN amounts b ON a.fine > b.whole AND a.id = b.id ORDER BY 1", "33"),
        ("SELECT a.id * 10 + b.id FROM amounts a, amounts b WHERE a.finest = b.big AND b.id = 1 ORDER BY 1", "21"),
        ("SELECT a.id * 10 + b.id FROM (SELECT id, fine AS v FROM amounts) a JOIN (SELECT id, whole AS v FROM amounts) b USING (v) ORDER BY 1", "21 22 23"),
        ("SELECT a.id * 10 + b.id FROM (SELECT id, fine AS v FROM amounts WHERE fine IS NOT NULL ORDER BY fine LIMIT 100) a JOIN (SELECT id, whole AS v FROM amounts WHERE whole IS NOT NULL ORDER BY whole LIMIT 100) b ON a.v = b.v ORDER BY 1", "21 22 23"),
        ("SELECT id FROM amounts GROUP BY id HAVING SUM(price) > 100.005 ORDER BY id", "2"),
        ("SELECT id FROM amounts GROUP BY id HAVING SUM(price) = 100.005 ORDER BY id", ""),
        ("SELECT id FROM amounts GROUP BY id HAVING SUM(price) < -99.995 ORDER BY id", "5"),
        ("SELECT id FROM amounts GROUP BY id HAVING SUM(price) IN (100.005, 5) ORDER BY id", "7"),
        ("SELECT id FROM amounts GROUP BY id HAVING SUM(fine) = SUM(whole) ORDER BY id", "2"),
        ("SELECT id FROM amounts GROUP BY id HAVING SUM(finest) < SUM(price) AND SUM(finest) > 1 ORDER BY id", "3"),
        ("SELECT COUNT(*) FILTER (WHERE fine = whole) FROM amounts", "1"),
        ("SELECT SUM(CASE WHEN fine < whole THEN 1 ELSE 0 END) FROM amounts", "3"),
        ("SELECT id FROM (SELECT id, SUM(price) OVER (PARTITION BY id) AS s FROM amounts) t WHERE s > 100.005 ORDER BY id", "2"),
        ("SELECT id FROM amounts WHERE price > (SELECT AVG(fine) FROM amounts) AND price < 3 ORDER BY id", "6"),
        ("SELECT id FROM amounts WHERE whole > (SELECT AVG(fine) - 0.7 FROM amounts) AND id < 4 ORDER BY id", "1 2 3"),
        ("SELECT GREATEST(finest, big) FROM amounts WHERE id < 5 ORDER BY id", "1 1 1.0000001 2"),
        ("SELECT LEAST(finest, big) FROM amounts WHERE id < 5 ORDER BY id", "0.6 1 1 1.9999999"),
        ("SELECT id FROM amounts ORDER BY fine = whole DESC NULLS LAST, id", "2 1 3 4 5 6 7"),
        ("SELECT id FROM amounts WHERE whole = CAST(0.6 AS DECIMAL(38, 18)) ORDER BY id", ""),
        ("SELECT id FROM amounts WHERE fine > CAST('1' AS DECIMAL(38, 0)) ORDER BY id", "3 4 7"),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Clauses_in(string place)
    {
        await using var engine = await EngineAsync(place);
        var wrong = new List<string>();
        foreach (var (sql, answer) in Clauses)
        {
            await ExpectAsync(engine, wrong, sql, answer);
        }

        AssertNone(wrong);
    }

    /// <summary>A parameter with more places than the column it is compared with is not rounded to it.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task Bound_in(string place)
    {
        await using var engine = await EngineAsync(place);
        var wrong = new List<string>();
        foreach (var (condition, value, answer) in new (string, decimal, string)[]
        {
            ("whole = CAST(@x AS DECIMAL(38, 18))", 0.6m, ""),
            ("whole = CAST(@x AS DECIMAL(38, 18))", 1m, "1 2 3"),
            ("whole > CAST(@x AS DECIMAL(38, 18))", 0.6m, "1 2 3 4 6"),
            ("whole IN (CAST(@x AS DECIMAL(38, 18)), 3)", 0.6m, "4"),
            ("(whole, id) > (CAST(@x AS DECIMAL(38, 18)), 2)", 1m, "3 4 6"),
            ("fine = @x", 0.6m, "1"),
        })
        {
            await ExpectAsync(engine, wrong, $"SELECT id FROM amounts WHERE {condition} ORDER BY id", answer, value);
        }

        AssertNone(wrong);
    }

    private static readonly (string Sql, object?[] Values, string Answer, bool Sought)[] Sought =
    [
        ("SELECT id FROM amounts WHERE whole = CAST(@x AS DECIMAL(38, 18)) ORDER BY id", [100.6m], "", false),
        ("SELECT id FROM amounts WHERE whole = CAST(@x AS DECIMAL(38, 18)) ORDER BY id", [101m], "101", false),
        ("SELECT id FROM amounts WHERE whole = @x ORDER BY id", [101m], "101", true),
        ("SELECT id FROM amounts WHERE whole = 100.6 ORDER BY id", [], "", false),
        ("SELECT id FROM amounts WHERE whole IN (100.6, 101) ORDER BY id", [], "101", true),
        ("SELECT id FROM amounts WHERE whole > 3999.4 ORDER BY id", [], "4000", true),
        ("SELECT id FROM amounts WHERE whole > 100.4 AND whole < 102.6 ORDER BY id", [], "101 102", true),
        ("SELECT id FROM amounts WHERE whole >= CAST(@x AS DECIMAL(38, 18)) AND whole < 103 ORDER BY id", [100.6m], "101 102", true),
        ("SELECT id FROM amounts WHERE fine = CAST(@x AS DECIMAL(38, 0)) ORDER BY id", [102m], "102", false),
        ("SELECT id FROM amounts WHERE fine = big AND big = 102 ORDER BY id", [], "102", true),
        ("SELECT b.id FROM (SELECT * FROM amounts WHERE id IN (101, 102)) a JOIN amounts b ON a.fine = b.whole ORDER BY b.id", [], "102", false),
        ("SELECT b.id FROM (SELECT * FROM amounts WHERE id IN (101, 102)) a JOIN amounts b ON a.whole = b.fine ORDER BY b.id", [], "102", false),
        ("SELECT b.id FROM (SELECT * FROM amounts WHERE id IN (101, 102)) a JOIN amounts b ON a.fine = b.big ORDER BY b.id", [], "102", false),
    ];

    [Fact]
    public async Task An_index_finds_the_rows_a_scan_does()
    {
        Amount[] many = [.. Enumerable.Range(1, 4000).Select(i => new Amount(i, i % 2 == 0 ? i : i - 0.4m, i, i, i % 2 == 0 ? i : i - 0.4m, i, i))];
        var wrong = new List<string>();
        foreach (var indexed in new[] { false, true })
        {
            await using var engine = await _places.EngineAsync(
                "vectorised",
                null,
                new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                    .AddTable("amounts", many, t => _ = indexed ? t.UniqueKey(a => a.Id).Index(a => a.Whole).Index(a => a.Fine).Index(a => a.Big) : t)
                    .Build());
            foreach (var (sql, values, answer, sought) in Sought)
            {
                await ExpectAsync(engine, wrong, sql, answer, values);
                var plan = (await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken)).Plan;
                var seeks = Chalk.Ir.PlanWalker.Has(plan, Chalk.Ir.Rel.KindOneofCase.IndexLookup);
                if (seeks != (sought && indexed))
                {
                    wrong.Add($"{sql}\n   {(seeks ? "seeks" : "does not seek")} an index");
                }
            }
        }

        AssertNone(wrong);
    }

    private static readonly (string Sql, string Answer)[] Across =
    [
        ("SELECT a.id * 10 + b.id FROM own.amounts a JOIN main.amounts b ON a.fine = b.whole ORDER BY 1", "21 22 23"),
        ("SELECT a.id * 10 + b.id FROM own.amounts a JOIN main.amounts b ON a.whole = b.fine ORDER BY 1", "12 22 32"),
        ("SELECT a.id * 10 + b.id FROM own.amounts a JOIN main.amounts b ON a.big = b.finest ORDER BY 1", "12 22 32 66 77"),
        ("SELECT a.id * 10 + b.id FROM own.amounts a JOIN main.amounts b ON a.fine = b.whole AND a.id = b.id ORDER BY 1", "22"),
        ("SELECT a.id * 10 + b.id FROM own.amounts a JOIN main.amounts b ON a.mid * 2 = b.price * 2 ORDER BY 1", "46 77"),
        ("SELECT a.id * 10 + b.id FROM own.amounts a JOIN main.amounts b ON a.price * 1.5 = b.price * 1.5 ORDER BY 1", "11 22 33 44 55 66 77"),
        ("SELECT a.id FROM own.amounts a WHERE a.price * 1.5 IN (SELECT b.price * 1.5 FROM main.amounts b) ORDER BY 1", "1 2 3 4 5 6 7"),
        ("SELECT a.id FROM own.amounts a WHERE a.fine IN (SELECT b.whole FROM main.amounts b) ORDER BY 1", "2"),
        ("SELECT a.id FROM own.amounts a WHERE NOT EXISTS (SELECT 1 FROM main.amounts b WHERE b.whole = a.fine) ORDER BY 1", "1 3 4 5 6 7"),
        ("SELECT b.id FROM own.amounts a JOIN main.amounts b ON b.fine < a.whole AND a.id = b.id ORDER BY 1", "1 4 5"),
    ];

    /// <summary>
    /// A join of a table in memory with a database's, matched here, and with the database asked for the rows
    /// that match, as a list of parameters.
    /// </summary>
    [Theory]
    [MemberData(nameof(Strategies))]
    public async Task Across_a_table_and(string place, JoinStrategy strategy)
    {
        await using var engine = await _places.EngineAsync(
            place,
            new CrossSourceJoinPolicy { Pairs = [new SourcePairRule { LeftSource = "", RightSource = "db", Allowed = [strategy] }] },
            new PocoSourceBuilder("own", "own").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("amounts", Amounts).Build(),
            await _places.SourceAsync(place, "amounts", Amounts, Table));
        var wrong = new List<string>();
        foreach (var (sql, answer) in Across)
        {
            await ExpectAsync(engine, wrong, sql, answer);
        }

        // The look-up is asked for once, so that this is not two tests of one plan.
        var plan = (await engine.PrepareAsync(Across[0].Sql, ct: TestContext.Current.CancellationToken)).Plan;
        Assert.Equal(strategy == JoinStrategy.Lookup, Chalk.Ir.PlanWalker.Has(plan, Chalk.Ir.Rel.KindOneofCase.LookupJoin));
        AssertNone(wrong);
    }

    private struct RowKey
    {
        public long Key;
    }

    private struct RowValue
    {
        public double V;
    }

    /// <summary>A view kept up to date by its changes gives the rows its statement would.</summary>
    [Theory]
    [InlineData("a.fine = b.whole")]
    [InlineData("a.fine = b.whole AND a.id <= b.id")]
    [InlineData("a.id = b.id AND a.fine < b.whole")]
    [InlineData("a.id = b.id AND a.fine <= b.whole AND b.whole IN (0.6, 1, 2)")]
    public async Task A_maintained_view_keeps_the_rows_of(string condition)
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("amounts", (IReadOnlyList<Amount>)Amounts, out var table, t => t.Keyed(a => a.Id))
            .Build();
        await using var engine = await _places.EngineAsync("vectorised", null, source);
        var sql = $"SELECT CAST(a.id * 100 + b.id AS BIGINT) AS k, CAST(a.price AS DOUBLE) AS v FROM amounts a JOIN amounts b ON {condition}";
        foreach (var maintenance in new[] { ViewMaintenance.Incremental, ViewMaintenance.Recompute })
        {
            await using var view = await engine.MaterializeAsync(
                sql,
                new ViewOptions<RowKey, RowValue>
                {
                    Key = ["k"],
                    LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                    Maintenance = maintenance,
                    Map = static (in ViewRow row, out RowKey key, out RowValue value) =>
                    {
                        key = new RowKey { Key = row.GetInt64(0) };
                        value = new RowValue { V = row.GetDouble(1) };
                    },
                },
                ct);
            var replica = new Replica();
            var cursor = ViewCursor.Start;
            foreach (var fine in new[] { 1m, 1.4m, 2m, -0.4m, 0m })
            {
                await engine.RefreshAsync(r => r.Upsert(table, [Amounts[0] with { Fine = fine }, new Amount(8, fine + 1, 1, 0, 0, 0, 8)]), ct);
                await view.UpdateAsync(ct);
                view.Drain(ref cursor, replica);
                var wrong = new List<string>();
                await ExpectAsync(engine, wrong, sql + " ORDER BY k", string.Join(" ", replica.Rows.Keys.Order()));
                Assert.True(wrong.Count == 0, $"{maintenance}, fine = {fine}: " + string.Join("\n", wrong));
                Assert.NotEmpty(replica.Rows);
            }
        }
    }

    private sealed class Replica : IViewSink<RowKey, RowValue>
    {
        public Dictionary<long, double> Rows { get; } = [];

        public void Reset() => Rows.Clear();

        public void Upsert(in RowKey key, in RowValue row) => Rows[key.Key] = row.V;

        public void Delete(in RowKey key) => Rows.Remove(key.Key);

        public void Commit(long version, uint checksum)
        {
        }
    }

    /// <summary>
    /// The type a choice between two is given holds the most whole digits, so places are rounded where 38
    /// digits are too few for both: what <c>docs/numbers.md</c> says, and how to keep them.
    /// </summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    public async Task A_choice_between_two_keeps_the_whole_digits(string place)
    {
        await using var engine = await EngineAsync(place);
        var wrong = new List<string>();
        await ExpectAsync(engine, wrong, "SELECT COALESCE(fine, whole) FROM amounts ORDER BY id", "1 1 1 2 0 2 5");
        await ExpectAsync(engine, wrong, "SELECT COALESCE(fine, CAST(whole AS DECIMAL(20, 0))) FROM amounts ORDER BY id", "0.6 1 1.0000001 2.4999999 -0.4 2 5");
        await ExpectAsync(engine, wrong, "SELECT CASE WHEN id < 4 THEN fine ELSE whole END FROM amounts ORDER BY id", "1 1 1 3 0 2 null");
        await ExpectAsync(engine, wrong, "SELECT fine FROM amounts WHERE id = 1 UNION ALL SELECT whole FROM amounts WHERE id = 4 ORDER BY 1", "1 3");
        AssertNone(wrong);
    }

    [Fact]
    public async Task An_as_of_join_on_two_that_share_no_type_is_refused()
    {
        await using var engine = await EngineAsync("vectorised");
        var refused = await Assert.ThrowsAnyAsync<ChalkException>(async () => await engine.PrepareAsync(
            "SELECT a.id, b.id FROM amounts a ASOF JOIN amounts b MATCH_CONDITION a.fine >= b.whole ON a.id = b.id",
            ct: TestContext.Current.CancellationToken));
        Assert.Equal(
            "Unsupported query: an as-of join's MATCH_CONDITION of DECIMAL(38, 18) and DECIMAL(38, 0) is not supported by this planner. "
            + "No DECIMAL of 38 digits holds every value of both, and it is matched in one type. Cast one side to a DECIMAL with fewer digits.",
            refused.Message.Split(" [", 2)[0]);
    }
}
