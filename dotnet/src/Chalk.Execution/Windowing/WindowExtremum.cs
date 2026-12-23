using Chalk.Catalog;
using Chalk.Execution.Aggregation;
using Chalk.Ir;
using Chalk.Sources;

namespace Chalk.Execution.Windowing;

/// <summary>
/// <c>MIN</c> and <c>MAX</c> over a frame, <c>BOOL_AND</c> and <c>BOOL_OR</c>, which are the same two over a
/// boolean, and <c>MAX_BY</c> and <c>MIN_BY</c>, which choose a row by a key and report its value (F255).
///
/// <para>
/// Neither is invertible, so a sliding accumulator cannot remove a row that leaves the frame. Two
/// shapes cover every frame (§4): when the lower bound is UNBOUNDED PRECEDING nothing ever leaves, so
/// a running extremum is enough; otherwise a <b>monotonic deque</b> of candidate rows, each better
/// than everything after it, whose front is the answer. Both bounds only move forward, so the deque
/// is amortised O(1) per row.
/// </para>
/// <para>
/// An <c>EXCLUDE</c> other than NO OTHERS drops the sliding structure and recomputes the frame,
/// which is O(frame) per row and is what §4 says it costs.
/// </para>
/// </summary>
internal sealed class WindowExtremumEvaluator : WindowRowEvaluator
{
    private readonly int _keyColumn;
    private readonly WindowExtremumOrder _order;
    private readonly WindowExtremumTree _tree;
    private int[] _deque = [];
    private ExecutionArena? _arena;

    /// <param name="resultType">The value's type.</param>
    /// <param name="valueColumn">The column reported.</param>
    /// <param name="max">The greatest rather than the least.</param>
    /// <param name="keyColumn">The column a row is chosen by, for <c>MAX_BY</c> and <c>MIN_BY</c>; -1 where it is the value.</param>
    public WindowExtremumEvaluator(ChalkType resultType, int valueColumn, bool max, int keyColumn = -1)
        : base(resultType, valueColumn, defaultValue: null)
    {
        _keyColumn = keyColumn;
        _order = new WindowExtremumOrder(max);
        _tree = new WindowExtremumTree(_order);
    }

    public override void Begin(ExecutionArena arena, int rows)
    {
        base.Begin(arena, rows);
        _deque = arena.Rent<int>(Math.Max(rows, 1));
        _arena = arena;
    }

    public override void Release(ExecutionArena arena)
    {
        _tree.Release(arena);
        arena.Return(_deque);
        _deque = [];
        _arena = null;
        base.Release(arena);
    }

    public override void Compute(WindowRun run, int start, int end)
    {
        _order.Attach(run.Columns[ValueColumn], _keyColumn < 0 ? null : run.Columns[_keyColumn]);
        if (!run.NoExclusion || WindowFrames.ForceSegmentTree)
        {
            // D59: the general frame engine, in place of step 18's O(frame) recomputation.
            ThroughTree(run, start, end);
            return;
        }

        var head = 0;
        var tail = 0;
        var filled = start - 1;

        for (var i = start; i < end; i++)
        {
            var lo = run.FrameLo[i];
            var hi = run.FrameHi[i];
            if (lo > hi)
            {
                Source[i] = NullRow;
                continue;
            }

            if (lo > filled)
            {
                // The frame jumped clear of everything the deque holds.
                head = 0;
                tail = 0;
                filled = lo - 1;
            }

            while (filled < hi)
            {
                filled++;
                if (!_order.IsCandidate(filled))
                {
                    continue;
                }

                // An equal row replaces the one held, which keeps the deque short: which of two equal
                // rows the front names cannot change the value the call reports.
                while (tail > head && _order.Compare(_deque[tail - 1], filled) <= 0)
                {
                    tail--;
                }

                _deque[tail++] = filled;
            }

            while (head < tail && _deque[head] < lo)
            {
                head++;
            }

            Source[i] = head < tail ? _deque[head] : NullRow;
        }
    }

    /// <summary>Every frame answered through the extremum segment tree of D59.</summary>
    private void ThroughTree(WindowRun run, int start, int end)
    {
        var arena = _arena
            ?? throw new InvalidOperationException("the window extremum is not attached to an arena.");
        _tree.Build(arena, start, end);

        for (var i = start; i < end; i++)
        {
            var lo = run.FrameLo[i];
            var hi = run.FrameHi[i];
            _tree.Reset();
            if (hi >= lo)
            {
                switch (run.Exclusion)
                {
                    case FrameExclusion.CurrentRow:
                        _tree.QueryExcluding(lo, hi, i, i);
                        break;
                    case FrameExclusion.Group:
                        _tree.QueryExcluding(lo, hi, run.PeerStart[i], run.PeerEnd[i] - 1);
                        break;
                    case FrameExclusion.Ties:
                        _tree.QueryExcluding(lo, hi, run.PeerStart[i], run.PeerEnd[i] - 1);
                        if (i >= lo && i <= hi)
                        {
                            _tree.Query(i, i);
                        }

                        break;
                    default:
                        _tree.Query(lo, hi);
                        break;
                }
            }

            Source[i] = _tree.Winner < 0 ? NullRow : _tree.Winner;
        }
    }
}

/// <summary>
/// Which of a frame's rows a <c>MIN</c>, <c>MAX</c>, <c>MIN_BY</c> or <c>MAX_BY</c> prefers: by the value, or
/// by the key where there is one and then by the value (F255).
/// </summary>
internal sealed class WindowExtremumOrder(bool max)
{
    private readonly byte[] _key1 = new byte[16];
    private readonly byte[] _key2 = new byte[16];
    private readonly byte[] _value1 = new byte[16];
    private readonly byte[] _value2 = new byte[16];
    private WindowColumn? _value;
    private WindowColumn? _key;
    private ExtremumBy _by;

    /// <summary>Points the order at a run's columns; <paramref name="key"/> is null where the value is its own.</summary>
    public void Attach(WindowColumn value, WindowColumn? key)
    {
        _value = value;
        _key = key;
        if (key is not null)
        {
            _by = new ExtremumBy(key.Kind, value.Kind, max);
        }
    }

    /// <summary>Whether a row can be the answer: one whose key, or value where it has none, is not NULL.</summary>
    public bool IsCandidate(int row) => (_key ?? _value!).IsValid(row);

    /// <summary>Compares two candidates: positive where the first is the better, zero where nothing tells them apart.</summary>
    public int Compare(int left, int right)
    {
        var value = _value!;
        if (_key is not { } key)
        {
            var compared = LaneComparer.Compare(value.Kind, value.Lane(left, _value1), value.Lane(right, _value2));
            return max ? compared : -compared;
        }

        var (valid1, valid2) = (value.IsValid(left), value.IsValid(right));
        return _by.Compare(
            key.Lane(left, _key1),
            valid1 ? value.Lane(left, _value1) : default,
            valid1,
            key.Lane(right, _key2),
            valid2 ? value.Lane(right, _value2) : default,
            valid2);
    }
}
