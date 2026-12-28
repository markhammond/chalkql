using Chalk.Catalog;
using Chalk.Execution.Expressions;
using Chalk.Execution.Vectors;
using Chalk.Sources;

namespace Chalk.Execution.Windowing;

/// <summary>
/// A client-bodied aggregate over a frame (D80). Which algorithm runs is decided by what the host
/// declared: with <c>Remove</c> the state slides, and without it every frame is recomputed.
/// </summary>
/// <remarks>
/// <para>
/// The sliding path is the one <c>WindowAggregateEvaluator</c> uses for the built-ins: both bounds
/// only move forward, so a row that enters is added once and a row that leaves is removed once.
/// It applies when the host gave an inverse <em>and</em> the frame excludes nothing — an
/// <c>EXCLUDE</c> cuts a hole that a sliding state cannot express, so those frames are recomputed,
/// which is slower and gives the same answer (§5's recorded positive).
/// </para>
/// <para>
/// <c>Merge</c> is not used here. The segment tree of step 19 is built over the built-ins' own sum
/// state, and putting a host's <typeparamref name="TState"/> in its nodes is a larger change than
/// step 22 needs — recomputation already covers every frame the tree would. ADR 0021 records it.
/// </para>
/// </remarks>
internal sealed class WindowUserAggregateEvaluator<TState, TIn, TOut> : WindowValueEvaluator
    where TState : struct
    where TIn : allows ref struct
{
    private readonly AggregateSpec<TState, TIn, TOut> _spec;
    private readonly int _valueColumn;

    /// <summary>The frame's values and how often each is in it, where <c>DISTINCT</c> asks for each once.</summary>
    private readonly LaneMultiset? _seen;
    private readonly byte[] _scratch = new byte[16];

    /// <summary>
    /// A COMPOSITE result (D291, D294): the compiled writer of <c>Finish</c>'s record, and the column the
    /// frames' records are appended to as they are computed — in row order, which is the order the
    /// operator computes partitions in — and emitted from row by row. Null for a scalar result, whose
    /// answers are the base class's raw lanes.
    /// </summary>
    private readonly CompositeEmitter<TOut>? _composite;
    private readonly ColumnCopier? _records;

    /// <summary>The input's and the result's lane formats (D298).</summary>
    private readonly LaneFormat _input;
    private readonly LaneFormat _result;
    private ColumnView _recordView;
    private bool _recordsFinished;
    private int _written;

    public WindowUserAggregateEvaluator(
        ChalkType inputType,
        ChalkType resultType,
        string name,
        AggregateSpec<TState, TIn, TOut> spec,
        int valueColumn,
        bool distinct)
        : base(resultType)
    {
        _spec = spec;
        _valueColumn = valueColumn;
        _seen = distinct ? new LaneMultiset() : null;
        _input = new LaneFormat(inputType, $"the input of '{name}'");
        _result = new LaneFormat(resultType, $"the result of '{name}'");
        if (resultType.Kind == Ir.TypeKind.Composite)
        {
            _composite = CompositeEmitters.For<TOut>(resultType, $"the result of '{name}'");
            _records = new ColumnCopier(resultType);
        }
    }

    public override void Begin(ExecutionArena arena, int rows)
    {
        base.Begin(arena, rows);
        if (_records is not null)
        {
            _records.Begin(rows);
            _recordsFinished = false;
            _written = 0;
        }
    }

    public override void Emit(ColumnCopier copier, WindowRun run, int row)
    {
        if (_records is null)
        {
            base.Emit(copier, run, row);
            return;
        }

        if (!_recordsFinished)
        {
            _recordView = _records.FinishView();
            _recordsFinished = true;
        }

        copier.AppendRow(_recordView, row);
    }

    public override void Compute(WindowRun run, int start, int end)
    {
        var column = run.Columns[_valueColumn];
        if (_spec.Remove is null || !run.NoExclusion)
        {
            Recompute(run, column, start, end);
            return;
        }

        var state = Start();
        var low = start;
        var high = start - 1;
        for (var i = start; i < end; i++)
        {
            var lo = run.FrameLo[i];
            var hi = run.FrameHi[i];
            if (lo > hi)
            {
                state = Start();
                low = lo;
                high = lo - 1;
                Write(i, state);
                continue;
            }

            if (low > high || lo > high || hi < low)
            {
                state = Start();
                for (var r = lo; r <= hi; r++)
                {
                    AddRow(ref state, column, r);
                }
            }
            else
            {
                for (var r = low; r < lo; r++)
                {
                    RemoveRow(ref state, column, r);
                }

                for (var r = high + 1; r <= hi; r++)
                {
                    AddRow(ref state, column, r);
                }
            }

            low = lo;
            high = hi;
            Write(i, state);
        }
    }

    private void Recompute(WindowRun run, WindowColumn column, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var state = Start();
            var lo = run.FrameLo[i];
            var hi = run.FrameHi[i];
            for (var r = lo; r <= hi; r++)
            {
                if (!run.Excluded(i, r))
                {
                    AddRow(ref state, column, r);
                }
            }

            Write(i, state);
        }
    }

    /// <summary>An empty frame's state.</summary>
    private TState Start()
    {
        _seen?.Clear();
        return _spec.Init();
    }

    private void AddRow(ref TState state, WindowColumn column, int row)
    {
        if (column.IsValid(row) && _seen?.Add(column.Lane(row, _scratch)) != false)
        {
            _spec.Add(ref state, LaneCodec.Read<TIn>(column.View, row, in _input));
        }
    }

    private void RemoveRow(ref TState state, WindowColumn column, int row)
    {
        if (column.IsValid(row) && _seen?.Remove(column.Lane(row, _scratch)) != false)
        {
            _spec.Remove!(ref state, LaneCodec.Read<TIn>(column.View, row, in _input));
        }
    }

    private void Write(int row, TState state)
    {
        if (_composite is null)
        {
            Valid[row] = LaneCodec.WriteRaw(Lane(row), _spec.Finish(state), in _result);
            return;
        }

        // The records column is appended to, so it is only right if rows arrive in order; the operator
        // computes its partitions front to back and each one's rows in order, and this says so.
        if (row != _written)
        {
            throw new InvalidOperationException(
                $"a composite-valued window aggregate computed row {row} after {_written} rows; its "
                + "frames are written in row order.");
        }

        _composite.Emit(_records!, _spec.Finish(state));
        _written++;
    }
}

