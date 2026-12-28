using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;

namespace Chalk.Execution.Expressions;

/// <summary>
/// A call to a client-bodied function (D78, D79). The kernel is resolved at plan compilation, so a
/// missing or mistyped implementation is an error from <c>PrepareAsync</c>, never mid-stream.
/// </summary>
/// <remarks>
/// <para>
/// Volatility decides how often the kernel runs. <c>IMMUTABLE</c> and <c>VOLATILE</c> are evaluated
/// per batch over every lane — the planner has already made sure a volatile call is neither folded
/// nor de-duplicated. A <c>STABLE</c> call whose arguments are all constant is evaluated once per
/// execution and broadcast, which is what makes <c>as_of()</c> one value across a whole result.
/// </para>
/// <para>
/// Validity is the engine's: whatever the kernel wrote is narrowed to the batch's selected lanes,
/// and for a strict function it is also intersected with the arguments' own validity — so a kernel
/// that answers on a NULL lane cannot make one appear.
/// </para>
/// <para>
/// A call of an <c>IMMUTABLE</c> or <c>STABLE</c> function that several expressions of one operator
/// name is compiled once and answers once per batch (D293); the compiler does that for every
/// non-trivial subtree now, through <see cref="SharedExpr"/> (D299). A <c>VOLATILE</c> call is never
/// shared, nor is any subtree that holds one.
/// </para>
/// <para>
/// The host's body is run for the rows this evaluation is for and no other (F529). A built-in kernel
/// may compute a lane nothing will read; a host's body may not: it can raise, it can count or keep what
/// it is given, and it is the host's code that would see a row a policy hides. Where a filter, a policy
/// or a <c>CASE</c> branch left rows out, a delegate is not called for them, and for a kernel of the
/// host's own, which takes whole columns, the rows that remain are packed together and the answers go
/// back to the rows they are for.
/// </para>
/// </remarks>
internal sealed class UserScalarExpr : VectorExprBase
{
    private readonly IVectorFunction _kernel;
    private readonly IVectorExpr[] _args;
    private readonly bool _strict;
    private readonly bool _stable;
    private readonly bool _constant;
    private readonly ColumnView[] _views;
    private readonly VectorScratch?[] _broadcast;
    private readonly VectorScratch? _stableScratch;
    private int _stableGeneration = -1;

    /// <summary>
    /// For a kernel of the host's own, the arguments' kept rows, packed, and the answers for them, spread
    /// again (F529). A delegate's row loop skips the rest itself and needs neither.
    /// </summary>
    private readonly ColumnCopier[]? _packed;
    private readonly ColumnCopier? _spread;

    /// <summary>The kept rows in order, and for each row its place among them, or -1; grown, never shrunk.</summary>
    private int[] _kept = [];
    private int[] _place = [];

    public UserScalarExpr(
        ChalkType type,
        IVectorFunction kernel,
        IVectorExpr[] args,
        bool strict,
        Volatility volatility)
        : base(type)
    {
        _kernel = kernel;
        _args = args;
        _strict = strict;
        _stable = volatility == Volatility.Stable;
        _views = new ColumnView[args.Length];
        _broadcast = new VectorScratch?[args.Length];
        if (kernel is not Tier1Kernel)
        {
            _packed = [.. args.Select(a => new ColumnCopier(a.Type))];
            _spread = new ColumnCopier(type);
        }

        _constant = args.All(a => a is LiteralExpr);
        _stableScratch = _stable && _constant ? new VectorScratch(type) : null;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var length = context.Length;
        return _stableScratch is not null
            ? Broadcast(context, length)
            : Run(context, length, Scratch);
    }

    /// <summary>
    /// The kernel's answers for <paramref name="length"/> rows, NULL for a row this evaluation is not for.
    /// </summary>
    private Vector Run(EvalContext context, int length, VectorScratch into)
    {
        if (_spread is null)
        {
            return Call(context, length, into, context.SelectionMemory, pack: false);
        }

        var kept = Keep(context.SelectionMask, length);
        if (kept == length)
        {
            return Call(context, length, into, default, pack: false);
        }

        _spread.Begin();
        if (kept == 0)
        {
            _spread.AppendNulls(length);
        }
        else
        {
            _spread.AppendGatherOrNull(
                Call(context, kept, into, default, pack: true).View, _place.AsSpan(0, length));
        }

        return Vector.Transient(_spread.FinishView(), length);
    }

