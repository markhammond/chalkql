using System.Globalization;
using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An aggregate's argument is worked out only for the rows its <c>FILTER</c> keeps, in ChalkQL and in
/// each database: every argument here fails for a row that the filter leaves out.
/// </summary>
/// <remarks>
/// DuckDB works the argument out for every row, so it is sent the argument inside a <c>CASE</c>.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class FilteredArgumentTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    // Row 1's qty is 12345, whose product is past the largest BIGINT; rows 2 and 3 have 7 and -45.
    private const string Product = "qty * 1000000000000000";

    // A number for row 2 alone. SQLite reads 0 where the others fail.
    private const string Number = "CAST(CASE WHEN id = 2 THEN '42' ELSE name END AS INTEGER)";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(PeopleSources.All), MemberType = typeof(PeopleSources))]
    public async Task An_argument_is_worked_out_for_the_rows_its_filter_keeps(string source)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var people = new PeopleSources(sidecar, postgres);
        await using var engine = await people.EngineAsync(source);

        foreach (var (aggregate, expected) in new (string, decimal?)[]
        {
            ($"SUM({Product}) FILTER (WHERE id IN (2, 3))", -38_000_000_000_000_000m),
            ($"MIN({Product}) FILTER (WHERE id IN (2, 3))", -45_000_000_000_000_000m),
            ($"COUNT({Product}) FILTER (WHERE id IN (2, 3))", 2m),
            ($"COUNT(DISTINCT {Product}) FILTER (WHERE id IN (2, 3))", 2m),
            ($"SUM({Product}) FILTER (WHERE id > 100)", null),
            ($"MAX({Number}) FILTER (WHERE id = 2)", 42m),
            ($"SUM({Number}) FILTER (WHERE id = 2)", 42m),
            ($"SUM(CASE WHEN id IN (2, 3) THEN {Product} END)", -38_000_000_000_000_000m),
        })
        {
            foreach (var (sql, column) in new[]
            {
                ($"SELECT {aggregate} AS a FROM people", 0),
                ($"SELECT COUNT(*) AS n, {aggregate} AS a, SUM(id) FILTER (WHERE id < 3) AS s FROM people", 1),
                ($"SELECT a FROM (SELECT id * 0 AS g, {aggregate} AS a FROM people GROUP BY id * 0) t", 0),
                ($"SELECT {aggregate} AS a FROM people WHERE id < 200 HAVING COUNT(*) > 1", 0),
            })
            {
                var row = Assert.Single(await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct)));
                Assert.True(
                    expected == (row[column] is { } value ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : null),
                    $"{source}: {sql} gave {row[column] ?? "NULL"}, not {expected?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}");
            }
        }
    }

    /// <summary>A filter over a parameter, or a list of them, guards its argument the same way.</summary>
    [Theory]
    [MemberData(nameof(PeopleSources.All), MemberType = typeof(PeopleSources))]
    public async Task A_filter_over_a_parameter_guards_its_argument(string source)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var people = new PeopleSources(sidecar, postgres);
        await using var engine = await people.EngineAsync(source);

        foreach (var (sql, parameters, expected) in new (string, object, long)[]
        {
            ("SELECT SUM(qty * @by) FILTER (WHERE id = @id) AS a FROM people WHERE id < @below", new { by = 1_000_000_000_000_000L, id = 2, below = 6 }, 7_000_000_000_000_000),
            ($"SELECT SUM({Product}) FILTER (WHERE id IN @ids) AS a FROM people", new { ids = new[] { 2, 3 } }, -38_000_000_000_000_000),
            ($"SELECT MAX({Product}) FILTER (WHERE @name IS NULL OR name = @name) AS a FROM people WHERE id > 1", new { name = "abc" }, -45_000_000_000_000_000),
        })
        {
            var statement = await engine.PrepareAsync(sql, parameterValueHints: parameters, ct: Ct);
            var row = Assert.Single(await PeopleSources.RowsAsync(engine, statement, parameters));
            Assert.Equal(expected, Convert.ToInt64(row[0], CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Two filters guard one argument apart, and DuckDB still does the whole of it.</summary>
    [Fact]
    public async Task DuckDb_is_sent_each_argument_guarded_by_its_own_filter()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var people = new PeopleSources(sidecar, postgres);
        await using var engine = await people.EngineAsync("duckdb");

        var statement = await engine.PrepareAsync(
            $"SELECT SUM({Product}) FILTER (WHERE id = 2) AS a, SUM({Product}) FILTER (WHERE id = 3) AS b, "
                + "SUM(qty) FILTER (WHERE id = 1) AS c FROM people",
            ct: Ct);

        var sent = Assert.Single(PeopleSources.Sent(statement));
        Assert.Equal(3, sent.Split("FILTER").Length - 1);
        Assert.Equal(2, sent.Split("CASE").Length - 1);
        Assert.Equal(
            [7_000_000_000_000_000m, -45_000_000_000_000_000m, 12345m],
            Assert.Single(await PeopleSources.RowsAsync(engine, statement))
                .Select(v => Convert.ToDecimal(v, CultureInfo.InvariantCulture)));
    }
}
