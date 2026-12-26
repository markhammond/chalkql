using Chalk.Catalog;
using Chalk.Execution.Vectors;

namespace Chalk.Execution.Aggregation;

/// <summary>
/// <c>MAX_BY(value, key)</c> and <c>MIN_BY(value, key)</c>: the value beside the greatest key, or the least
/// (F255). A row whose key is NULL is passed over; the value is what its row holds, NULL included.
/// </summary>
/// <remarks>
/// Rows tied on the key are told apart by the value: <c>MAX_BY</c> takes the greatest and <c>MIN_BY</c> the
/// least, a NULL only where every tied value is NULL. So the answer is the group's and never the order its
/// rows were read in, and a view kept by maintenance, both executors and a recompute give the same one.
/// </remarks>
internal readonly struct ExtremumBy(ColumnKind key, ColumnKind value, bool max)
{
    /// <summary>
    /// Compares two pairs whose keys are both valid, for a caller passes over a NULL one: positive where the
    /// first is the better, zero where nothing tells them apart.
    /// </summary>
    public int Compare(
        ReadOnlySpan<byte> key1, ReadOnlySpan<byte> value1, bool valid1,
        ReadOnlySpan<byte> key2, ReadOnlySpan<byte> value2, bool valid2)
    {
        var compared = LaneComparer.Compare(key, key1, key2);
        if (compared == 0)
        {
            if (!valid1 || !valid2)
            {
                return valid1.CompareTo(valid2);
            }

            compared = LaneComparer.Compare(value, value1, value2);
        }

        return max ? compared : -compared;
    }
}

/// <summary>Orders packed pairs, the best last.</summary>
internal sealed class LanePairOrder(ExtremumBy order) : IComparer<byte[]>
{
    public int Compare(byte[]? x, byte[]? y) =>
        order.Compare(LanePair.Key(x), LanePair.Value(x), LanePair.IsValid(x), LanePair.Key(y), LanePair.Value(y), LanePair.IsValid(y));
}

/// <summary>A key and a value in one run of bytes: the key's length, the key, whether the value is there, the value.</summary>
internal static class LanePair
{
    public static int Length(int key, int value) => sizeof(int) + key + 1 + value;

    public static void Write(Span<byte> into, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool valid)
    {
        BitConverter.TryWriteBytes(into, key.Length);
        key.CopyTo(into[sizeof(int)..]);
        into[sizeof(int) + key.Length] = valid ? (byte)1 : (byte)0;
        value.CopyTo(into[(sizeof(int) + key.Length + 1)..]);
    }

    public static ReadOnlySpan<byte> Key(ReadOnlySpan<byte> pair) => pair.Slice(sizeof(int), BitConverter.ToInt32(pair));

    public static bool IsValid(ReadOnlySpan<byte> pair) => pair[sizeof(int) + BitConverter.ToInt32(pair)] != 0;

    public static ReadOnlySpan<byte> Value(ReadOnlySpan<byte> pair) => pair[(sizeof(int) + BitConverter.ToInt32(pair) + 1)..];
}

/// <summary>A group's best pair so far, for every group (F255).</summary>
internal sealed class ExtremumByAccumulator : MeasureAccumulator
{
    private readonly ExtremumBy _order;
    private readonly bool _fixedWidth;
    private readonly int _slot;
    private byte[] _pairs = [];
    private int[] _starts = [];
    private int[] _lengths = [];
    private bool[] _seen = [];
    private int _used;

    public ExtremumByAccumulator(ChalkType resultType, ChalkType keyType, bool max)
        : base(resultType)
    {
        var keyKind = ColumnKinds.Of(keyType);
        _order = new ExtremumBy(keyKind, ResultKind, max);

        // Two fixed-width lanes make a pair of one length, which a better pair overwrites. Any other
        // pair is appended, as MIN and MAX append a string.
        _fixedWidth = !ColumnKinds.IsVariableLength(keyKind) && !ColumnKinds.IsVariableLength(ResultKind);
        _slot = _fixedWidth ? LanePair.Length(ColumnKinds.Width(keyKind), ResultWidth) : 0;
    }

    public override bool NeedsOrderKey => true;

    public override void EnsureCapacity(int groups)
    {
        if (_seen.Length >= groups)
        {
            return;
        }

        _seen = Grow(_seen, groups);
        var size = _seen.Length;
        if (!_fixedWidth)
        {
            _starts = Grow(_starts, size);
            _lengths = Grow(_lengths, size);
        }
        else if (_pairs.Length < size * _slot)
        {
            _pairs = Grow(_pairs, size * _slot);
        }
    }

    protected override void ReleaseCore()
    {
        Give(ref _seen);
        Give(ref _starts);
        Give(ref _lengths);
        Give(ref _pairs);
        _used = 0;
    }

    public override void Add(int group, ReadOnlySpan<byte> lane, bool valid) =>
        throw new InvalidOperationException("MAX_BY and MIN_BY read a key beside each value.");

    public override void AddOrdered(
        int group, ReadOnlySpan<byte> lane, bool valid, ReadOnlySpan<byte> key, bool keyValid)
    {
        if (!keyValid)
        {
            return;
        }

        if (_seen[group])
        {
            var held = Held(group);
            if (_order.Compare(key, lane, valid, LanePair.Key(held), LanePair.Value(held), LanePair.IsValid(held)) <= 0)
            {
                return;
            }
        }

        _seen[group] = true;
        Span<byte> nothing = stackalloc byte[_fixedWidth ? ResultWidth : 0];
        LanePair.Write(Place(group, key.Length, valid ? lane.Length : nothing.Length), key, valid ? lane : nothing, valid);
    }

    public override void Emit(ColumnCopier copier, int group)
    {
        if (!_seen[group] || !LanePair.IsValid(Held(group)))
        {
            Span<byte> empty = stackalloc byte[ColumnKinds.IsVariableLength(ResultKind) ? 0 : ResultWidth];
            copier.AppendRaw(empty, valid: false);
            return;
        }

        copier.AppendRaw(LanePair.Value(Held(group)), valid: true);
    }

    private ReadOnlySpan<byte> Held(int group) => _fixedWidth
        ? _pairs.AsSpan(group * _slot, _slot)
        : _pairs.AsSpan(_starts[group], _lengths[group]);

    /// <summary>
    /// Room for a group's new pair. A longer or shorter one is appended and the old bytes left behind,
    /// which the number of improvements bounds rather than the number of rows.
    /// </summary>
    private Span<byte> Place(int group, int key, int value)
    {
        if (_fixedWidth)
        {
            return _pairs.AsSpan(group * _slot, _slot);
        }

        var length = LanePair.Length(key, value);
        if (_pairs.Length < _used + length)
        {
            _pairs = Grow(_pairs, _used + length);
        }

        _starts[group] = _used;
        _lengths[group] = length;
        _used += length;
        return _pairs.AsSpan(_starts[group], length);
    }
}
