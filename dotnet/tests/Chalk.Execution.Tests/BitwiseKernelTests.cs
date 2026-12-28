using Chalk.Catalog;
using Chalk.Execution.Tests.Harness;
using Chalk.Ir;
using Chalk.TestKit;

namespace Chalk.Execution.Tests;

/// <summary>
/// BITAND, BITOR, BITXOR and BITNOT over each integer kind, in both engines (D434). The sign's bit is a
/// bit like the others, nothing overflows at either end of a kind's range, and a NULL operand answers NULL.
/// </summary>
public sealed class BitwiseKernelTests
{
    /// <summary>Two values, and what C# makes of them: the kinds' ends, zero, -1 and flags.</summary>
    private static readonly (long? A, long? B)[] Pairs =
    [
        (6, 12), (-7, 12), (-7, -2), (0, -1), (-1, -1), (127, -128), (-128, 127), (-128, -128), (null, 4), (4, null), (null, null),
    ];

    public static TheoryData<TypeKind, int> Kinds()
    {
        var data = new TheoryData<TypeKind, int>();
        foreach (var kind in new[] { TypeKind.I8, TypeKind.I16, TypeKind.I32, TypeKind.I64 })
        {
            foreach (var batchSize in new[] { 1, 3, 1024 })
            {
                data.Add(kind, batchSize);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Each_bit_is_worked_out_by_itself(TypeKind kind, int batchSize)
    {
        var (type, least, most) = kind switch
        {
            TypeKind.I8 => (ChalkType.Int8(nullable: true), (long)sbyte.MinValue, (long)sbyte.MaxValue),
            TypeKind.I16 => (ChalkType.Int16(nullable: true), short.MinValue, short.MaxValue),
            TypeKind.I32 => (ChalkType.Int32(nullable: true), int.MinValue, int.MaxValue),
            _ => (ChalkType.Int64(nullable: true), long.MinValue, long.MaxValue),
        };
        (long? A, long? B)[] pairs = [.. Pairs, (least, most), (most, least), (least, least), (most, most), (least, -1), (most, 1)];
        var table = new TestTable
        {
            Name = "pairs",
            Columns = [("a", type), ("b", type)],
            Rows = [.. pairs.Select(p => new object?[] { p.A, p.B })],
        };
        var source = TestData.Source(table);
        var row = table.RowType();
        var ir = type.ToProto();
        foreach (var reference in new[] { false, true })
        {
            async Task Answers(FunctionId function, Func<long?, long?, long?> expected, params int[] columns) =>
                Assert.Equal(
                    pairs.Select(p => (object?)expected(p.A, p.B)).ToList(),
                    (await Runner.ProjectAsync(
                        IrBuilder.Call(function, ir, [.. columns.Select(c => IrBuilder.Ref(row, c))]), source, table, batchSize, reference))
                    .Select(v => v is null ? null : (object?)Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture)));

            await Answers(FunctionId.BitAnd, (a, b) => a & b, 0, 1);
            await Answers(FunctionId.BitOr, (a, b) => a | b, 0, 1);
            await Answers(FunctionId.BitXor, (a, b) => a ^ b, 0, 1);
            await Answers(FunctionId.BitNot, (a, _) => ~a, 0);
        }
    }
}
