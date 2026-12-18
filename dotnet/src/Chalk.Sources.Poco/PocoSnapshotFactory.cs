using Chalk.Catalog;
using IndexKind = Chalk.Ir.IndexKind;

namespace Chalk.Sources.Poco;

/// <summary>
/// How one registered table makes a snapshot of itself: the declarations resolved once at
/// <c>Build()</c>, and the per-collection work — indexes, clustered copies, the D17 verification —
/// run again whenever a new collection arrives (D260 §2).
/// </summary>
/// <remarks>
/// <para>
/// Everything here is shape: the compiled column extractors, the index descriptors, the key
/// accessors, whether each index is backed by a declared collation. None of it depends on which rows
/// the table holds, which is exactly why replacing the rows is not a schema change. What depends on
/// the rows is what <see cref="From"/> builds, and it builds it off the execution path — the caller
/// is a refresh, and executions are meanwhile reading the snapshot this one will replace.
/// </para>
/// <para>
/// A host-supplied <see cref="IPocoIndex{T}"/> registered as an instance is carried into every
/// snapshot unchanged, so the structure behind it must not change while any snapshot built over it
/// may still be read. One registered as a factory is made here, once per snapshot, over the
/// collection that snapshot is built from — one at a time, off the execution path — and each
/// product is checked against the declaration the catalog carries (F110): a snapshot then owns its
/// index the way it owns its columns, and a host replaces both by handing a new collection to a
/// refresh.
/// </para>
/// </remarks>
internal sealed class PocoSnapshotFactory<T>
{
    /// <summary>
    /// The permutation scratch is one set of reusable arrays shared by every index of this table, so
    /// two snapshots may not be built at once. Refreshes are serialised by the engine and by the
    /// source; this is the belt to that braces.
    /// </summary>
    private readonly Lock _gate = new();

    /// <summary>
    /// A replacement prepared before its refresh (design 69 §3) builds with scratch of its own, under
    /// a gate of its own, so that the table's refreshes never wait for it.
    /// </summary>
    private readonly Lock _preparing = new();
    private PermutationIndexScratch? _preparingScratch;

    /// <summary>
    /// A host's index factory is called one snapshot at a time, as it was before a replacement could
    /// be prepared beside a refresh.
    /// </summary>
    private readonly Lock _hostGate = new();

    private readonly string _table;
    private readonly PocoRows<T> _registration;
    private readonly PocoColumn<T>[] _columns;
    private readonly IReadOnlyList<CollationDescriptor> _collations;
    private readonly IReadOnlyList<UniqueKeyDescriptor> _uniqueKeys;
    private readonly PocoIndexPlan<T>[] _indexes;
    private readonly PocoHostIndex<T>[] _hostIndexes;
    private readonly PermutationIndexScratch _scratch;
    private readonly bool _verify;

    public PocoSnapshotFactory(
        string table,
        PocoRows<T> registration,
        PocoColumn<T>[] columns,
        IReadOnlyList<CollationDescriptor> collations,
        IReadOnlyList<UniqueKeyDescriptor> uniqueKeys,
        PocoIndexPlan<T>[] indexes,
        PocoHostIndex<T>[] hostIndexes,
        PermutationIndexScratch scratch,
        bool verify,
        PocoRowArrays<T> arrays)
    {
        Arrays = arrays;
        _table = table;
        _registration = registration;
        _columns = columns;
        _collations = collations;
        _uniqueKeys = uniqueKeys;
        _indexes = indexes;
        _hostIndexes = hostIndexes;
        _scratch = scratch;
        _verify = verify;
    }

    /// <summary>Whether this table's rows can be reached by position (§1).</summary>
    public bool RandomAccess => _registration.RandomAccess;

