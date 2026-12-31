using System.Runtime.InteropServices;
using Chalk.Catalog;
using Chalk.Execution.Aggregation;
using Chalk.Execution.Operators;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;
using ArrowSchema = Apache.Arrow.Schema;

namespace Chalk.Execution.Maintenance;

/// <summary>
/// A maintained as-of join (D343, design 68 §2, §5): the left rows by key, each with the right row it
/// matches now; the right rows by key, ordered by time and then by what decides between two of one time.
/// </summary>
/// <remarks>
/// <para>
/// <b>By place.</b> The right input is a table read, or a lookup of one key whose ties are the table's
/// (§19), through filters and projections that read no clock, so its changes are rows appended, in the
/// table's order, or, after the table was rewritten, every row afresh: an append re-matches the left
/// rows of the keys it reached, and a rewrite places every right row again and re-matches every left
/// row. Ties break as the executor's as-of join breaks them: the first of the closest rows in the right
/// input's order.
/// </para>
/// <para>
/// <b>By value</b> (design 100 §15). The right input is anything else in which no two rows share the
/// join's keys and a time: a database's table, another catalog's, a join, an aggregate, or a table
/// whose rows the clock moves in and out. It has no order to break a tie by and needs none. Its changes
/// are rows in and rows out, added up: a row that leaves is found by its time and taken out of its
/// key's run, one that arrives is put in, and the left rows of the keys reached are matched again.
/// Where the data breaks the unique key it declares, the first of the tied rows by their values is the
/// match, whatever order they came in.
/// </para>
/// <para>
/// Either way a left row's output changes only when its match's values do. An as-of seek, which breaks
/// ties by its index, is <see cref="SeekState"/>.
/// </para>
/// </remarks>
internal sealed class AsOfState : IMaintainedState
{
    public AsOfState(
        IReadOnlyList<ChalkType> leftTypes,
        IReadOnlyList<ChalkType> rightTypes,
        IReadOnlyList<ChalkType> outputTypes,
        int[] leftKeys,
        int[] rightKeys,
        int leftTime,
        int rightTime,
        AsOfMatch match,
        bool leftJoin,
        ReadState? rightRead,
        int batchSize)
    {
        LeftWidth = leftTypes.Count;
        RightWidth = rightTypes.Count;
        LeftKeys = new KeyColumns(leftTypes, leftKeys);
        RightKeys = new KeyColumns(rightTypes, rightKeys);
        LeftIdentity = KeyColumns.All(leftTypes);
        RightIdentity = KeyColumns.All(rightTypes);
        LeftTime = leftTime;
        RightTime = rightTime;
        Match = match;
        LeftJoin = leftJoin;
        RightRead = rightRead;
        Times = new TimeOrder(leftTypes[leftTime]);
        Left = new RowStore(leftTypes);
        Right = new RowStore(rightTypes);
        Spare = new RowStore(rightTypes);
        LeftChanges = new ChangeSet(leftTypes);
        Output = new ChangeWriter(outputTypes, batchSize);
        Arrived = new ChangeWriter(rightTypes, batchSize);
        RightChanges = rightRead is null ? new ChangeSet(rightTypes) : null;
    }

    public int LeftWidth { get; }

    public int RightWidth { get; }

    public KeyColumns LeftKeys { get; }

    public KeyColumns RightKeys { get; }

    public KeyColumns LeftIdentity { get; }

    public KeyColumns RightIdentity { get; }

    public int LeftTime { get; }

    public int RightTime { get; }

    public AsOfMatch Match { get; }

    public bool LeftJoin { get; }

    /// <summary>
    /// The read under the right input, which says when the table was rewritten; null where the right rows
    /// are kept by value.
    /// </summary>
    public ReadState? RightRead { get; }

    public TimeOrder Times { get; }

    public RowStore Left { get; }

    public RowStore Right { get; set; }

    /// <summary>The store a rewrite builds the right rows into, then <see cref="Right"/>; empty between rewrites.</summary>
    public RowStore Spare { get; set; }