/// <summary>Builds the frame evaluator for one registered aggregate, types known statically.</summary>
internal sealed class WindowUserAggregateFactory : IHostAggregateVisitor<WindowCallEvaluator>
{
    private readonly ChalkType _inputType;
    private readonly ChalkType _resultType;
    private readonly string _name;
    private readonly int _valueColumn;
    private readonly bool _distinct;

    public WindowUserAggregateFactory(
        ChalkType inputType, ChalkType resultType, string name, int valueColumn, bool distinct)
    {
        _inputType = inputType;
        _resultType = resultType;
        _name = name;
        _valueColumn = valueColumn;
        _distinct = distinct;
    }

    public WindowCallEvaluator Visit<TState, TIn, TOut>(AggregateSpec<TState, TIn, TOut> spec)
        where TState : struct
        where TIn : allows ref struct =>
        new WindowUserAggregateEvaluator<TState, TIn, TOut>(
            _inputType, _resultType, _name, spec, _valueColumn, _distinct);

    public WindowCallEvaluator Visit<TState, TIn, TOut>(ArenaAggregateSpec<TState, TIn, TOut> spec)
        where TState : struct
        where TIn : allows ref struct
        where TOut : allows ref struct =>
        new ArenaWindowUserAggregateEvaluator<TState, TIn, TOut>(
            _inputType, _resultType, _name, spec, _valueColumn, _distinct);
}