    /// <summary>Lists the rows <paramref name="mask"/> keeps, and returns how many there are.</summary>
    private int Keep(ReadOnlySpan<byte> mask, int length)
    {
        if (mask.IsEmpty)
        {
            return length;
        }

        if (_kept.Length < length)
        {
            _kept = new int[length];
            _place = new int[length];
        }

        var kept = 0;
        for (var row = 0; row < length; row++)
        {
            if (BitUtility.GetBit(mask, row))
            {
                _place[row] = kept;
                _kept[kept++] = row;
            }
            else
            {
                _place[row] = -1;
            }
        }

        return kept;
    }

    /// <summary>
    /// One call of the kernel over <paramref name="count"/> rows: the batch's own, of which a delegate is
    /// called for those in <paramref name="mask"/>, or with <paramref name="pack"/> the ones
    /// <see cref="Keep"/> listed.
    /// </summary>
    private Vector Call(EvalContext context, int count, VectorScratch into, ReadOnlyMemory<byte> mask, bool pack)
    {
        for (var i = 0; i < _args.Length; i++)
        {
            var value = _args[i].Evaluate(context);
            _views[i] = value.IsScalar ? BroadcastArgument(i, value, count)
                : pack ? _packed![i].Gather(value.View, _kept.AsSpan(0, count))
                : value.View;
        }

        var call = new FunctionContext
        {
            RowCount = count,
            Now = context.Now,
            Arena = context.Arena,
            Kept = mask,
        };
        _kernel.Invoke(_views.AsSpan(0, _args.Length), into.Writer, in call);

        if (ColumnKinds.IsVariableLength(ColumnKinds.Of(into.Type)))
        {
            return into.FinishVarLen();
        }

        // A kernel that answered on no lane at all — a strict function over a NULL constant — never
        // asked for the value buffer, so it is sized here before the view is taken.
        _ = into.RawValues(count);

        var validity = into.MutableValidity(count);
        if (validity.IsEmpty)
        {
            return into.Finish(count, 0);
        }

        if (_strict)
        {
            for (var i = 0; i < _args.Length; i++)
            {
                Validity.AndFrom(validity, _views[i], count);
            }
        }

        return into.Finish(count, Validity.CountNulls(validity, count));
    }

    /// <summary>
    /// A <c>STABLE</c> call of constants: evaluated once per execution on a single lane, then copied
    /// across the batch. The generation counter is what says "this is a new execution".
    /// </summary>
    private Vector Broadcast(EvalContext context, int length)
    {
        var stable = _stableScratch!;
        if (_stableGeneration != context.Generation)
        {
            // Of constants, and so of no row: one answer, whichever rows this evaluation is for.
            Call(context, 1, stable, default, pack: false);
            _stableGeneration = context.Generation;
        }

        // Whatever its type: text was read here as if it had a width (F533).
        return Scratch.BroadcastRow(stable.FinishWritten(1), length, context.SelectionMask);
    }

    /// <summary>A constant argument, spread over the batch so the kernel sees one shape only.</summary>
    private ColumnView BroadcastArgument(int index, in Vector value, int length)
    {
        var scratch = _broadcast[index] ??= new VectorScratch(_args[index].Type);
        var kind = ColumnKinds.Of(scratch.Type);
        if (ColumnKinds.IsVariableLength(kind))
        {
            scratch.BeginVarLen(length, nullable: true);
            for (var row = 0; row < length; row++)
            {
                if (value.Scalar.IsNull)
                {
                    scratch.AppendNull();
                }
                else
                {
                    scratch.AppendValue(value.Scalar.ReadBytes());
                }
            }

            return scratch.FinishVarLen().View;
        }

        var width = ColumnKinds.Width(kind);
        var lanes = scratch.RawValues(length);
        var bits = scratch.BeginValidity(length);
        for (var row = 0; row < length; row++)
        {
            if (value.Scalar.IsNull)
            {
                lanes.Slice(row * width, width).Clear();
                continue;
            }

            ScalarLanes.Write(kind, value.Scalar, lanes.Slice(row * width, width));
            BitUtility.SetBit(bits, row);
        }

        return scratch.Finish(length, Validity.CountNulls(bits, length)).View;
    }
}