    public ChangeSet LeftChanges { get; }

    public ChangeWriter Output { get; }

    /// <summary>The right changes of this update, in the order they arrived: never added up, since a rewrite gives every row again and its order is the table's.</summary>
    public ChangeWriter Arrived { get; }

    /// <summary>The right changes of this update, added up, where the right rows are kept by value; or null.</summary>
    public ChangeSet? RightChanges { get; }

    /// <summary>
    /// The runs this update's right changes reached, where they are kept by value: how many rows each held
    /// before, and the first place one was taken out of, or past them all.
    /// </summary>
    public Dictionary<Run, (int Held, int FirstOut)> Moved { get; } = [];

    /// <summary>
    /// The slots of the right rows this update took out, let go only once every left row that matched one
    /// has been matched again.
    /// </summary>
    public List<int> Out { get; } = [];

    /// <summary>Scratch: the rows put into a run, while they are merged into it.</summary>
    public List<(int Slot, long Arrival)> In { get; } = [];

    /// <summary>The keys this update's right rows reached.</summary>
    public HashSet<byte[]> Reached { get; } = new(ByteKeys.Instance);

    public KeyEncoder Encoder { get; } = new();

    /// <summary>The left rows held: how many times, by key, and the right slot each matches, or -1.</summary>
    public long[] LeftCounts { get; set; } = [];

    public int[] LeftMatches { get; set; } = [];

    /// <summary>Each held left row's slot, by its identity.</summary>
    public ByteMap LeftSlots { get; } = new();

    public Buckets LeftBuckets { get; } = new();

    /// <summary>The right rows by key, ordered by time and then by arrival.</summary>
    public Dictionary<byte[], Run> Runs { get; set; } = new(ByteKeys.Instance);

    public Dictionary<byte[], Run> SpareRuns { get; set; } = new(ByteKeys.Instance);

    /// <summary>The arrival number the next right row takes.</summary>
    public long NextArrival { get; set; }

    /// <summary>Every run of <see cref="Runs"/> at its size: its key, itself, and its list of rows (F223).</summary>
    public long RunBytes { get; set; }

    /// <summary>
    /// The left and right rows, the runs and the left rows' buckets, and what an update's changes pass
    /// through, at their size (F223).
    /// </summary>
    public long Bytes =>
        Left.Bytes + Right.Bytes + Spare.Bytes + LeftChanges.Bytes + Output.Bytes + Arrived.Bytes
        + HeapSizes.Array(LeftCounts.Length, sizeof(long)) + HeapSizes.Array(LeftMatches.Length, sizeof(int))
        + LeftSlots.Bytes + LeftBuckets.Bytes
        + HeapSizes.Of(Runs, HeapSizes.ReferenceEntry) + HeapSizes.Of(SpareRuns, HeapSizes.ReferenceEntry) + RunBytes
        + HeapSizes.DictionaryOf(Reached.EnsureCapacity(0), 16)
        + (RightChanges is null
            ? 0
            : RightChanges.Bytes + HeapSizes.Of(Moved, HeapSizes.ReferenceEntry) + HeapSizes.Of(Out, sizeof(int)) + HeapSizes.Of(In, Run.Entry));

    public (long Live, long Slots) Occupancy => (Left.Count + (long)Right.Count, Left.Slots + (long)Right.Slots);

    public void Discard()
    {
        Left.Clear();
        Right.Clear();
        Spare.Clear();
        LeftChanges.Clear();
        Output.Clear();
        LeftSlots.Clear();
        LeftBuckets.Clear();
        Runs.Clear();
        SpareRuns.Clear();
        RunBytes = 0;
        Arrived.Clear();
        RightChanges?.Clear();
        Moved.Clear();
        Out.Clear();
        In.Clear();
        Reached.Clear();
        NextArrival = 0;
    }

