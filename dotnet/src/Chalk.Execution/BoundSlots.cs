using Chalk.Ir;

namespace Chalk.Execution;

/// <summary>
/// Where a plan's named bound scalars sit among an execution's values
/// (<c>docs/design/16-entitlements.md</c> §2, D209).
/// </summary>
/// <remarks>
/// The statement's own parameters come first, numbered as the planner numbered them; the plan's bound
/// scalars follow, in the order <see cref="Chalk.Ir.BoundScalars"/> reads off the plan. So every
/// parameter — the caller's and the context's alike — is one index into one array, and nothing in the
/// executor has to know which kind it was holding.
/// </remarks>
internal sealed class BoundSlots
{
    /// <summary>What a plan under prepare-time binding needs: nothing at all.</summary>
    public static BoundSlots None { get; } = new([], 0);

    private readonly IReadOnlyList<BoundScalar> _bound;
    private readonly int _statementParameters;

    private BoundSlots(IReadOnlyList<BoundScalar> bound, int statementParameters)
    {
        _bound = bound;
        _statementParameters = statementParameters;
    }

    /// <summary>The slots of <paramref name="bound"/>, after <paramref name="statementParameters"/>.</summary>
    public static BoundSlots Of(IReadOnlyList<BoundScalar> bound, int statementParameters) =>
        bound.Count == 0 ? None : new BoundSlots(bound, statementParameters);

    /// <summary>
    /// The index this parameter reads: its own, or the slot its name was given for this type. A native
    /// query may read a value as another type than a policy beside it does, and each has its own slot.
    /// </summary>
    public static int Of(Expr param, BoundSlots slots) => slots.Find(param.Param, param.Type);

    /// <summary>The same, for a bound that carries no type: any slot of its name.</summary>
    public static int Of(DynamicParam param, BoundSlots slots) => slots.Find(param, type: null);

    private int Find(DynamicParam param, Chalk.Ir.Type? type)
    {
        if (param.BoundKey.Length == 0)
        {
            return (int)param.Index;
        }

        for (var i = 0; i < _bound.Count; i++)
        {
            if (string.Equals(_bound[i].Name, param.BoundKey, StringComparison.Ordinal)
                && (type is null || type.Equals(_bound[i].Type)))
            {
                return _statementParameters + i;
            }
        }

        throw new InvalidPlanException(
            "I-IR-3",
            "param",
            $"a DynamicParam names the bound value '{param.BoundKey}' and the plan lists none, "
            + "so there is no value for it to read");
    }
}