    /// <summary>
    /// Whether <paramref name="index"/> is one this table builds itself, whose rows with equal keys
    /// keep their order in the table; a host's index promises only its key order.
    /// </summary>
    public bool Builds(string index) =>
        _indexes.Any(i => string.Equals(i.Descriptor.Name, index, StringComparison.OrdinalIgnoreCase));

    /// <summary>What the registration reports now — the <c>Func</c>, re-read.</summary>
    public IReadOnlyCollection<T> Registration() => _registration.Read();

    /// <summary>Where the table's row arrays come from and go back to (F245).</summary>
    public PocoRowArrays<T> Arrays { get; }

    /// <summary>A snapshot of whatever the registration reports now.</summary>
    public PocoTableSnapshot<T> FromRegistration() => From(Registration());

    /// <summary>
    /// A snapshot over <paramref name="collection"/>: every index built, every clustered copy
    /// extracted, every declaration verified. The collection is remembered as the host's, so its
    /// release is reported when this snapshot is replaced and the last reader has gone.
    /// </summary>
    public PocoTableSnapshot<T> From(IReadOnlyCollection<T> collection) =>
        Build(collection, collection, RandomAccess ? (IReadOnlyList<T>)collection : null, previous: null);

    /// <summary>
    /// A snapshot of <paramref name="previous"/>'s rows followed by <paramref name="added"/> (§3).
    /// The rows live in an array Chalk owns, so there is no host collection to report released —
    /// the one the previous snapshot held is reported when that snapshot retires, which is exactly
    /// when Chalk stopped reading it.
    /// </summary>
    /// <param name="previous">The snapshot the rows are appended to.</param>
    /// <param name="added">The rows appended.</param>
    /// <param name="unique">
    /// The columns of a unique key the table keeps unique by construction, which is not checked again: a
    /// keyed table's key, whose upserts find their rows by it (D367). Null for none.
    /// </param>
    public PocoTableSnapshot<T> Appended(PocoTableSnapshot<T> previous, IReadOnlyList<T> added, int[]? unique = null)
    {
        var existing = previous.Rows
            ?? throw new InvalidOperationException(
                $"table '{_table}' was registered as a collection that only enumerates, so its rows "
                + "have no positions to append after.");

        var rows = PocoAppendedRows<T>.Extend(existing, previous.RowCount, added, Arrays);
        lock (_gate)
        {
            return Build(rows, hostCollection: null, rows, previous, _scratch, unique);
        }
    }

    /// <summary>
    /// What the catalog states for the index at <paramref name="ordinal"/> of a snapshot this factory
    /// built: a built-in index's own descriptor, and for a host's, the one its registration resolved.
    /// <see cref="PocoHostIndex{T}.Make"/> holds every product to that one — the same shape, and the
    /// interfaces its reversal and lexicographic ranges call for — so it is what the planner may rely
    /// on. For an instance it is the instance's own descriptor with what the instance implements
    /// added, which is how implementing <see cref="ILexicographicPocoIndex{T}"/> declares it (D393).
    /// </summary>
    public IndexDescriptor DescriptorOf(PocoTableSnapshot<T> snapshot, int ordinal) =>
        ordinal < _indexes.Length
            ? snapshot.Indexes[ordinal].Descriptor
            : _hostIndexes[ordinal - _indexes.Length].Descriptor;