    public void Trim()
    {
        LeftChanges.Trim();
        Output.Trim();
        Arrived.Trim();
        RightChanges?.Trim();
        Moved.Clear();
        Moved.TrimExcess();
        Out.Clear();
        Out.TrimExcess();
        In.Clear();
        In.TrimExcess();
        Reached.Clear();
        Reached.TrimExcess();
    }

    /// <summary>
    /// One key's right rows, ordered by time and then by arrival, or by their values where they are kept
    /// so, which then have no arrival.
    /// </summary>
    internal sealed class Run(byte[] key)
    {
        /// <summary>A run's own object, and its list before it holds a row.</summary>
        public const int Empty = 32 + HeapSizes.List;

        /// <summary>A row's place in a run's list: its slot and its arrival.</summary>
        public const int Entry = 16;

        /// <summary>The key, as the dictionary of runs holds it.</summary>
        public byte[] Key { get; } = key;

        public List<(int Slot, long Arrival)> Rows { get; } = [];
    }
}

/// <summary>Orders time lanes as the executor's as-of join does: floating point by value, NaN last.</summary>
internal sealed class TimeOrder
{
    private readonly byte[] _a = new byte[16];
    private readonly byte[] _b = new byte[16];

    public TimeOrder(ChalkType type)
    {
        Kind = Kinds.Of(type, "an as-of join's time");
        Width = ColumnKinds.Width(Kind);
    }

    public ColumnKind Kind { get; }

    public int Width { get; }

    public int Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (Kind is ColumnKind.Float or ColumnKind.Double)
        {
            a[..Width].CopyTo(_a);
            b[..Width].CopyTo(_b);
            return LaneComparer.Compare(
                Kind, LaneAccess.Normalise(Kind, _a.AsSpan(0, Width)), LaneAccess.Normalise(Kind, _b.AsSpan(0, Width)));
        }

        return LaneComparer.Compare(Kind, a[..Width], b[..Width]);
    }
}

internal sealed class AsOfChanges : MaintainedOperator
{
    private readonly AsOfState _state;
    private readonly IBatchOperator _left;
    private readonly IBatchOperator _right;
    private readonly KeyEncoder _first = new();
    private readonly KeyEncoder _second = new();
    private readonly int[] _rightColumns;
    private readonly Comparison<(int Slot, long Arrival)> _byValue;

    /// <summary>How many slots the last rebuild's store reached, to make room for at once the next time.</summary>
    private int _rebuiltSize;

    public AsOfChanges(
        OperatorContext context,
        string path,
        ArrowSchema schema,
        IReadOnlyList<ChalkType> types,
        AsOfState state,
        IBatchOperator left,
        IBatchOperator right)
        : base(context, path, schema, types)
    {
        _state = state;
        _left = left;
        _right = right;
        _rightColumns = [.. Enumerable.Range(0, state.RightWidth)];
        _byValue = CompareByValue;
    }

    protected override async ValueTask DisposeCoreAsync()
    {
        await _left.DisposeAsync().ConfigureAwait(false);
        await _right.DisposeAsync().ConfigureAwait(false);
    }

    protected override async ValueTask<ChangeWriter> ComputeAsync(CancellationToken ct)
    {
        var state = _state;
        await DrainAsync(_left, state.LeftChanges, ct).ConfigureAwait(false);
        if (state.RightChanges is { } changes)
        {
            await DrainAsync(_right, changes, ct).ConfigureAwait(false);
            state.Output.Clear();
            Follow(changes);
            ApplyLeft();
            return state.Output;
        }

        // The right changes in the order they arrived: never added up, since a rewrite gives every row
        // again and its order is the table's.
        var arrived = state.Arrived;
        arrived.Clear();
        await foreach (var batch in _right.ExecuteAsync(ct).ConfigureAwait(false))
        {
            var columns = batch.Columns;
            for (var i = 0; i < batch.Count; i++)
            {
                var row = batch.RowAt(i);
                arrived.Write(columns, row, Weights.Of(batch, row));
            }
        }

        state.Output.Clear();
        if (state.RightRead!.Rewritten)
        {
            Rebuild();
        }
        else
        {
            Append();
        }

        ApplyLeft();
        return state.Output;
    }

