using System.Globalization;
using System.Reflection;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// Integer arithmetic answers alike at every conformance level, and raises alike when a result does not
/// fit. At two of them, SQL Server's and BigQuery's, the planner used to write it with operators no
/// executor has, so <c>id + 1</c> was refused.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class IntegerArithmeticTests(SharedSidecar sidecar)
{
    private sealed record Lot(int Id, long Qty);

    private static readonly Lot[] Rows = [new(1, 5), new(2, -7), new(3, long.MaxValue)];

    /// <summary>Every level there is a name for.</summary>
    public static TheoryData<string> Levels =>
        [.. typeof(SqlConformance).GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(SqlConformance)).Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static SqlConformance Level(string name) => (SqlConformance)typeof(SqlConformance).GetProperty(name)!.GetValue(null)!;

    [Theory]
    [MemberData(nameof(Levels))]
    public async Task Integer_arithmetic_answers_alike_at_every_level(string name)
    {
        var level = Level(name);
        await using var engine = await EngineAsync();

        var rows = await RowsAsync(engine, level, "SELECT id + 1, qty - id, qty * 2, qty / 2, -qty FROM lots WHERE id + 1 < 4 ORDER BY id");
        var total = await RowsAsync(engine, level, "SELECT SUM(qty + 1) FROM lots WHERE id < 3");

        Assert.Equal(
            Rows.Where(r => r.Id + 1 < 4).Select(r => string.Join(":", r.Id + 1, r.Qty - r.Id, r.Qty * 2, r.Qty / 2, -r.Qty)),
            rows);
        Assert.Equal([Rows.Where(r => r.Id < 3).Sum(r => r.Qty + 1).ToString(CultureInfo.InvariantCulture)], total);
    }

    /// <summary>
    /// What those two levels ask for, a result that does not fit being an error, every level does: over a
    /// column, and where the planner could work it out, which it used to do as Java does and get -2147483648.
    /// </summary>
    [Theory]
    [InlineData("SELECT qty + 1 FROM lots")]
    [InlineData("SELECT -2 - qty FROM lots")]
    [InlineData("SELECT qty * 2 FROM lots")]
    [InlineData("SELECT 2147483647 + 1 FROM lots")]
    [InlineData("SELECT -2147483647 - 2 FROM lots")]
    [InlineData("SELECT 9223372036854775807 * 2 FROM lots")]
    [InlineData("SELECT 9223372036854775807 + id FROM lots WHERE id = 2")]
    [InlineData("SELECT id FROM lots WHERE 2147483647 + 1 < 0")]
    public async Task A_result_that_does_not_fit_is_an_error_at_every_level(string sql)
    {
        await using var engine = await EngineAsync();

        var wanted = await Assert.ThrowsAnyAsync<Exception>(() => RowsAsync(engine, SqlConformance.Default, sql));
        foreach (var name in Levels.Select(l => l.Data))
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => RowsAsync(engine, Level(name), sql));

            Assert.Equal((wanted.GetType(), wanted.Message), (failure.GetType(), failure.Message));
        }

        Assert.Contains("overflow", wanted.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<List<string>> RowsAsync(ChalkEngine engine, SqlConformance level, string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, new PrepareOptions { Conformance = level }, ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(":", row)));
            }
        }

        return rows;
    }

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "integer-arithmetic",
            Sources = [new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("lots", Rows).Build()],
            Planner = sidecar.CreatePlanner(),
        });
    }
}
