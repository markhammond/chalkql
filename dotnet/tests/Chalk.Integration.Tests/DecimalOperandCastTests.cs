using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Client;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests;

/// <summary>
/// The examples in <c>docs/numbers.md</c>, "Precision, and .NET's decimal". A product of DECIMALs whose
/// precisions add to 38 or more is typed at 38 digits and gives up decimal places; a cast of each operand
/// down to the precision its values need keeps them, and a cast of the result comes too late. A
/// <c>DECIMAL(38,18)</c> amount of 1.000000000000000001 holds its smallest unit, 10^-18.
/// </summary>
public sealed class DecimalOperandCastTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task Times_an_integer_keeps_the_smallest_unit_only_with_its_operands_cast(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync(executor);

        var (plain, cast, castAfter) = await ThreeAsync(
            engine,
            "SELECT amount * n,"
            + " CAST(amount AS DECIMAL(28,18)) * CAST(n AS DECIMAL(9,0)),"
            + " CAST(amount * n AS DECIMAL(38,18))"
            + " FROM holdings");

        Assert.Equal((38, 7), plain.Type);
        Assert.Equal(3.0000000m, plain.Value);
        Assert.Equal((38, 18), cast.Type);
        Assert.Equal(3.000000000000000003m, cast.Value);
        Assert.Equal(3m, castAfter.Value);
    }

    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task Times_a_price_keeps_more_places_with_its_operands_cast(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync(executor);

        // Exactly 2.00000001000000000200000001, 26 places.
        var (plain, cast, rounded) = await ThreeAsync(
            engine,
            "SELECT amount * price,"
            + " CAST(amount AS DECIMAL(28,18)) * CAST(price AS DECIMAL(14,8)),"
            + " ROUND(CAST(amount AS DECIMAL(28,18)) * CAST(price AS DECIMAL(14,8)), 8)"
            + " FROM holdings");

        Assert.Equal((38, 6), plain.Type);
        Assert.Equal(2.000000m, plain.Value);
        Assert.Equal((38, 21), cast.Type);
        Assert.Equal(2.000000010000000002000m, cast.Value);
        Assert.Equal(2.00000001m, rounded.Value);
    }

    private static readonly Holding[] Holdings = [new(1, 1.000000000000000001m, 3, 2.00000001m)];

    private async Task<ChalkEngine> CreateEngineAsync(ExecutionEngine executor) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "decimal-operand-cast",
            Sources = [new PocoSourceBuilder("mem").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("holdings", Holdings).Build()],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = executor },
        });

    private static async Task<(Column, Column, Column)> ThreeAsync(ChalkEngine engine, string sql)
    {
        var columns = new List<Column>();
        var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
        await using var execution = await engine.ExecuteAsync(
            prepared, (IReadOnlyList<object?>)[], ct: TestContext.Current.CancellationToken);
        await foreach (var batch in execution.Batches)
        {
            for (var c = 0; c < batch.ColumnCount; c++)
            {
                var column = (Decimal128Array)batch.Column(c);
                var type = (Decimal128Type)column.Data.DataType;
                columns.Add(new Column((type.Precision, type.Scale), column.GetValue(0)!.Value));
            }

            batch.Dispose();
        }

        Assert.Equal(3, columns.Count);
        return (columns[0], columns[1], columns[2]);
    }

    private sealed record Column((int Precision, int Scale) Type, decimal Value);

    public sealed record Holding(
        int Id,
        [property: ChalkColumn(Precision = 38, Scale = 18)] decimal Amount,
        int N,
        [property: ChalkColumn(Precision = 38, Scale = 8)] decimal Price);
}