    /// <summary>Right rows appended: placed after the rows of their key, and the left rows of each key they reached matched again.</summary>
    private void Append()
    {
        var state = _state;
        var reached = state.Reached;
        var bytes = 0L;
        reached.Clear();
        for (var b = 0; b < state.Arrived.BatchCount; b++)
        {
            var batch = state.Arrived.Batch(b);
            var columns = batch.Columns;
            for (var row = 0; row < batch.RowCount; row++)
            {
                var weight = Weights.Of(batch, row);
                if (weight < 0)
                {
                    throw new InvalidOperationException(
                        "a maintained as-of join's right input took a row out without its table being rewritten.");
                }

                for (var copy = 0; copy < weight; copy++)
                {
                    if (Place(state.Right, state.Runs, columns, row, ref bytes) is { } key)
                    {
                        reached.Add(key);
                    }
                }
            }
        }

        state.RunBytes += bytes;
        foreach (var key in reached)
        {
            if (state.LeftBuckets.Find(key) is { } bucket && state.Runs.TryGetValue(key, out var run))
            {
                foreach (var slot in bucket)
                {
                    Rematch(slot, run, state.Right, state.Right);
                }
            }
        }
    }

    /// <summary>The table rewritten: every right row placed afresh, in its new order, and every left row matched again.</summary>
    private void Rebuild()
    {
        var state = _state;
        var fresh = state.Spare.Slots == 0 && state.Right.Slots > 0
            ? state.Spare = new RowStore(state.Right.Types, Math.Max(state.Right.Count, _rebuiltSize))
            : state.Spare;
        var runs = state.SpareRuns;
        var bytes = 0L;
        fresh.Clear();
        runs.Clear();
        state.NextArrival = 0;
        for (var b = 0; b < state.Arrived.BatchCount; b++)
        {
            var batch = state.Arrived.Batch(b);
            var columns = batch.Columns;
            for (var row = 0; row < batch.RowCount; row++)
            {
                var weight = Weights.Of(batch, row);
                for (var copy = 0; copy < weight; copy++)
                {
                    Place(fresh, runs, columns, row, ref bytes);
                }
            }
        }

        var old = state.Right;
        foreach (var (key, bucket) in state.LeftBuckets.All())
        {
            runs.TryGetValue(key, out var run);
            foreach (var slot in bucket)
            {
                Rematch(slot, run, old, fresh);
            }
        }

        // The old rows go with their store: a rewrite is rare, and a store as large as the table kept
        // empty for the next one would hold its memory against the view's budget meanwhile.
        state.Spare = new RowStore(old.Types);
        _rebuiltSize = fresh.Slots;
        state.Right = fresh;
        state.SpareRuns = state.Runs;
        state.SpareRuns.Clear();
        state.SpareRuns.TrimExcess();
        state.Runs = runs;
        state.RunBytes = bytes;
    }

    /// <summary>
    /// Right rows out and in, kept by value: each taken out of its key's run or put into it, and the left
    /// rows of each key they reached matched again.
    /// </summary>
    private void Follow(ChangeSet changes)
    {
        var state = _state;
        var moved = state.Moved;
        moved.Clear();
        state.Out.Clear();

        // A row out is marked where it stands, and one in is put at its run's end, so that each run is
        // brought in order once, whatever the number of its rows that changed.
        for (var row = 0; row < changes.Count; row++)
        {
            for (var copy = changes.Weight(row); copy < 0; copy++)
            {
                TakeOut(changes, row);
            }
        }

        for (var row = 0; row < changes.Count; row++)
        {
            for (var copy = changes.Weight(row); copy > 0; copy--)
            {
                PutIn(changes, row);
            }
        }

        foreach (var (run, (held, firstOut)) in moved)
        {
            Settle(run, held, firstOut);
            var left = run.Rows.Count > 0 ? run : null;
            if (left is null)
            {
                state.Runs.Remove(run.Key);
                state.RunBytes -= HeapSizes.Array(run.Key.Length, 1) + AsOfState.Run.Empty + HeapSizes.Array(run.Rows.Capacity, AsOfState.Run.Entry);
            }

            if (state.LeftBuckets.Find(run.Key) is { } bucket)
            {
                foreach (var slot in bucket)
                {
                    Rematch(slot, left, state.Right, state.Right);
                }
            }
        }

        // Only now: until each left row had been matched again, its old match was read from its slot.
        foreach (var slot in state.Out)
        {
            state.Right.Remove(slot);
        }

        state.Out.Clear();
        moved.Clear();
    }