    /// <summary>
    /// A keyed table's next snapshot (D367): <paramref name="rows"/>, which <paramref name="change"/>
    /// made from <paramref name="previous"/>'s, built from <paramref name="previous"/> rather than
    /// whole.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An index is extended from the previous one where the change kept it valid: no row deleted, so no
    /// row moved, and no replaced row's values in its key changed. It is built again where the change
    /// did not keep it valid, and a clustered copy, which holds every column, is built again when any
    /// row was replaced.
    /// </para>
    /// <para>
    /// Only what the change touched is checked. The key the table changes by is unique by construction.
    /// A collation is checked on either side of each replaced row and from the first appended row on,
    /// and a deleted row leaves the rest in their order. Another unique key is checked over every row,
    /// as before, when a row was replaced or appended.
    /// </para>
    /// </remarks>
    /// <param name="previous">The snapshot the change was made from.</param>
    /// <param name="rows">The rows it made.</param>
    /// <param name="change">What it changed.</param>
    /// <param name="added">Where each replaced row now stands, in <paramref name="change"/>'s order.</param>
    /// <param name="unique">The columns of the key the table changes by.</param>
    public PocoTableSnapshot<T> Changed(
        PocoTableSnapshot<T> previous, IReadOnlyList<T> rows, PocoKeyedChange<T> change, int[] added, int[] unique)
    {
        var earlier = previous.Rows!;
        lock (_gate)
        {
            var indexes = new IPocoIndex<T>[_indexes.Length + _hostIndexes.Length];
            for (var i = 0; i < _indexes.Length; i++)
            {
                var plan = _indexes[i];
                var keeps = change.Deleted.Length == 0
                    && (change.Replaced.Length == 0
                        || (plan.Descriptor.Kind != IndexKind.Clustered
                            && !Array.Exists(change.Replaced, r => KeyMoved(plan, earlier[r.Position], r.Row))));
                indexes[i] = plan.Build(
                    _table, rows, _columns, _scratch, keeps ? previous.Indexes[i] : null, keeps ? previous.RowCount : 0);
            }

            for (var i = 0; i < _hostIndexes.Length; i++)
            {
                lock (_hostGate)
                {
                    indexes[_indexes.Length + i] = _hostIndexes[i].Make(_table, rows);
                }
            }

            if (_verify)
            {
                VerifyChanged(rows, change, added, previous.RowCount - change.Deleted.Length, unique);
            }

            return new PocoTableSnapshot<T>(rows, rows, indexes, hostCollection: null);
        }
    }

    /// <summary>Whether a replaced row's values in <paramref name="plan"/>'s key differ from the row it replaced.</summary>
    private static bool KeyMoved(PocoIndexPlan<T> plan, T before, T after) =>
        !PocoChanges<T>.KeyComparer.Equals(
            Array.ConvertAll(plan.Accessors, read => read(before)),
            Array.ConvertAll(plan.Accessors, read => read(after)));

    /// <summary>The checks of D17, on what a keyed refresh touched (D367).</summary>
    private void VerifyChanged(IReadOnlyList<T> rows, PocoKeyedChange<T> change, int[] added, int kept, int[] unique)
    {
        foreach (var collation in _collations)
        {
            var keys = collation.Keys
                .Select(k => (_columns[k.Column].Name, k.Direction, _columns[k.Column].Statistics))
                .ToArray();
            foreach (var at in added)
            {
                PocoVerification.VerifyCollation(_table, rows, keys, from: at, to: at + 2);
            }

            if (change.Appended.Length > 0)
            {
                PocoVerification.VerifyCollation(_table, rows, keys, from: Math.Max(1, kept));
            }
        }

        if (change.Replaced.Length > 0 || change.Appended.Length > 0)
        {
            VerifyUniqueKeys(rows, change.Appended.Length > 0 ? kept : rows.Count, unique, added);
        }
    }

