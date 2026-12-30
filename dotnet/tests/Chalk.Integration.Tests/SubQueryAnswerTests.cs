using System.Globalization;
using Chalk.Arrow;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// Sub-queries and the planner's answers over in-process tables, as EF Core's Northwind suites write them
/// (design 83 §5): an <c>EXISTS</c> taken as a value (F309), <c>TIMESTAMPADD</c> over a timestamp literal
/// (F310), a correlated first row inside an expression (F311), a <c>HAVING</c> on an aggregate whose output
/// shares a position with its grouping column (F312), a correlated sub-query over a <c>GROUP BY</c> on unique
/// keys (F314), and the two shapes Calcite cannot rewrite, refused by name rather than failing as internal
/// errors.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SubQueryAnswerTests(SharedSidecar sidecar)
{
    private sealed record Customer(string Id, string Name, string City);

    private sealed record Order(int Id, string CustomerId, DateTime Placed, int Amount);

    private sealed record Line(int OrderId, int Product, int Qty);

    private static readonly Customer[] Customers =
    [
        new("A", "Alpha", "Berlin"),
        new("B", "Beta", "London"),
        new("C", "Gamma", "London"),
        new("D", "Delta", "Paris"),
    ];

    // A has two orders, the earlier the second; B has one; C and D have none.
    private static readonly Order[] Orders =
    [
        new(1, "A", new DateTime(1997, 8, 25), 10),
        new(2, "A", new DateTime(1997, 1, 14), 20),
        new(3, "B", new DateTime(1996, 9, 18), 30),
    ];

    private static readonly Line[] Lines = [new(1, 11, 5), new(1, 12, 6), new(3, 13, 7)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// An <c>EXISTS</c> taken as a value keeps its sub-query's emptiness when the sub-query holds a correlated
    /// <c>NOT EXISTS</c> of its own (F309): every customer matches itself, so no customer lacks a match, and
    /// two customers have no order.
    /// </summary>
    [Fact]
    public async Task An_exists_taken_as_a_value_over_a_correlated_not_exists_is_answered_right()
    {
        await using var engine = await EngineAsync();

        const string Unmatched = "SELECT 1 FROM customers c WHERE NOT EXISTS (SELECT 1 FROM customers c1 WHERE c.Id = c1.Id)";
        Assert.Equal(Rows(R(true)), await RowsAsync(engine, $"SELECT NOT EXISTS ({Unmatched})"));
        Assert.Equal(Rows(R(false)), await RowsAsync(engine, $"SELECT EXISTS ({Unmatched})"));

        const string Orderless = "SELECT 1 FROM customers c WHERE NOT EXISTS (SELECT 1 FROM orders o WHERE o.CustomerId = c.Id)";
        Assert.Equal(Rows(R(true)), await RowsAsync(engine, $"SELECT EXISTS ({Orderless})"));
        Assert.Equal(Rows(R(false)), await RowsAsync(engine, $"SELECT NOT EXISTS ({Orderless})"));

        // Two levels down, as EF Core writes All(…).
        Assert.Equal(
            Rows(R(true)),
            await RowsAsync(engine,
                "SELECT NOT EXISTS (SELECT 1 FROM customers c WHERE NOT EXISTS (SELECT 1 FROM customers c0 "
                + "WHERE EXISTS (SELECT 1 FROM customers c1 WHERE c.Id = c1.Id)))"));
    }

    /// <summary>
    /// <c>TIMESTAMPADD</c> by microseconds over a timestamp literal and an amount that is not a constant moves
    /// the literal, whatever side of 1970 it is on (F310): the literal's milliseconds were read as microseconds.
    /// </summary>
    [Fact]
    public async Task Timestampadd_by_microseconds_moves_a_timestamp_literal()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(
                R(1, new DateTime(2000, 1, 1, 0, 0, 1), new DateTime(1900, 1, 1, 0, 1, 0)),
                R(2, new DateTime(2000, 1, 1, 0, 0, 2), new DateTime(1900, 1, 1, 0, 2, 0)),
                R(3, new DateTime(2000, 1, 1, 0, 0, 3), new DateTime(1900, 1, 1, 0, 3, 0))),
            await RowsAsync(engine,
                "SELECT Id, TIMESTAMPADD(MICROSECOND, Id * 1000000, TIMESTAMP '2000-01-01 00:00:00'), "
                + "TIMESTAMPADD(MICROSECOND, CAST(Id AS BIGINT) * 60000000, TIMESTAMP '1900-01-01 00:00:00') "
                + "FROM orders ORDER BY Id"));
    }

    /// <summary>
    /// A correlated sub-query reading its first row by an order plans inside an expression (F311): added to,
    /// wrapped in <c>COALESCE</c>, compared in a <c>WHERE</c>, and twice in one select list. Each was refused,
    /// the planner meeting the <c>ROW_NUMBER</c> its own decorrelation wrote.
    /// </summary>
    [Fact]
    public async Task A_correlated_first_row_plans_inside_an_expression()
    {
        await using var engine = await EngineAsync();

        const string First = "(SELECT o.Amount FROM orders o WHERE o.CustomerId = c.Id ORDER BY o.Placed FETCH FIRST 1 ROWS ONLY)";
        Assert.Equal(
            Rows(R("A", 21, 20, 20), R("B", 31, 30, 30), R("C", null, 0, null), R("D", null, 0, null)),
            await RowsAsync(engine,
                $"SELECT c.Id, {First} + 1, COALESCE({First}, 0), "
                + "(SELECT o.Amount FROM orders o WHERE o.CustomerId = c.Id ORDER BY o.Placed, o.Id FETCH FIRST 1 ROWS ONLY) "
                + "FROM customers c ORDER BY c.Id"));
        Assert.Equal(
            Rows(R("B")),
            await RowsAsync(engine, $"SELECT c.Id FROM customers c WHERE {First} > 25 ORDER BY c.Id"));
    }

    /// <summary>
    /// A <c>HAVING</c> on an aggregate plans when the aggregate's output position is the grouping column's
    /// position in the table (F312 (a)): the estimate read <c>COUNT(*) > 1</c> as <c>CustomerId > 1</c> and failed
    /// the plan on the numeric bound against a VARCHAR column.
    /// </summary>
    [Fact]
    public async Task A_having_on_an_aggregate_is_estimated_over_the_aggregate()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(R("A", 2L, 3L)),
            await RowsAsync(engine,
                "SELECT CustomerId, COUNT(*), SUM(Id) FROM orders GROUP BY CustomerId HAVING COUNT(*) > 1 "
                + "ORDER BY COUNT(*), CustomerId"));
    }

    /// <summary>
    /// A correlated sub-query over a <c>GROUP BY</c> whose keys are unique reads the column it names (F314):
    /// with <c>Id</c> the key, the converter removed the aggregate and the sub-query compared <c>c2.City</c> with
    /// <c>c.Name</c>, the column at <c>City</c>'s position in the aggregate's row, and counted nothing.
    /// </summary>
    [Fact]
    public async Task A_correlated_sub_query_over_unique_group_keys_reads_the_column_it_names()
    {
        await using var engine = await EngineAsync();

        const string Count = "(SELECT COUNT(*) FROM customers c2 WHERE c2.City = c.City)";
        var expected = Rows(R("A", "Berlin", 1L), R("B", "London", 2L), R("C", "London", 2L), R("D", "Paris", 1L));
        Assert.Equal(expected, await RowsAsync(engine, $"SELECT c.Id, c.City, {Count} FROM customers c GROUP BY c.Id, c.City ORDER BY c.Id"));
        Assert.Equal(expected, await RowsAsync(engine, $"SELECT c.Id, c.City, {Count} FROM customers c ORDER BY c.Id"));
    }

    /// <summary>
    /// An aggregate of an outer query's column inside a sub-query is refused naming it (F312 (d)), where
    /// Calcite's converter failed its own assertion and the caller saw an internal error.
    /// </summary>
    [Fact]
    public async Task An_aggregate_of_an_outer_column_inside_a_sub_query_is_refused_by_name()
    {
        await using var engine = await EngineAsync();

        var refusal = await Assert.ThrowsAsync<PlanningException>(
            () => engine.PrepareAsync(
                "SELECT o.CustomerId, COALESCE((SELECT COUNT(*) + MIN(o.Id) FROM customers c WHERE c.City = 'London' "
                + "GROUP BY c.City FETCH FIRST 1 ROWS ONLY), 0) FROM orders o GROUP BY o.CustomerId", ct: Ct).AsTask());

        Assert.Equal(PlanErrorKinds.Unsupported, refusal.Kind);
        Assert.Contains("an aggregate of an outer query's column inside a sub-query", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// First rows nested two deep, the inner one reading a column of each query outside it, are refused as a
    /// correlated sub-query Calcite's decorrelator cannot rewrite (F312 (b)), not as its internal fault.
    /// </summary>
    [Fact]
    public async Task First_rows_nested_two_deep_over_both_outer_queries_are_refused_by_name()
    {
        await using var engine = await EngineAsync();

        var refusal = await Assert.ThrowsAsync<PlanningException>(() => engine.PrepareAsync(NestedTwoDeep, ct: Ct).AsTask());

        Assert.Equal(PlanErrorKinds.Unsupported, refusal.Kind);
        Assert.Contains("correlated subquery could not be decorrelated", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The planner keeps nothing of a statement it fails on. However often it does, the refusal says the same, and
    /// every other statement has the plan and the rows it had before, in between and at the same time.
    /// </summary>
    [Fact]
    public async Task Statements_the_planner_fails_on_change_nothing_for_the_others()
    {
        await using var engine = await EngineAsync();
        const string Other = "SELECT c.Id FROM customers c WHERE EXISTS (SELECT 1 FROM orders o WHERE o.CustomerId = c.Id AND o.Amount > {0}) ORDER BY c.Id";
        var before = await engine.PrepareAsync(string.Format(CultureInfo.InvariantCulture, Other, 0), ct: Ct);

        var refusals = await Task.WhenAll(Enumerable.Range(1, 200).Select(async i =>
        {
            // A different text each time, so that each is planned.
            var refusal = await Assert.ThrowsAsync<PlanningException>(() => engine.PrepareAsync(NestedTwoDeep + $" LIMIT {i}", ct: Ct).AsTask());
            if (i % 20 == 0)
            {
                var other = await engine.PrepareAsync(string.Format(CultureInfo.InvariantCulture, Other, -i), ct: Ct);
                Assert.Equal(PlanWalker.Rels(before.Plan).Select(r => r.KindCase), PlanWalker.Rels(other.Plan).Select(r => r.KindCase));
            }

            return (refusal.Kind, Text: refusal.Message);
        }));

        var kind = Assert.Single(refusals.Select(r => r.Kind).Distinct());
        Assert.Equal(PlanErrorKinds.Unsupported, kind);
        Assert.All(refusals, r => Assert.Contains("correlated subquery could not be decorrelated", r.Text, StringComparison.Ordinal));
        Assert.Equal(Rows(R("A"), R("B")), await RowsAsync(engine, string.Format(CultureInfo.InvariantCulture, Other, 1)));
    }

    private const string NestedTwoDeep =
        "SELECT COALESCE((SELECT COALESCE((SELECT l.Qty FROM lines l WHERE o.Id = l.OrderId AND l.OrderId <> CHAR_LENGTH(c.Id) "
        + "ORDER BY l.OrderId, l.Product FETCH FIRST 1 ROWS ONLY), 0) FROM orders o WHERE c.Id = o.CustomerId "
        + "ORDER BY o.Id FETCH FIRST 1 ROWS ONLY), 0) FROM customers c ORDER BY c.Id";

    private static object?[] R(params object?[] values) => values;

    private static List<object?[]> Rows(params object?[][] rows) => [.. rows];

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("mem")
            .AddTable("customers", Customers, t => t.UniqueKey(c => c.Id))
            .AddTable("orders", Orders, t => t.UniqueKey(o => o.Id))
            .AddTable("lines", Lines, t => t.UniqueKey(l => l.OrderId, l => l.Product))
            .Build();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    private static async Task<List<object?[]>> RowsAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var rows = new List<object?[]>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        return rows;
    }
}