    /// <summary>The run of a changed right row's key, or null for a row with a NULL key or time, which is kept nowhere.</summary>
    private AsOfState.Run? RunOf(ChangeSet changes, int row, bool add)
    {
        var state = _state;
        var columns = changes.Columns;
        if (!columns[state.RightTime].IsValid(row) || !state.RightKeys.Encode(state.Encoder, columns, row, normalise: true))
        {
            return null;
        }

        if (!state.Runs.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(state.Encoder.Span, out var run))
        {
            if (!add)
            {
                throw NotHeld();
            }

            var key = state.Encoder.Span.ToArray();
            run = new AsOfState.Run(key);
            state.Runs[key] = run;
            state.RunBytes += HeapSizes.Array(key.Length, 1) + AsOfState.Run.Empty;
        }

        return run;
    }

    /// <summary>
    /// Marks a right row out of its run: the row of its time with its very values, so that where the data
    /// breaks its unique key none goes for another. The run's order still holds, the mark being the slot's
    /// complement.
    /// </summary>
    private void TakeOut(ChangeSet changes, int row)
    {
        var state = _state;
        if (RunOf(changes, row, add: false) is not { } run)
        {
            return;
        }

        ref var moved = ref CollectionsMarshal.GetValueRefOrAddDefault(state.Moved, run, out var reached);
        if (!reached)
        {
            moved = (run.Rows.Count, run.Rows.Count);
        }

        var width = state.Times.Width;
        var time = changes.Columns[state.RightTime].RawLanes(width).Slice(row * width, width);
        var rows = CollectionsMarshal.AsSpan(run.Rows);
        var times = state.Right.Column(state.RightTime);
        var low = 0;
        var high = rows.Length;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (state.Times.Compare(times.Lane(Slot(rows[middle])), time) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        for (var at = low; at < rows.Length && state.Times.Compare(times.Lane(Slot(rows[at])), time) == 0; at++)
        {
            var slot = rows[at].Slot;
            if (slot < 0)
            {
                continue;
            }

            state.RightIdentity.Encode(_first, state.Right, _rightColumns, slot, normalise: false);
            if (_first.Span.SequenceEqual(changes.Identity(row)))
            {
                rows[at].Slot = ~slot;
                state.Out.Add(slot);
                moved.FirstOut = Math.Min(moved.FirstOut, at);
                return;
            }
        }

        throw NotHeld();
    }

    private static InvalidOperationException NotHeld() =>
        new("a maintained as-of join was asked to take out a right row it does not hold.");

    /// <summary>A run's entry's slot, whether or not it is marked out.</summary>
    private static int Slot(in (int Slot, long Arrival) entry) => entry.Slot < 0 ? ~entry.Slot : entry.Slot;

    /// <summary>Keeps a right row, at the end of its key's run until <see cref="Settle"/> puts it in its place.</summary>
    private void PutIn(ChangeSet changes, int row)
    {
        var state = _state;
        if (RunOf(changes, row, add: true) is not { } run)
        {
            return;
        }

        ref var moved = ref CollectionsMarshal.GetValueRefOrAddDefault(state.Moved, run, out var reached);
        if (!reached)
        {
            moved = (run.Rows.Count, run.Rows.Count);
        }

        var capacity = run.Rows.Capacity;
        run.Rows.Add((state.Right.Add(changes.Columns, row), 0));
        state.RunBytes += HeapSizes.Array(run.Rows.Capacity, AsOfState.Run.Entry) - HeapSizes.Array(capacity, AsOfState.Run.Entry);
    }

    /// <summary>
    /// Brings a run in order: closes up over the rows marked out, the first at <paramref name="firstOut"/>,
    /// among the <paramref name="held"/> it had, and merges the rows put in after those into them.
    /// </summary>
    private void Settle(AsOfState.Run run, int held, int firstOut)
    {
        var all = CollectionsMarshal.AsSpan(run.Rows);
        var kept = firstOut;
        for (var at = firstOut; at < held; at++)
        {
            if (all[at].Slot >= 0)
            {
                all[kept++] = all[at];
            }
        }

        var arrived = all[held..];
        for (var at = 1; at < arrived.Length; at++)
        {
            if (CompareByValue(arrived[at - 1], arrived[at]) > 0)
            {
                arrived.Sort(_byValue);
                break;
            }
        }

        var total = kept + arrived.Length;
        if (arrived.Length > 0 && kept > 0 && CompareByValue(all[kept - 1], arrived[0]) > 0)
        {
            // From the last: each goes after the held rows it follows, and those it precedes move up once.
            var scratch = _state.In;
            scratch.Clear();
            scratch.AddRange(arrived);
            var before = kept;
            for (var at = scratch.Count - 1; at >= 0; at--)
            {
                var place = After(all[..before], scratch[at]);
                all[place..before].CopyTo(all[(place + at + 1)..]);
                all[place + at] = scratch[at];
                before = place;
            }
        }
        else if (kept < held)
        {
            arrived.CopyTo(all[kept..]);
        }

        CollectionsMarshal.SetCount(run.Rows, total);
    }

    /// <summary>The first place in <paramref name="rows"/> whose row comes after <paramref name="entry"/>.</summary>
    private int After(ReadOnlySpan<(int Slot, long Arrival)> rows, (int Slot, long Arrival) entry)
    {
        var low = 0;
        var high = rows.Length;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (CompareByValue(rows[middle], entry) <= 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// Orders right rows of one key by time and, where the data gives two of them one time against the key
    /// it declares, by their values.
    /// </summary>
    private int CompareByValue((int Slot, long Arrival) a, (int Slot, long Arrival) b)
    {
        var state = _state;
        var times = state.Right.Column(state.RightTime);
        var order = state.Times.Compare(times.Lane(a.Slot), times.Lane(b.Slot));
        if (order != 0 || a.Slot == b.Slot)
        {
            return order;
        }

        state.RightIdentity.Encode(_first, state.Right, _rightColumns, a.Slot, normalise: false);
        state.RightIdentity.Encode(_second, state.Right, _rightColumns, b.Slot, normalise: false);
        return _first.Span.SequenceCompareTo(_second.Span);
    }

    /// <summary>
    /// Keeps a right row, unless its key or time is NULL, and returns its key; null for a row kept
    /// nowhere. Adds to <paramref name="bytes"/> what the runs grew by.
    /// </summary>
    private byte[]? Place(
        RowStore store, Dictionary<byte[], AsOfState.Run> runs, ReadOnlySpan<ColumnView> columns, int row, ref long bytes)
    {
        var state = _state;
        if (!columns[state.RightTime].IsValid(row) || !state.RightKeys.Encode(state.Encoder, columns, row, normalise: true))
        {
            return null;
        }

        if (!runs.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(state.Encoder.Span, out var run))
        {
            var key = state.Encoder.Span.ToArray();
            run = new AsOfState.Run(key);
            runs[key] = run;
            bytes += HeapSizes.Array(key.Length, 1) + AsOfState.Run.Empty;
        }

        var slot = store.Add(columns[..state.RightWidth], row);
        var arrival = state.NextArrival++;
        var time = store.Column(state.RightTime).Lane(slot);
        var rows = run.Rows;

        // Rows usually arrive in time order, and then their place is the end. Otherwise it is after
        // every row of its time or earlier: the latest arrival of its time.
        var at = rows.Count > 0 && state.Times.Compare(store.Column(state.RightTime).Lane(rows[^1].Slot), time) > 0
            ? Upper(rows, store, time)
            : rows.Count;
        var capacity = rows.Capacity;
        rows.Insert(at, (slot, arrival));
        bytes += HeapSizes.Array(rows.Capacity, AsOfState.Run.Entry) - HeapSizes.Array(capacity, AsOfState.Run.Entry);
        return run.Key;
    }

    /// <summary>The first place in <paramref name="rows"/> whose time is after <paramref name="time"/>.</summary>
    private int Upper(List<(int Slot, long Arrival)> rows, RowStore store, ReadOnlySpan<byte> time)
    {
        var low = 0;
        var high = rows.Count;
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            if (_state.Times.Compare(store.Column(_state.RightTime).Lane(rows[middle].Slot), time) <= 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// The right slot a left time matches in <paramref name="run"/>, or -1: the closest time under the
    /// comparison, and among rows of that time the one the executor's operator takes.
    /// </summary>
    private int Find(AsOfState.Run? run, RowStore store, ReadOnlySpan<byte> time)
    {
        if (run is null || run.Rows.Count == 0)
        {
            return -1;
        }

        var state = _state;
        var rows = run.Rows;
        var strict = state.Match is AsOfMatch.Gt or AsOfMatch.Lt;
        var low = 0;
        var high = rows.Count;
        if (state.Match is AsOfMatch.Ge or AsOfMatch.Gt)
        {
            // The last right row at or before the time (strictly before for >).
            while (low < high)
            {
                var middle = low + ((high - low) >> 1);
                var order = state.Times.Compare(store.Column(state.RightTime).Lane(rows[middle].Slot), time);
                if (order < 0 || (order == 0 && !strict))
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            if (low == 0)
            {
                return -1;
            }

            // Among rows of the closest time, the first.
            var found = low - 1;
            var closest = store.Column(state.RightTime).Lane(rows[found].Slot);
            while (found > 0 && state.Times.Compare(store.Column(state.RightTime).Lane(rows[found - 1].Slot), closest) == 0)
            {
                found--;
            }

            return rows[found].Slot;
        }

        // The first right row at or after the time (strictly after for <).
        while (low < high)
        {
            var middle = low + ((high - low) >> 1);
            var order = state.Times.Compare(store.Column(state.RightTime).Lane(rows[middle].Slot), time);
            if (order < 0 || (order == 0 && strict))
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low == rows.Count ? -1 : rows[low].Slot;
    }

    /// <summary>
    /// Matches a held left row again, and when its match's values move, takes its old output out and
    /// puts its new one in. <paramref name="before"/> holds the old match, <paramref name="after"/> the new.
    /// </summary>
    private void Rematch(int slot, AsOfState.Run? run, RowStore before, RowStore after)
    {
        var state = _state;
        var old = state.LeftMatches[slot];
        var now = Find(run, after, state.Left.Column(state.LeftTime).Lane(slot));
        if (old < 0 && now < 0)
        {
            return;
        }

        if (old >= 0 && now >= 0 && SameRow(before, old, after, now))
        {
            state.LeftMatches[slot] = now;
            return;
        }

        var count = state.LeftCounts[slot];
        WriteHeld(slot, before, old, -count);
        WriteHeld(slot, after, now, count);
        state.LeftMatches[slot] = now;
    }

    /// <summary>Whether two held right rows have the same values, bit for bit.</summary>
    private bool SameRow(RowStore a, int aSlot, RowStore b, int bSlot)
    {
        if (ReferenceEquals(a, b) && aSlot == bSlot)
        {
            return true;
        }

        _state.RightIdentity.Encode(_first, a, _rightColumns, aSlot, normalise: false);
        _state.RightIdentity.Encode(_second, b, _rightColumns, bSlot, normalise: false);
        return _first.Span.SequenceEqual(_second.Span);
    }

    /// <summary>The left changes: a row taken out leaves with the match it had; a row put in is matched now.</summary>
    private void ApplyLeft()
    {
        var state = _state;
        var changes = state.LeftChanges;
        var columns = changes.Columns;
        for (var row = 0; row < changes.Count; row++)
        {
            var weight = changes.Weight(row);
            if (weight == 0)
            {
                continue;
            }

            if (!columns[state.LeftTime].IsValid(row) || !state.LeftKeys.Encode(state.Encoder, columns, row, normalise: true))
            {
                // A NULL key or time matches nothing: a left join pads the row, an inner join drops it.
                if (state.LeftJoin)
                {
                    WriteChange(row, null, -1, weight);
                }

                continue;
            }

            ref var held = ref state.LeftSlots.GetOrAdd(changes.Identity(row), out var added);
            if (!added)
            {
                var slot = held;
                WriteHeld(slot, state.Right, state.LeftMatches[slot], weight);
                state.LeftCounts[slot] += weight;
                if (state.LeftCounts[slot] < 0)
                {
                    throw new InvalidOperationException("a maintained as-of join took out more copies of a row than it held.");
                }

                if (state.LeftCounts[slot] == 0)
                {
                    state.LeftSlots.Remove(changes.Identity(row), out _);
                    state.LeftBuckets.Remove(slot);
                    state.Left.Remove(slot);
                }

                continue;
            }

            if (weight < 0)
            {
                throw new InvalidOperationException("a maintained as-of join was asked to take out a row it does not hold.");
            }

            state.Runs.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(state.Encoder.Span, out var run);
            var time = columns[state.LeftTime].RawLanes(state.Times.Width).Slice(row * state.Times.Width, state.Times.Width);
            var match = Find(run, state.Right, time);
            WriteChange(row, state.Right, match, weight);

            var fresh = state.Left.Add(columns, row);
            held = fresh;
            if (state.LeftCounts.Length < state.Left.Slots)
            {
                var size = Math.Max(state.Left.Slots, Math.Max(16, state.LeftCounts.Length * 2));
                var counts = state.LeftCounts;
                var matches = state.LeftMatches;
                Array.Resize(ref counts, size);
                Array.Resize(ref matches, size);
                state.LeftCounts = counts;
                state.LeftMatches = matches;
            }

            state.LeftCounts[fresh] = weight;
            state.LeftMatches[fresh] = match;
            state.LeftBuckets.Add(state.Encoder.Span, fresh);
        }
    }

    /// <summary>A held left row with its match, or NULLs for a left join's unmatched row; nothing for an inner join's.</summary>
    private void WriteHeld(int slot, RowStore right, int match, long weight)
    {
        var state = _state;
        if (match < 0 && !state.LeftJoin)
        {
            return;
        }

        var into = state.Output;
        into.Begin();
        for (var c = 0; c < state.LeftWidth; c++)
        {
            into.Column(c).Append(state.Left.Column(c), slot);
        }

        WriteRight(into, right, match);
        into.End(weight);
    }

    /// <summary>A row of the left changes with its match, as <see cref="WriteHeld"/> writes a held one.</summary>
    private void WriteChange(int row, RowStore? right, int match, long weight)
    {
        var state = _state;
        if (match < 0 && !state.LeftJoin)
        {
            return;
        }

        var into = state.Output;
        into.Begin();
        var columns = state.LeftChanges.Columns;
        for (var c = 0; c < state.LeftWidth; c++)
        {
            into.Column(c).Append(columns[c], row);
        }

        WriteRight(into, right, match);
        into.End(weight);
    }

    private void WriteRight(ChangeWriter into, RowStore? right, int match)
    {
        var state = _state;
        for (var c = 0; c < state.RightWidth; c++)
        {
            if (match < 0 || right is null)
            {
                into.Column(state.LeftWidth + c).AppendNull();
            }
            else
            {
                into.Column(state.LeftWidth + c).Append(right.Column(c), match);
            }
        }
    }
}