    /// <summary>
    /// Each declared unique key but the one <paramref name="unique"/> names, checked as cheaply as what
    /// the table declares besides allows (F235): the rows from <paramref name="from"/> on, and the rows
    /// at <paramref name="around"/>, are what is new.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A unique index on the key's columns checks its rows as it is built or extended, an append's
    /// against their neighbours in its order, so the key needs no check of its own. A collation whose
    /// first keys are the key's columns puts equal keys side by side, so only the new rows are compared,
    /// each with the row before it and the one after. A key with neither is checked over every row, as
    /// before: knowing the keys already held would take a structure the table does not otherwise keep,
    /// and declaring a unique index on the key is the way to have one.
    /// </para>
    /// </remarks>
    private void VerifyUniqueKeys(IReadOnlyList<T> rows, int from, int[]? unique, int[]? around = null)
    {
        for (var k = 0; k < _uniqueKeys.Count; k++)
        {
            var key = _uniqueKeys[k];
            if (unique is not null && key.Columns.Order().SequenceEqual(unique.Order()))
            {
                continue;
            }

            switch (Backing(k))
            {
                case UniqueBacking.Index:
                    break;
                case UniqueBacking.Order:
                    var keys = key.Columns
                        .Select(c => (_columns[c].Name, _columns[c].Statistics, _columns[c].LogicalAccessor))
                        .ToArray();
                    foreach (var at in around ?? [])
                    {
                        PocoVerification.VerifyUniqueInOrder(_table, rows, keys, from: at, to: at + 2);
                    }

                    PocoVerification.VerifyUniqueInOrder(_table, rows, keys, from: Math.Max(1, from));
                    break;
                default:
                    PocoVerification.VerifyUniqueKey(
                        _table,
                        rows,
                        key.Columns.Select(c => _columns[c].Name).ToArray(),
                        key.Columns.Select(c => _columns[c].LogicalAccessor).ToArray());
                    break;
            }
        }
    }

    /// <summary>What vouches for a declared unique key besides a check of every row (F235).</summary>
    private enum UniqueBacking
    {
        /// <summary>Nothing: the key is checked over every row.</summary>
        None,

        /// <summary>A unique built-in index on the key's columns, which checks its own rows.</summary>
        Index,

        /// <summary>A collation whose first keys are the key's columns, which puts equal keys side by side.</summary>
        Order,
    }

    private UniqueBacking[]? _backings;

    /// <summary>What vouches for the unique key at <paramref name="key"/>, found once: the declarations are shape.</summary>
    private UniqueBacking Backing(int key)
    {
        _backings ??= [.. _uniqueKeys.Select(Find)];
        return _backings[key];

        UniqueBacking Find(UniqueKeyDescriptor declared)
        {
            int[] columns = [.. declared.Columns.Order()];
            if (_indexes.Any(i => i.Descriptor is { Unique: true, Kind: not IndexKind.Clustered }
                && i.Descriptor.Columns.Order().SequenceEqual(columns)))
            {
                return UniqueBacking.Index;
            }

            return _collations.Any(c => c.Keys.Count >= columns.Length
                && c.Keys.Take(columns.Length).Select(k => k.Column).Order().SequenceEqual(columns))
                ? UniqueBacking.Order
                : UniqueBacking.None;
        }
    }

    /// <summary>
    /// A replacement prepared before its refresh (design 69 §3): a snapshot over a copy of
    /// <paramref name="rows"/> in an array the table rents, built beside the table's refreshes rather
    /// than after them. The host's list is not held afterwards and is never reported released, as an
    /// append's rows are not.
    /// </summary>
    public PocoTableSnapshot<T> Prepared(IReadOnlyList<T> rows) => Prepared(PocoAppendedRows<T>.Own(rows, Arrays));

    /// <summary>
    /// The same over the first <paramref name="count"/> rows of an array the host handed over, without a
    /// copy (F245). The array goes back to the host, or its pool, once no snapshot reads it.
    /// </summary>
    public PocoTableSnapshot<T> Prepared(T[] array, int count) => Prepared(PocoAppendedRows<T>.Adopt(array, count, Arrays));

    private PocoTableSnapshot<T> Prepared(PocoAppendedRows<T> owned)
    {
        try
        {
            lock (_preparing)
            {
                _preparingScratch ??= new PermutationIndexScratch();
                return Build(owned, hostCollection: null, RandomAccess ? owned : null, previous: null, _preparingScratch);
            }
        }
        catch
        {
            // Nothing will read rows a refused replacement holds. A rented array goes back to the pool
            // now; an array the host handed over is simply the host's again, with nothing reported.
            if (!owned.HostArray)
            {
                owned.LetGo();
            }

            throw;
        }
    }

