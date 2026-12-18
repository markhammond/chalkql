using Chalk.Execution.Tests.Harness;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.TestKit;

namespace Chalk.Execution.Tests;

/// <summary>
/// F363, D390: two rows compared as SQL compares rows, in both engines. Left to right, the first pair
/// that differs, or holds a NULL, decides: a NULL after the deciding pair changes nothing, a NULL
/// before it leaves the answer NULL, and a NaN is neither before, equal to nor after anything, so a
/// pair holding one is false. Rows equal in every pair are at or before, and at or after, each other.
/// </summary>
public sealed class RowComparisonKernelTests
{
    public static TheoryData<int> BatchSizes() => TestData.BatchSizeData;

    /// <summary>The left row (a, b, c) and the right row (x, y, z) of each case, side by side.</summary>
    private static TestTable Rows { get; } = new()
    {
        Name = "rows",
        Columns =
        [
            ("a", ChalkType.Int32(nullable: true)),
            ("b", ChalkType.Float64(nullable: true)),
            ("c", ChalkType.Decimal(18, 4, nullable: true)),
            ("x", ChalkType.Int32(nullable: true)),
            ("y", ChalkType.Float64(nullable: true)),
            ("z", ChalkType.Decimal(18, 4, nullable: true)),
        ],
        Rows =
        [
            [1L, 1.0, 1.0m, 1L, 1.0, 1.0m],              // equal in every pair
            [1L, 2.0, 0.5m, 1L, 1.0, 9.0m],              // the second pair decides: after
            [2L, 0.0, 0.0m, 1L, 9.0, 9.0m],              // the first pair decides: after
            [1L, null, 1.0m, 1L, 1.0, 1.0m],             // a NULL in the deciding pair
            [null, 1.0, 1.0m, 1L, 1.0, 1.0m],           // a NULL in the first pair
            [1L, double.NaN, 1.0m, 1L, 1.0, 1.0m],       // a NaN in the deciding pair
            [0L, 9.0, 9.0m, 1L, 0.0, 0.0m],              // the first pair decides: before
            [1L, 1.0, 1.0m, 1L, 1.0, null],              // tied but for a NULL in the third pair
            [2L, null, null, 1L, 1.0, 1.0m],             // decided before the NULLs
            [1L, 1.0, 0.50m, 1L, 1.0, 0.5000m],          // DECIMAL equal at another written scale
        ],
    };

    private static Expr Rowwise(FunctionId function, int width)
    {
        var row = Rows.RowType();
        var args = new List<Expr>();
        for (var i = 0; i < width; i++)
        {
            args.Add(IrBuilder.Ref(row, i));
        }

        for (var i = 0; i < width; i++)
        {
            args.Add(IrBuilder.Ref(row, 3 + i));
        }

        return IrBuilder.Call(function, IrBuilder.Bool(nullable: true), [.. args]);
    }

    [Theory]
    [MemberData(nameof(BatchSizes))]
    public async Task Two_values_compare_left_to_right_in_both_engines(int batchSize)
    {
        var source = TestData.Source(Rows);
        var expected = new Dictionary<FunctionId, bool?[]>
        {
            [FunctionId.RowGt] = [false, true, true, null, null, false, false, false, true, false],
            [FunctionId.RowGe] = [true, true, true, null, null, false, false, true, true, true],
            [FunctionId.RowLt] = [false, false, false, null, null, false, true, false, false, false],
            [FunctionId.RowLe] = [true, false, false, null, null, false, true, true, false, true],
        };
        foreach (var reference in new[] { false, true })
        {
            foreach (var (function, answers) in expected)
            {
                Assert.Equal(
                    answers.Cast<object?>().ToList(),
                    await Runner.ProjectAsync(Rowwise(function, 2), source, Rows, batchSize, reference));
            }
        }
    }

    [Theory]
    [MemberData(nameof(BatchSizes))]
    public async Task Three_values_compare_left_to_right_in_both_engines(int batchSize)
    {
        var source = TestData.Source(Rows);
        var expected = new Dictionary<FunctionId, bool?[]>
        {
            [FunctionId.RowGt] = [false, true, true, null, null, false, false, null, true, false],
            [FunctionId.RowGe] = [true, true, true, null, null, false, false, null, true, true],
            [FunctionId.RowLt] = [false, false, false, null, null, false, true, null, false, false],
            [FunctionId.RowLe] = [true, false, false, null, null, false, true, null, false, true],
        };
        foreach (var reference in new[] { false, true })
        {
            foreach (var (function, answers) in expected)
            {
                Assert.Equal(
                    answers.Cast<object?>().ToList(),
                    await Runner.ProjectAsync(Rowwise(function, 3), source, Rows, batchSize, reference));
            }
        }

        var row = Rows.RowType();
        await Runner.AssertEnginesAgreeAsync(
            IrBuilder.Plan(IrBuilder.Project(
                IrBuilder.Read(Rows.Name, row),
                [
                    ("gt", Rowwise(FunctionId.RowGt, 3)),
                    ("ge", Rowwise(FunctionId.RowGe, 2)),
                    ("lt", Rowwise(FunctionId.RowLt, 3)),
                    ("le", Rowwise(FunctionId.RowLe, 1)),
                ])),
            source);
    }
}
