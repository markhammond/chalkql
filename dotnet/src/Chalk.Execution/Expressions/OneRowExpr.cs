using Chalk.Catalog;
using Chalk.Execution.Vectors;

namespace Chalk.Execution.Expressions;

/// <summary>
/// The value of a subquery that stands for one, given how many rows the subquery has for this row: the value
/// as it is, NULL where it has none, and an error where it has more than one.
/// </summary>
/// <remarks>
/// Only the lanes being evaluated can raise, as with a division by zero: a row a filter turned away, or one that
/// does not take this branch of a <c>CASE</c>, may have any number of rows.
/// </remarks>
internal sealed class OneRowExpr(ChalkType type, IVectorExpr value, IVectorExpr rows) : VectorExprBase(type)
{
    /// <summary>What both executors raise for a second row.</summary>
    internal static InvalidOperationException MoreThanOne() => new(
        "A subquery that stands for one value gave more than one row. Narrow it to one, by a key or LIMIT 1, or "
        + "take one value of its rows with an aggregate such as MAX.");

    public override Vector Evaluate(EvalContext context)
    {
        var length = context.Length;
        var counts = rows.Evaluate(context);
        var lanes = Lanes<long>.From(counts);
        var selection = context.SelectionMask;
        for (var i = 0; i < length; i++)
        {
            if (lanes[i] > 1 && lanes.IsValid(i) && (selection.IsEmpty || Apache.Arrow.BitUtility.GetBit(selection, i)))
            {
                throw MoreThanOne();
            }
        }

        return value.Evaluate(context);
    }
}