    private PocoTableSnapshot<T> Build(
        IReadOnlyCollection<T> values,
        object? hostCollection,
        IReadOnlyList<T>? rows,
        PocoTableSnapshot<T>? previous)
    {
        lock (_gate)
        {
            return Build(values, hostCollection, rows, previous, _scratch);
        }
    }

    private PocoTableSnapshot<T> Build(
        IReadOnlyCollection<T> values,
        object? hostCollection,
        IReadOnlyList<T>? rows,
        PocoTableSnapshot<T>? previous,
        PermutationIndexScratch scratch,
        int[]? unique = null)
    {
        // A collection that only enumerates has no positions, so it declares no collation and no
        // built-in index (§1); the one materialisation here is for verification, and it is dropped
        // as soon as the snapshot is built.
        var indexed = rows ?? [.. values];

        var appendedFrom = previous?.RowCount ?? 0;
        var indexes = new IPocoIndex<T>[_indexes.Length + _hostIndexes.Length];
        for (var i = 0; i < _indexes.Length; i++)
        {
            indexes[i] = _indexes[i].Build(
                _table, indexed, _columns, scratch, previous?.Indexes[i], appendedFrom);
        }

        for (var i = 0; i < _hostIndexes.Length; i++)
        {
            lock (_hostGate)
            {
                indexes[_indexes.Length + i] = _hostIndexes[i].Make(_table, values);
            }
        }

        if (_verify)
        {
            Verify(indexed, appendedFrom, unique);
        }

        return new PocoTableSnapshot<T>(values, rows, indexes, hostCollection);
    }

    /// <summary>
    /// D17, on every snapshot rather than only on the first: a collation or a unique key that the
    /// new rows do not keep is a silent wrong-answer bug of exactly the kind one linear pass at
    /// registration was cheap insurance against, and a replacement is a registration.
    /// </summary>
    private void Verify(IReadOnlyList<T> rows, int appendedFrom, int[]? unique)
    {
        // An append only has to be checked where it joins: the rows before it were checked when they
        // arrived, and a collation is a statement about consecutive rows, so the first appended row
        // and everything after it is the whole of what is new (§3).
        foreach (var collation in _collations)
        {
            PocoVerification.VerifyCollation(
                _table,
                rows,
                collation.Keys
                    .Select(k => (_columns[k.Column].Name, k.Direction, _columns[k.Column].Statistics))
                    .ToArray(),
                Math.Max(1, appendedFrom));
        }

        VerifyUniqueKeys(rows, appendedFrom, unique);
    }
}

/// <summary>
/// One declared built-in index, resolved: the descriptor the catalog publishes, the compiled key
/// accessors, and whether a declared collation already puts the rows in its order. Building it over
/// a collection is all that is left to do, which is what a refresh does again.
/// </summary>
internal sealed class PocoIndexPlan<T>
{
    public required IndexDescriptor Descriptor { get; init; }

    public required Func<T, object?>[] Accessors { get; init; }

    public required bool CollationBacked { get; init; }

    public required string[] KeyColumnNames { get; init; }

    public IPocoIndex<T> Build(
        string table,
        IReadOnlyList<T> rows,
        PocoColumn<T>[] columns,
        PermutationIndexScratch scratch,
        IPocoIndex<T>? previous,
        int appendedFrom) =>
        Descriptor.Kind == IndexKind.Clustered
            ? new ClusteredIndex<T>(
                Descriptor, rows, Accessors, CollationBacked, table, KeyColumnNames, scratch, columns,
                previous as ClusteredIndex<T>, appendedFrom)
            : new PermutationIndex<T>(
                Descriptor, rows, Accessors, CollationBacked, table, KeyColumnNames, scratch,
                previous as PermutationIndex<T>, appendedFrom, KeyColumns(columns));

