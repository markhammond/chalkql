using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Execution.Vectors;

namespace Chalk.Execution.Expressions;

/// <summary>
/// Two rows compared as SQL compares rows (F363, D390): <c>(ts, id) &gt; (?, ?)</c>. Left to right,
/// the first pair that differs, or holds a NULL, decides; a NULL leaves the lane NULL, and rows equal
/// in every pair answer as the last pair's own comparison does.
/// </summary>
/// <remarks>
/// For each pair but the last there are two kernels, the strict comparison the rows are ordered by
/// and the equality that hands the lane on, and for the last the comparison as written; each is the
/// pair's ordinary comparison, so NaN and DECIMAL scale answer as they do there. A pair is evaluated
/// only over the lanes every pair before it tied on, as <see cref="KleeneExpr"/> evaluates an operand
/// only where the ones before it left a lane open, so a value is read where SQL reads it and no further.
/// </remarks>
internal sealed class RowComparisonExpr : VectorExprBase
{
    private readonly IVectorExpr[] _before;
    private readonly IVectorExpr[] _equal;
    private readonly IVectorExpr _last;
    private readonly LaneScope _beforeLanes = new();
    private readonly LaneScope _equalLanes = new();
    private readonly LaneScope _lastLanes = new();
    private byte[] _decided = [];
    private byte[] _unknown = [];

    public RowComparisonExpr(ChalkType type, IVectorExpr[] before, IVectorExpr[] equal, IVectorExpr last)
        : base(type)
    {
        _before = before;
        _equal = equal;
        _last = last;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var length = context.Length;
        if (_decided.Length < length)
        {
            _decided = new byte[length];
            _unknown = new byte[length];
        }

        var decided = _decided.AsSpan(0, length);
        var unknown = _unknown.AsSpan(0, length);
        decided.Clear();
        unknown.Clear();
        var result = Scratch.Values<byte>(length);
        result.Clear();

        var open = length;
        for (var k = 0; k < _before.Length && open > 0; k++)
        {
            var before = Lanes<byte>.From(_beforeLanes.Evaluate(context, _before[k], decided, 1));
            var equal = Lanes<byte>.From(_equalLanes.Evaluate(context, _equal[k], decided, 1));
            for (var i = 0; i < length; i++)
            {
                if (decided[i] != 0)
                {
                    continue;
                }

                if (!before.IsValid(i))
                {
                    unknown[i] = 1;
                }
                else if (before[i] != 0)
                {
                    result[i] = 1;
                }
                else if (equal.IsValid(i) && equal[i] != 0)
                {
                    continue; // tied: the next pair decides
                }

                decided[i] = 1;
                open--;
            }
        }

        if (open > 0)
        {
            var last = Lanes<byte>.From(_lastLanes.Evaluate(context, _last, decided, 1));
            for (var i = 0; i < length; i++)
            {
                if (decided[i] != 0)
                {
                    continue;
                }

                if (last.IsValid(i))
                {
                    result[i] = last[i];
                }
                else
                {
                    unknown[i] = 1;
                }
            }
        }

        var nulls = 0;
        var bits = Scratch.BeginValidity(length);
        for (var i = 0; i < length; i++)
        {
            if (unknown[i] == 0)
            {
                BitUtility.SetBit(bits, i);
            }
            else
            {
                nulls++;
            }
        }

        if (nulls == 0)
        {
            Scratch.NoValidity();
        }

        return Scratch.Finish(length, nulls);
    }
}