    private PocoColumn<T>[]? _keyColumns;

    /// <summary>The key columns, so that the index reads their values unboxed (design 69 §5).</summary>
    public PocoColumn<T>[] KeyColumns(PocoColumn<T>[] columns) =>
        _keyColumns ??= [.. Descriptor.Columns.Select(c => columns[c])];
}

/// <summary>
/// One host-registered index: the descriptor the catalog publishes, and how each snapshot gets its
/// instance — the registered object for <c>Index(IPocoIndex&lt;T&gt;)</c>, a fresh one over the
/// snapshot's own rows for <c>Index(IndexDescriptor, Func)</c> (F110).
/// </summary>
internal sealed class PocoHostIndex<T>
{
    private readonly Func<IReadOnlyCollection<T>, IPocoIndex<T>> _make;

    public PocoHostIndex(IndexDescriptor descriptor, Func<IReadOnlyCollection<T>, IPocoIndex<T>> make)
    {
        Descriptor = descriptor;
        _make = make;
    }

    public IndexDescriptor Descriptor { get; }

    /// <summary>
    /// The index for a snapshot over <paramref name="rows"/>. A product whose declaration differs
    /// from the registration's is refused: the catalog has already told the planner what this index
    /// is, and a plan built on that must not meet a different one at execution.
    /// </summary>
    public IPocoIndex<T> Make(string table, IReadOnlyCollection<T> rows)
    {
        var index = _make(rows)
            ?? throw new CatalogVerificationException(
                table, $"index '{Descriptor.Name}'", 0, "the index factory returned null.");
        if (!SameDeclaration(Descriptor, index.Descriptor))
        {
            throw new CatalogVerificationException(
                table,
                $"index '{Descriptor.Name}'",
                0,
                $"the index factory returned an index declared as '{index.Descriptor.Name}' "
                + $"({Shape(index.Descriptor)}) where the registration declared {Shape(Descriptor)}; "
                + "a snapshot's index must be what the catalog says it is.");
        }

        // D283: the catalog has told the planner which ranges this index can be read backwards, and
        // a plan may already have chosen a reversed lookup on the strength of it. A product that
        // cannot serve one is refused here rather than at the first query that asks.
        if (Descriptor.Reversal != Chalk.Ir.IndexReversal.Unspecified
            && (index is not IReversiblePocoIndex<T> reversible
                || reversible.Reversal != Descriptor.Reversal))
        {
            throw new CatalogVerificationException(
                table,
                $"index '{Descriptor.Name}'",
                0,
                $"the registration declared reversal {Descriptor.Reversal}, but the index the "
                + "factory returned "
                + (index is IReversiblePocoIndex<T> other
                    ? $"declares {other.Reversal}."
                    : "cannot be read backwards at all.")
                + " A plan may already have been made on the strength of the declaration.");
        }

        // D393: likewise a lexicographic range, which only an index that can be searched from a
        // whole key on each side may be sent.
        if (Descriptor.LexicographicRanges && index is not ILexicographicPocoIndex<T>)
        {
            throw new CatalogVerificationException(
                table,
                $"index '{Descriptor.Name}'",
                0,
                "the registration declared lexicographic ranges, but the index the factory returned "
                + "does not implement ILexicographicPocoIndex. A plan may already have been made on "
                + "the strength of the declaration.");
        }

        return index;
    }

    private static string Shape(IndexDescriptor d) =>
        $"{d.Kind}, columns [{string.Join(",", d.Columns)}], unique {d.Unique}";

    private static bool SameDeclaration(IndexDescriptor a, IndexDescriptor b) =>
        a.Name == b.Name
        && a.Kind == b.Kind
        && a.Unique == b.Unique
        && a.Columns.SequenceEqual(b.Columns)
        && a.Directions.SequenceEqual(b.Directions)
        && a.Covering.SequenceEqual(b.Covering);
}
