using System.Buffers;
using System.Diagnostics;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Entitlements;
using Array = System.Array;
using ArrowSchema = Apache.Arrow.Schema;
using RowCountKind = Chalk.Ir.RowCountKind;
using SourceKind = Chalk.Ir.SourceKind;

namespace Chalk.Sources.Poco;

/// <summary>
/// An in-process source over <see cref="IReadOnlyList{T}"/> and <see cref="IReadOnlyCollection{T}"/>
/// collections of POCOs, built by <see cref="PocoSourceBuilder"/>. Registering a list makes it a
/// first-class SQL table with a real row count, real unique keys, real collations and — from M2 —
/// real indexes and statistics, which is the whole point of Chalk (rev 3 §6).
/// </summary>
public sealed class PocoSource
    : ISourceRuntime, IColumnarBatchSource, IRefreshableSource, IPinnableSource, IPreparableSource,
        IDeferredStatisticsSource, ITrackedSource, IColumnarSeekSource
{
    private readonly PocoTableRuntime[] _tables;
    private readonly string _zone;
    private readonly FunctionDescriptor[] _functions;

    /// <summary>One refresh of this source at a time; snapshots are built one table after another.</summary>
    private readonly Lock _refreshing = new();

    /// <summary>The handles this source's tables are named by, made once per name (D271 (h)).</summary>
    private readonly Dictionary<string, PocoTableBinding> _bindings;

    private SourceRuntimeMixin _runtime;

    internal PocoSource(
        SourceSharing sharing, string sourceId, string schemaName, PocoTableRuntime[] tables, FunctionDescriptor[] functions)
        : this(sharing, sourceId, schemaName, tables, functions, bindings: null)
    {
    }

    /// <summary>
    /// The same, with the handles the builder yielded (D271 (h)), bound to this source now that there
    /// is one. A binding is made at <c>AddTable</c>, when no source exists; this is where it acquires
    /// the runtime it names.
    /// </summary>
    internal PocoSource(
        SourceSharing sharing,
        string sourceId,
        string schemaName,
        PocoTableRuntime[] tables,
        FunctionDescriptor[] functions,
        IReadOnlyDictionary<string, PocoTableBinding>? bindings,
        string zone = "")
    {
        _zone = zone;
        _runtime = new(sharing);
        SourceId = sourceId;
        SchemaName = schemaName;
        _tables = tables;
        _functions = functions;
        _bindings = bindings is null
            ? new Dictionary<string, PocoTableBinding>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, PocoTableBinding>(bindings, StringComparer.OrdinalIgnoreCase);

        foreach (var binding in _bindings.Values)
        {
            binding.Bind(this);
        }

        foreach (var table in tables)
        {
            table.Released = Report;
        }
    }

    public bool TryClaimEngine(object identity, out SourceSharing mode) => _runtime.TryClaimEngine(identity, out mode);

    public void ReleaseEngine(object identity) => _runtime.ReleaseEngine(identity);

    /// <summary>
    /// The handle for one of this source's tables (D271 (h)), for a host that did not take it at
    /// registration. The row type must be the one the table was registered over; a mismatch is
    /// refused here, naming both, rather than at the refresh that would have used it.
    /// </summary>
    public PocoTable<T> Table<T>(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var declared = Require(name);
        if (declared.RowType != typeof(T))
        {
            throw new ArgumentException(
                $"table '{declared.Name}' on source '{SourceId}' was registered over "
                + $"{declared.RowType.Name}, and a handle over {typeof(T).Name} was asked for.",
                nameof(T));
        }

        // Under the dictionary's own lock, as `AdoSource.Table` is: a host may ask two threads for
        // handles to two tables of one source before anything has refreshed, and an unguarded
        // Dictionary written from two threads at once is a corrupt bucket chain rather than a lost
        // entry. One handle per name is also what D271 (h) promises, and two racing readers must not
        // each make their own (F94).
        lock (_bindings)
        {
            if (!_bindings.TryGetValue(declared.Name, out var binding))
            {
                binding = new PocoTableBinding
                {
                    SourceId = SourceId,
                    Schema = SchemaName,
                    Table = declared.Name,
                    RowType = declared.RowType,
                };
                binding.Bind(this);
                _bindings[declared.Name] = binding;
            }

            return new PocoTable<T>(binding);
        }
    }

    /// <inheritdoc />
    public string SourceId { get; }

    /// <summary>
    /// A snapshot that has been replaced and whose last reader has gone: the table it belonged to
    /// and the collection the host handed over for it (D260 §1). A host that recycles buffers learns
    /// here when it may — until this is raised, an execution may still be reading those rows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Raised once per replaced snapshot and never for the current one: at the swap when no
    /// execution holds the old snapshot, and when the last one finishes otherwise. It is therefore
    /// raised on whichever thread got there — the refreshing one, or the one disposing a scan — and
    /// a handler that throws fails that operation, so a handler does the least it can and returns.
    /// </para>
    /// <para>
    /// A snapshot an <c>Append</c> built over arrays of Chalk's own reports nothing, because the
    /// host gave it nothing to have back.
    /// </para>
    /// </remarks>
    public event Action<PocoSnapshotRelease>? SnapshotReleased;

    /// <summary>
    /// Re-reads every <c>Func</c> registration, builds the new snapshots off the execution path —
    /// extraction, permutations, clustered copies, statistics, the D17 verification — and swaps each
    /// table's reference to the one it built (D260 §2).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A table whose registration reports the collection it is already serving keeps its snapshot
    /// and costs nothing, which is what a table registered with a plain list always does.
    /// </para>
    /// <para>
    /// A build that fails — a replacement that breaks a declared collation, say — leaves every table
    /// on the snapshot it was serving, because nothing is swapped until it is built. The tables
    /// before it in the source have already swapped, though: one source's refresh is not itself a
    /// transaction, and <c>ChalkEngine.RefreshAsync(plan)</c> is what makes several tables one.
    /// </para>
    /// </remarks>
    public ValueTask RefreshAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        lock (_refreshing)
        {
            foreach (var table in _tables)
            {
                ct.ThrowIfCancellationRequested();
                table.Refresh();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Re-reads one table's registration (D271 (f)): the <c>Func</c> it was declared with, and the
    /// snapshot — rows, indexes and statistics — built from what it returns. Discovers nothing: a
    /// POCO source's tables are its registrations, and those are fixed at <c>Build()</c>.
    /// </summary>
    public ValueTask RefreshTableAsync(string table, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ct.ThrowIfCancellationRequested();

        lock (_refreshing)
        {
            Require(table).Refresh();
        }

        return ValueTask.CompletedTask;
    }

    private void Report(string table, object collection) =>
        SnapshotReleased?.Invoke(new PocoSnapshotRelease { Table = table, Collection = collection });

    /// <inheritdoc />
    /// <remarks>Looked up by a loop rather than <see cref="Require"/>, whose lambda would allocate on every execution.</remarks>
    object? IPinnableSource.Pin(string table)
    {
        foreach (var runtime in _tables)
        {
            if (string.Equals(runtime.Name, table, StringComparison.OrdinalIgnoreCase))
            {
                return runtime.Pin();
            }
        }

        return null;
    }

    /// <inheritdoc />
    void IPinnableSource.Unpin(string table, object pinned)
    {
        foreach (var runtime in _tables)
        {
            if (string.Equals(runtime.Name, table, StringComparison.OrdinalIgnoreCase))
            {
                runtime.Unpin(pinned);
                return;
            }
        }
    }

    /// <inheritdoc />
    long ITrackedSource.AppendedFrom(string table, object earlier, object later) =>
        Require(table).AppendedFrom(earlier, later);

    /// <inheritdoc />
    object ITrackedSource.Retain(string table, object pinned) => Require(table).Retain(pinned);

    /// <inheritdoc />
    IColumnarScan ITrackedSource.ScanFrom(
        string table, object pinned, long from, ScanRequest request, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        RequireBatchSize(request.BatchSize);
        return Require(table).ScanFrom(SourceId, pinned, from, request, context);
    }

    /// <inheritdoc />
    TableDiff? ITrackedSource.DiffFrom(string table, object earlier, object later) =>
        Require(table).DiffFrom(earlier, later);

    /// <inheritdoc />
    IColumnarScan ITrackedSource.ScanAt(
        string table, object pinned, int[] positions, ScanRequest request, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        RequireBatchSize(request.BatchSize);
        return Require(table).ScanAt(SourceId, pinned, positions, request, context);
    }

    /// <inheritdoc />
    bool ITrackedSource.OrdersTiesByPlace(string table, string index) =>
        Require(table).OrdersTiesByPlace(index);

    /// <inheritdoc />
    /// <remarks>
    /// One refresh says once what each table becomes. A table takes rows given whole, appended or
    /// prepared before the refresh (design 69 §3), or upserts and deletes by key, and beside any of
    /// them an advance of its frontier (D339); a table named any other way twice is refused.
    /// </remarks>
    public void ValidateRefresh(IReadOnlyList<SourceRefreshEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var named = new Dictionary<string, List<SourceRefreshKind>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var table = Require(entry.Table);

            if (!named.TryGetValue(table.Name, out var kinds))
            {
                kinds = [];
                named[table.Name] = kinds;
            }

            if (!Combines(kinds, entry.Kind))
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    SourceId,
                    entry.Table,
                    "a refresh names this table twice. One transaction says what a table becomes "
                    + "once: its rows given whole, appended or prepared before the refresh, or upserts "
                    + "and deletes by key, and beside any of them one advance of its frontier. Put the "
                    + "rows together and say it once.");
            }

            kinds.Add(entry.Kind);

            if (entry.Kind != SourceRefreshKind.Advance && entry.RowType != table.RowType)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    SourceId,
                    entry.Table,
                    $"the rows are {entry.RowType.Name}, but this table was built over "
                    + $"{table.RowType.Name}. A refresh replaces a table's rows, not its shape.");
            }

            table.ValidateRefresh(SourceId, entry);
        }
    }

    /// <summary>Whether a table already named for <paramref name="kinds"/> may also take <paramref name="next"/>.</summary>
    private static bool Combines(List<SourceRefreshKind> kinds, SourceRefreshKind next)
    {
        if (kinds.Contains(next))
        {
            return false;
        }

        return next switch
        {
            SourceRefreshKind.Advance => true,
            SourceRefreshKind.Upsert => kinds.TrueForAll(k => k is SourceRefreshKind.Delete or SourceRefreshKind.Advance),
            SourceRefreshKind.Delete => kinds.TrueForAll(k => k is SourceRefreshKind.Upsert or SourceRefreshKind.Advance),
            _ => kinds.TrueForAll(k => k is SourceRefreshKind.Advance),
        };
    }

    /// <inheritdoc />
    public ValueTask<ISourceRefreshCommit> PrepareRefreshAsync(
        IReadOnlyList<SourceRefreshEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ValidateRefresh(entries);

        // Each table's entries together, in the order the tables were first named.
        var tables = new List<(PocoTableRuntime Table, List<SourceRefreshEntry> Entries)>();
        foreach (var entry in entries)
        {
            var table = Require(entry.Table);
            var found = tables.FindIndex(t => ReferenceEquals(t.Table, table));
            if (found < 0)
            {
                tables.Add((table, [entry]));
            }
            else
            {
                tables[found].Entries.Add(entry);
            }
        }

        var prepared = new IPocoTableCommit[tables.Count];
        lock (_refreshing)
        {
            for (var i = 0; i < tables.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                prepared[i] = tables[i].Table.PrepareRefresh(SourceId, tables[i].Entries);
            }
        }

        return ValueTask.FromResult<ISourceRefreshCommit>(new PreparedRefresh(prepared));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Takes neither this source's refresh lock nor the engine's: the build runs beside the table's
    /// refreshes, and its commit is what checks that the table was not replaced meanwhile.
    /// </remarks>
    ValueTask<IPreparedReplacement> IPreparableSource.PrepareReplaceAsync(
        string table, Type rowType, object rows, int through, int? owned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ct.ThrowIfCancellationRequested();

        var runtime = Require(table);
        if (rowType != runtime.RowType)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                SourceId,
                table,
                $"the rows are {rowType.Name}, but this table was built over {runtime.RowType.Name}. "
                + "A replacement replaces a table's rows, not its shape.");
        }

        return ValueTask.FromResult(runtime.PrepareReplacement(SourceId, rows, through, owned));
    }

    /// <inheritdoc />
    IReadOnlyList<DeferredStatistics> IDeferredStatisticsSource.ComputeDeferredStatistics(CancellationToken ct)
    {
        var computed = new List<DeferredStatistics>();
        foreach (var table in _tables)
        {
            ct.ThrowIfCancellationRequested();
            if (table.ComputeDeferredStatistics() is { } statistics)
            {
                computed.Add(statistics);
            }
        }

        return computed;
    }

    /// <inheritdoc />
    bool IDeferredStatisticsSource.StatisticsDue
    {
        get
        {
            foreach (var table in _tables)
            {
                if (table.StatisticsDue)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <inheritdoc />
    void IDeferredStatisticsSource.AdmitStatistics(IReadOnlyList<DeferredStatistics> statistics)
    {
        ArgumentNullException.ThrowIfNull(statistics);
        foreach (var computed in statistics)
        {
            Require(computed.Table).AdmitStatistics(computed);
        }
    }

    /// <summary>Every table's new snapshot, built and waiting for the engine to say when.</summary>
    private sealed class PreparedRefresh : ISourceRefreshCommit
    {
        private readonly IPocoTableCommit[] _tables;

        public PreparedRefresh(IPocoTableCommit[] tables) => _tables = tables;

        public void Commit()
        {
            foreach (var table in _tables)
            {
                table.Commit();
            }
        }
    }

    /// <summary>The SQL schema these tables live in. <c>main</c> unless the builder was told otherwise.</summary>
    public string SchemaName { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Every table answers from the snapshot it is serving, so the row count, the statistics and the
    /// index descriptors of one call are one consistent reading (D260 §1). The shape — names, types,
    /// keys, collations, indexes — is fixed at <c>Build()</c>; the rows behind it move only when a
    /// refresh moves them. Statistics are computed once per snapshot, so calling this repeatedly
    /// costs nothing.
    /// </remarks>
    /// <remarks>
    /// A schema whose tables all describe as the very descriptors they did is the schema described
    /// last, the same object, which is how the engine sees that nothing here moved (F205).
    /// </remarks>
    public SchemaDescriptor DescribeSchema()
    {
        var last = Volatile.Read(ref _described);
        var tables = new TableDescriptor[_tables.Length];
        var same = last is not null;
        for (var i = 0; i < _tables.Length; i++)
        {
            tables[i] = _tables[i].Describe();
            same = same && ReferenceEquals(tables[i], last!.Tables[i]);
        }

        if (same)
        {
            return last!;
        }

        var described = new SchemaDescriptor
        {
            SourceId = SourceId,
            Name = SchemaName,
            Zone = _zone,
            Kind = SourceKind.Local,
            Capabilities = SourceCapabilities.None,
            Tables = tables,
            Functions = _functions,
        };
        Volatile.Write(ref _described, described);
        return described;
    }

    /// <summary>The schema <see cref="DescribeSchema"/> last gave.</summary>
    private SchemaDescriptor? _described;

    /// <summary>
    /// A declared index by name, for a host that wants to inspect one or run
    /// <c>PocoIndexConformance.Verify</c> against it. Null when there is no such table or index.
    /// </summary>
    public IPocoIndex<T>? FindIndex<T>(string table, string index)
    {
        var found = _tables.FirstOrDefault(
            t => string.Equals(t.Name, table, StringComparison.OrdinalIgnoreCase));
        return found?.FindIndex(index) as IPocoIndex<T>;
    }

    /// <summary>How much memory the built-in indexes hold, per row of each table. For the build report.</summary>
    public IReadOnlyDictionary<string, long> IndexBytesPerRow()
    {
        var bytes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in _tables)
        {
            foreach (var (index, perRow) in table.IndexSizes())
            {
                bytes[$"{table.Name}.{index}"] = perRow;
            }
        }

        return bytes;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<RecordBatch> ScanAsync(
        ScanRequest request, ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var table = Require(request.Table);

        if (request.PushedFilter is not null)
        {
            // §4: a source that never declared a pushable predicate must refuse one rather than
            // quietly ignore it, which would return too many rows.
            throw new SourceContractException(
                ChalkErrorCodes.SourceContract,
                SourceId,
                request.Table,
                "a filter was pushed down, but this source declares SourceCapabilities.None.");
        }

        RequireBatchSize(request.BatchSize);
        return table.Scan(SourceId, request, context, ct);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<RecordBatch> IndexLookupAsync(
        IndexLookupRequest request, ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var table = Require(request.Table);
        RequireBatchSize(request.BatchSize);
        return table.Lookup(SourceId, request, context, ct);
    }

    /// <summary>
    /// The columnar fast path of <c>15-zero-allocation-execution.md</c> §1 (D61): the scan fills the
    /// caller's slot straight from the chunk writers' staging, so an in-process query creates no
    /// Arrow object at all between the collection and the host's output batch.
    /// </summary>
    IColumnarScan? IColumnarBatchSource.ColumnarScan(ScanRequest request, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.PushedFilter is not null)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceContract,
                SourceId,
                request.Table,
                "a filter was pushed down, but this source declares SourceCapabilities.None.");
        }

        RequireBatchSize(request.BatchSize);
        return Require(request.Table).ColumnarScan(SourceId, request, context);
    }

    IColumnarScan? IColumnarBatchSource.ColumnarLookup(IndexLookupRequest request, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        RequireBatchSize(request.BatchSize);
        return Require(request.Table).ColumnarLookup(SourceId, request, context);
    }

    /// <inheritdoc />
    IColumnarScan? IColumnarSeekSource.ColumnarSeek(ColumnarSeekRequest request, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        RequireBatchSize(request.BatchSize);
        return Require(request.Table).ColumnarSeek(SourceId, request, context);
    }

    /// <summary>The table named <paramref name="name"/>: found by a loop, as every scan and seek asks, with nothing allocated.</summary>
    private PocoTableRuntime Require(string name)
    {
        foreach (var table in _tables)
        {
            if (string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return table;
            }
        }

        throw new SourceContractException(
            ChalkErrorCodes.SourceContract,
            SourceId,
            name,
            $"there is no such table in schema '{SchemaName}'. Known tables: "
            + string.Join(", ", _tables.Select(t => t.Name)) + ".");
    }

    private static void RequireBatchSize(int batchSize)
    {
        if (batchSize < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(batchSize), batchSize, "BatchSize must be at least one row.");
        }
    }
}

/// <summary>
/// A snapshot the source has finished with: the table it belonged to, and the collection the host
/// registered or handed to a replacement (D260 §1).
/// </summary>
public sealed class PocoSnapshotRelease
{
    /// <summary>The table whose rows these were, as it is named in the catalog.</summary>
    public required string Table { get; init; }

    /// <summary>
    /// The collection itself — the <c>IReadOnlyList&lt;T&gt;</c> or <c>IReadOnlyCollection&lt;T&gt;</c>
    /// the host gave, by reference, so a host that pools them knows which one it has back.
    /// </summary>
    public required object Collection { get; init; }
}

/// <summary>The non-generic view of a registered table, so <see cref="PocoSource"/> need not be generic.</summary>
internal abstract class PocoTableRuntime
{
    public abstract string Name { get; }

    /// <summary>
    /// Where a replaced snapshot's collection is reported. Set by the source that owns this table,
    /// before anything can read it.
    /// </summary>
    public Action<string, object>? Released { get; set; }

    /// <summary>
    /// Re-reads the registration and publishes a snapshot of what it reports, or keeps the current
    /// snapshot when the registration reports the collection it was built from (D260 §2).
    /// </summary>
    public abstract void Refresh();

    /// <summary>Refuses an entry this table cannot serve, before anything is built.</summary>
    public abstract void ValidateRefresh(string sourceId, SourceRefreshEntry entry);

    /// <summary>
    /// The snapshot this table serves now, with a reader's reference taken for one execution (F188).
    /// </summary>
    public abstract object Pin();

    /// <summary>Lets go of the reference <see cref="Pin"/> took.</summary>
    public abstract void Unpin(object pinned);

    /// <summary>
    /// Where <paramref name="later"/> continues <paramref name="earlier"/> (D343): the first row an
    /// append added after it, or -1 when the table was rewritten in between.
    /// </summary>
    public abstract long AppendedFrom(object earlier, object later);

    /// <summary>Another reader's reference on a snapshot the caller already holds.</summary>
    public abstract object Retain(object pinned);

    /// <summary>A scan of a pinned snapshot's rows from position <paramref name="from"/> on (D343).</summary>
    public abstract IColumnarScan ScanFrom(
        string sourceId, object pinned, long from, ScanRequest request, ScanContext context);

    /// <summary>
    /// The rows a replacement took out of <paramref name="earlier"/> and where its appended rows begin,
    /// when it kept the rest in their order; null otherwise (design 68 §15).
    /// </summary>
    public abstract TableDiff? DiffFrom(object earlier, object later);

    /// <summary>A scan of a pinned snapshot's rows at the given positions (design 68 §15).</summary>
    public abstract IColumnarScan ScanAt(
        string sourceId, object pinned, int[] positions, ScanRequest request, ScanContext context);

    /// <summary>
    /// Whether an index hands over rows with equal keys in their order in the table: one this source
    /// builds does, and a host's promises only its key order (design 68 §19).
    /// </summary>
    public abstract bool OrdersTiesByPlace(string index);

    /// <summary>
    /// Builds what this table's entries ask for, without publishing it: one that says what the rows
    /// are, or upserts and deletes by key, and an advance of the frontier beside either (D339).
    /// </summary>
    public abstract IPocoTableCommit PrepareRefresh(string sourceId, IReadOnlyList<SourceRefreshEntry> entries);

    /// <summary>
    /// Builds a replacement from the host's rewrite of the rows before <paramref name="through"/>,
    /// beside this table's refreshes, for a later refresh to commit (design 69 §3). With
    /// <paramref name="owned"/>, <paramref name="rows"/> is an array whose first rows those are, which
    /// the table takes over rather than copies (F245).
    /// </summary>
    public abstract IPreparedReplacement PrepareReplacement(string sourceId, object rows, int through, int? owned);

    /// <summary>
    /// Statistics computed now over the snapshot this table serves, and the table described with
    /// them, when a refresh deferred its statistics and nothing has computed them since (design 69
    /// §4); null otherwise.
    /// </summary>
    public abstract DeferredStatistics? ComputeDeferredStatistics();

    /// <summary>
    /// Whether <see cref="ComputeDeferredStatistics"/> would compute statistics now: a refresh deferred
    /// them and the table's rows have since moved past its growth policy (D351).
    /// </summary>
    public abstract bool StatisticsDue { get; }

    /// <summary>Takes statistics computed in the background, when this table still awaits them.</summary>
    public abstract void AdmitStatistics(DeferredStatistics statistics);

    public abstract TableDescriptor Describe();

    public abstract IEnumerable<(string Index, long BytesPerRow)> IndexSizes();

    public abstract object? FindIndex(string name);

    public abstract IAsyncEnumerable<RecordBatch> Scan(
        string sourceId, ScanRequest request, ScanContext context, CancellationToken ct);

    public abstract IAsyncEnumerable<RecordBatch> Lookup(
        string sourceId, IndexLookupRequest request, ScanContext context, CancellationToken ct);

    /// <summary>The scan as a slot-filling one (§1, D61), which is what the engine prefers.</summary>
    public abstract IColumnarScan ColumnarScan(string sourceId, ScanRequest request, ScanContext context);

    /// <summary>The index lookup as a slot-filling one.</summary>
    public abstract IColumnarScan ColumnarLookup(
        string sourceId, IndexLookupRequest request, ScanContext context);

    /// <summary>An as-of seek's lookups read from the left rows' columns, or null when this index cannot answer them so.</summary>
    public abstract IColumnarScan? ColumnarSeek(
        string sourceId, ColumnarSeekRequest request, ScanContext context);

    /// <summary>The foreign keys as declared, before the parent's columns have been resolved (F14).</summary>
    public abstract IReadOnlyList<PocoForeignKey> DeclaredForeignKeys { get; }

    /// <summary>
    /// The index of a column by SQL name or by member name, case-insensitively, or -1. A foreign key
    /// names the parent's column either way round, and the parent may have renamed it.
    /// </summary>
    public abstract int ColumnIndex(string nameOrMember);

    /// <summary>Fixes the resolved keys, which is what <see cref="Describe"/> then reports.</summary>
    public abstract void ResolveForeignKeys(IReadOnlyList<ForeignKeyDescriptor> keys);

    /// <summary>The CLR row type, so a foreign key may name its parent by type (F16).</summary>
    public abstract Type RowType { get; }

    /// <summary>
    /// The distinct values of <paramref name="columns"/> over every row, as the scan would emit
    /// them. The parent side of a verified foreign key; one pass, and it boxes, because this runs
    /// once per <c>Build()</c> rather than per query.
    /// </summary>
    public abstract HashSet<object?[]> KeySet(IReadOnlyList<int> columns);

    /// <summary>
    /// Probes every row's non-NULL key against <paramref name="parentKeys"/> and raises
    /// <c>CatalogVerificationException</c> naming the first orphan (F16). A key with any NULL in it
    /// is skipped: SQL's referential constraint says nothing about those.
    /// </summary>
    public abstract void ProbeForeignKey(
        ForeignKeyDescriptor key, HashSet<object?[]> parentKeys, PocoTableRuntime parent);
}

/// <summary>One table's share of a refresh transaction, built and waiting to be published.</summary>
internal interface IPocoTableCommit
{
    void Commit();
}

/// <summary>
/// A declared foreign key whose child columns are resolved but whose parent's are not: the parent
/// table may be registered after this one (F14).
/// </summary>
internal sealed record PocoForeignKey(
    int[] Columns, string? ParentTable, Type? ParentType, string[] ParentColumns, bool Verify);

/// <summary>
/// One registered collection. Rows are reached by index (<c>rows[i]</c>) wherever the registration
/// allows it, which is what lets an index lookup gather from a permutation without materialising
/// rows (work plan §5); a collection that only enumerates is staged a batch at a time instead.
/// </summary>
internal sealed class PocoTableRuntime<T> : PocoTableRuntime
{
    private readonly PocoSnapshotFactory<T> _factory;
    private readonly PocoColumn<T>[] _columns;
    private readonly IReadOnlyList<UniqueKeyDescriptor> _uniqueKeys;
    private readonly IReadOnlyList<CollationDescriptor> _collations;
    private readonly PocoStatisticsPlan _statisticsPlan;
    private readonly IReadOnlyDictionary<string, int> _byMember;
    private IReadOnlyList<ForeignKeyDescriptor> _foreignKeys = [];

    /// <summary>
    /// This table's state, replaced whole and never mutated (D260 §1). Volatile because a refresh
    /// publishes the next one from a thread that is not the one reading it.
    /// </summary>
    private PocoTableSnapshot<T> _snapshot;

    public PocoTableRuntime(
        string name,
        PocoSnapshotFactory<T> factory,
        PocoTableSnapshot<T> snapshot,
        PocoColumn<T>[] columns,
        IReadOnlyList<UniqueKeyDescriptor> uniqueKeys,
        IReadOnlyList<CollationDescriptor> collations,
        PocoStatisticsPlan statistics,
        IReadOnlyList<PocoForeignKey> foreignKeys,
        IReadOnlyDictionary<string, int> byMember)
        : this(name, factory, snapshot, columns, uniqueKeys, collations, statistics, foreignKeys,
            byMember, entitlement: null)
    {
    }

    /// <summary>
    /// The same, with the entitlement this table declares (step 26,
    /// <c>docs/design/16-entitlements.md</c> §1). Null — every table until a host says otherwise —
    /// means every row and every column, adds no bytes to the catalog and installs no planner pass.
    /// </summary>
    public PocoTableRuntime(
        string name,
        PocoSnapshotFactory<T> factory,
        PocoTableSnapshot<T> snapshot,
        PocoColumn<T>[] columns,
        IReadOnlyList<UniqueKeyDescriptor> uniqueKeys,
        IReadOnlyList<CollationDescriptor> collations,
        PocoStatisticsPlan statistics,
        IReadOnlyList<PocoForeignKey> foreignKeys,
        IReadOnlyDictionary<string, int> byMember,
        TableEntitlementDescriptor? entitlement)
    {
        _entitlement = entitlement;
        Name = name;
        _factory = factory;
        _factory.Arrays.Report = array => Released?.Invoke(Name, array);
        _snapshot = snapshot;
        _snapshot.OnReleased = Report;
        _columns = columns;
        _uniqueKeys = uniqueKeys;
        _collations = collations;
        _statisticsPlan = statistics;
        DeclaredForeignKeys = foreignKeys;
        _byMember = byMember;
    }

    /// <inheritdoc />
    public override void Refresh()
    {
        var collection = _factory.Registration();

        // The registration reporting the collection this table already holds is the common case for
        // a plain list, which is registered as a Func that returns it: there is nothing to rebuild,
        // and reporting those rows released while the current snapshot still reads them would be a
        // lie. Reference identity is the whole test, because a host that mutates a collection it
        // handed over has broken the one rule it was given (§1).
        if (ReferenceEquals(collection, Current.HostCollection))
        {
            // Nothing to rebuild — but a plain refresh is what a deferral was deferred *to*
            // (D271 (g)), so the statistics carried past an append are recomputed now, over the rows
            // this snapshot already holds.
            Current.EndDeferral();
            return;
        }

        var reread = _factory.From(collection);
        var next = Carry(reread, StatisticsRefresh.Now, Replacing(reread));
        var frontier = _changes is { HasTime: true } timed ? Latest(timed, Values(next)) : null;
        Publish(next, rewrites: true);
        if (_changes is not null)
        {
            _changes.Frontier = frontier;
        }
    }

    /// <summary>The change kind this table declares (D339), or null for none.</summary>
    private PocoChanges<T>? _changes;

    /// <summary>
    /// Where each key of a keyed table stands (D367): what its upserts and deletes find their rows by.
    /// Null for a table that does not change by key.
    /// </summary>
    private PocoKeyPositions<T>? _keyPositions;

    /// <summary>The columns of a keyed table's key, which its refreshes keep unique by construction (D367).</summary>
    private int[]? _keyColumns;

    /// <inheritdoc />
    public override object Pin() => Acquire();

    /// <inheritdoc />
    public override void Unpin(object pinned) => ((PocoTableSnapshot<T>)pinned).Release();

    /// <inheritdoc />
    /// <remarks>
    /// Equal rewrite counts mean only appends were published between the two, and an append leaves
    /// every row before it where it was (§3), so the later snapshot's rows from the earlier one's count
    /// on are exactly what was added.
    /// </remarks>
    public override long AppendedFrom(object earlier, object later)
    {
        var before = (PocoTableSnapshot<T>)earlier;
        var after = (PocoTableSnapshot<T>)later;
        if (ReferenceEquals(before, after))
        {
            return before.RowCount;
        }

        return after.Rewrites == before.Rewrites && after.RowCount >= before.RowCount && after.RandomAccess
            ? before.RowCount
            : -1;
    }

    /// <inheritdoc />
    public override object Retain(object pinned)
    {
        var snapshot = (PocoTableSnapshot<T>)pinned;
        return snapshot.TryAcquire()
            ? snapshot
            : throw new InvalidOperationException(
                $"table '{Name}': a snapshot can be retained only while its holder still holds it.");
    }

    /// <inheritdoc />
    public override IColumnarScan ScanFrom(
        string sourceId, object pinned, long from, ScanRequest request, ScanContext context)
    {
        CheckProjection(sourceId, request.Projection, request.OutputSchema);
        var snapshot = (PocoTableSnapshot<T>)pinned;
        if (from >= snapshot.RowCount)
        {
            return PocoEmptyScan.Instance;
        }

        if (from > 0 && !snapshot.RandomAccess)
        {
            throw new InvalidOperationException(
                $"table '{Name}' only enumerates, so its rows have no positions to scan from.");
        }

        return new PocoScan<T>(
            this, snapshot, request.Projection, request.OutputSchema, request.BatchSize, request.RowGoal,
            context, CancellationToken.None, (int)from).Columnar();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A snapshot holds the host's rows, and the host never changes what it gave Chalk, which scans read
    /// in place (design 35 §1), so a row the later snapshot holds is one the earlier held, values and
    /// all, when it is the same object. One walk of
    /// the two in step finds the rows taken out: a row of the earlier the later does not hold next is
    /// taken out, and what is left of the later once the earlier ends was appended. A replacement that
    /// took out more rows than it kept, or that did not keep the rest in their order — which the walk
    /// sees as most rows taken out — is read whole instead, which then costs no more.
    /// </remarks>
    public override TableDiff? DiffFrom(object earlier, object later)
    {
        var before = (PocoTableSnapshot<T>)earlier;
        var after = (PocoTableSnapshot<T>)later;

        // A keyed refresh said what it changed (D367): taken as it is, rather than found by walking.
        if (after.Change is { } recorded && recorded.From == before.Sequence)
        {
            return new TableDiff(recorded.Removed, recorded.AppendedFrom) { Added = recorded.Added };
        }

        if (typeof(T).IsValueType || before.Rows is not { } old || after.Rows is not { } rows)
        {
            return null;
        }

        var count = before.RowCount;
        var limit = count / 2;
        var removed = new List<int>();
        var i = 0;
        var j = 0;
        while (i < count && j < after.RowCount)
        {
            if (ReferenceEquals(old[i], rows[j]))
            {
                i++;
                j++;
                continue;
            }

            removed.Add(i++);
            if (removed.Count > limit)
            {
                return null;
            }
        }

        if (removed.Count + (count - i) > limit)
        {
            return null;
        }

        for (; i < count; i++)
        {
            removed.Add(i);
        }

        return new TableDiff([.. removed], j);
    }

    /// <inheritdoc />
    public override IColumnarScan ScanAt(
        string sourceId, object pinned, int[] positions, ScanRequest request, ScanContext context)
    {
        CheckProjection(sourceId, request.Projection, request.OutputSchema);
        var snapshot = (PocoTableSnapshot<T>)pinned;
        if (positions.Length == 0)
        {
            return PocoEmptyScan.Instance;
        }

        var rows = snapshot.Rows
            ?? throw new InvalidOperationException(
                $"table '{Name}' only enumerates, so its rows have no positions to scan at.");
        var gathered = new T[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            gathered[i] = rows[positions[i]];
        }

        return PocoScan<T>.Gathered(
            this, snapshot, gathered, request.Projection, request.OutputSchema, request.BatchSize, request.RowGoal,
            context);
    }

    /// <inheritdoc />
    public override bool OrdersTiesByPlace(string index) => _factory.Builds(index);

    /// <summary>
    /// The snapshot a scan of one execution reads (F188): the one the execution pinned when it began,
    /// so every table it reads is from one refresh; or, for a scan outside an execution, the one this
    /// table serves now.
    /// </summary>
    private PocoTableSnapshot<T> Serving(string sourceId, ScanContext context) =>
        context.Arena.ReadSet?.Pinned(sourceId, Name) as PocoTableSnapshot<T> ?? Current;

    /// <summary>
    /// Takes the change kind the builder declared, and the frontier the registered rows already
    /// reach: the greatest of their times.
    /// </summary>
    public void Declare(PocoChanges<T> changes)
    {
        _changes = changes;
        if (changes.Kind == PocoChangeKind.Keyed)
        {
            _keyPositions = new PocoKeyPositions<T>(changes);
            _keyColumns = Array.ConvertAll(changes.KeyMembers, member => _byMember[member]);
        }

        if (changes.HasTime)
        {
            changes.Frontier = Latest(changes, Values(Current));
        }
    }

    /// <inheritdoc />
    public override void ValidateRefresh(string sourceId, SourceRefreshEntry entry)
    {
        if (entry.Kind == SourceRefreshKind.Commit)
        {
            if (entry.Rows is not PocoPreparedReplacement<T> prepared || !ReferenceEquals(prepared.Owner, this))
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    sourceId,
                    entry.Table,
                    "the replacement committed was not prepared for this table.");
            }

            // Committed or let go already: refused before anything is built.
            _ = prepared.Snapshot(sourceId);
            return;
        }

        if (entry.Kind != SourceRefreshKind.Advance && entry.Rows is not IReadOnlyList<T>)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                sourceId,
                entry.Table,
                $"the rows are {entry.Rows.GetType().Name}, which is not an "
                + $"IReadOnlyList<{typeof(T).Name}>.");
        }

        var kind = _changes?.Kind ?? PocoChangeKind.None;
        switch (entry.Kind)
        {
            case SourceRefreshKind.Replace:
                return;

            case SourceRefreshKind.Append:
                if (!_factory.RandomAccess)
                {
                    throw new SourceContractException(
                        ChalkErrorCodes.SourceRefresh,
                        sourceId,
                        entry.Table,
                        "the collection was registered as an IReadOnlyCollection<T>, which only "
                        + "enumerates, so there are no positions to append after. Register an "
                        + "IReadOnlyList<T>, or replace the table's rows instead of appending to them.");
                }

                if (kind == PocoChangeKind.Keyed)
                {
                    throw new SourceContractException(
                        ChalkErrorCodes.SourceRefresh,
                        sourceId,
                        entry.Table,
                        $"the table declares {_changes!.Spelling}, so its rows change by key. Upsert "
                        + "the new rows rather than appending them.");
                }

                return;

            case SourceRefreshKind.Upsert or SourceRefreshKind.Delete:
                if (kind != PocoChangeKind.Keyed)
                {
                    throw new SourceContractException(
                        ChalkErrorCodes.SourceRefresh,
                        sourceId,
                        entry.Table,
                        kind == PocoChangeKind.None
                            ? $"{entry.Kind} changes rows by key, and the table declares no key to "
                              + "change them by. Declare Keyed(…) on the table."
                            : $"the table declares {_changes!.Spelling}, so its rows are only appended, "
                              + $"and {entry.Kind} changes rows by key.");
                }

                return;

            case SourceRefreshKind.Advance:
                if (_changes is not { HasTime: true } timed)
                {
                    throw new SourceContractException(
                        ChalkErrorCodes.SourceRefresh,
                        sourceId,
                        entry.Table,
                        "an advance moves a table's frontier, and only a table that declares a time has "
                        + "one. Declare AppendOnly(…) or AsOf(…) on the table.");
                }

                if (timed.Ticks(entry.Frontier) is null)
                {
                    throw new SourceContractException(
                        ChalkErrorCodes.SourceRefresh,
                        sourceId,
                        entry.Table,
                        $"the advance is to {(entry.Frontier is null ? "NULL" : "a " + entry.Frontier.GetType().Name)}, "
                        + $"and the table's time, {timed.TimeMember}, is a {timed.TimeType!.Name}.");
                }

                return;

            default:
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    sourceId,
                    entry.Table,
                    $"{entry.Kind} is not something this table can do.");
        }
    }

    /// <inheritdoc />
    public override IPocoTableCommit PrepareRefresh(string sourceId, IReadOnlyList<SourceRefreshEntry> entries)
    {
        SourceRefreshEntry? rows = null, upsert = null, delete = null, advance = null;
        foreach (var entry in entries)
        {
            switch (entry.Kind)
            {
                case SourceRefreshKind.Replace or SourceRefreshKind.Append or SourceRefreshKind.Commit: rows = entry; break;
                case SourceRefreshKind.Upsert: upsert = entry; break;
                case SourceRefreshKind.Delete: delete = entry; break;
                default: advance = entry; break;
            }
        }

        // The frontier as it stood before this refresh: lateness is judged against it, so the rows of
        // one refresh may come in any order among themselves.
        var before = _changes?.Frontier;
        var frontier = before;
        PocoTableSnapshot<T>? next = null;
        PocoPreparedReplacement<T>? committing = null;
        var replaces = false;
        PocoKeyedChange<T>? keyed = null;

        if (rows is { Kind: SourceRefreshKind.Replace })
        {
            var given = (IReadOnlyList<T>)rows.Rows;
            if (_changes is { HasTime: true } timed)
            {
                frontier = Latest(timed, given);
            }

            var replacement = _factory.From(given);
            next = Carry(replacement, rows.Statistics, Replacing(replacement));
            replaces = true;
        }
        else if (rows is { Kind: SourceRefreshKind.Commit })
        {
            committing = (PocoPreparedReplacement<T>)rows.Rows;
            var rebased = Rebase(sourceId, committing);
            next = Carry(rebased, rows.Statistics, Replacing(rebased));
            replaces = true;

            // The rows since the cut were admitted against the frontier as it stands, so a commit
            // never moves it back; a rewrite with a later time moves it on.
            if (committing.Frontier is { } rewritten)
            {
                frontier = frontier is { } reached ? Math.Max(reached, rewritten) : rewritten;
            }
        }
        else if (rows is { Kind: SourceRefreshKind.Append })
        {
            var given = (IReadOnlyList<T>)rows.Rows;
            if (_changes is { HasTime: true } timed)
            {
                (given, frontier) = Admit(timed, given, before);
            }

            next = Carry(_factory.Appended(Current, given), rows.Statistics, given.Count);
        }
        else if (upsert is not null || delete is not null)
        {
            var upserts = (IReadOnlyList<T>?)upsert?.Rows ?? [];
            var deletes = (IReadOnlyList<T>?)delete?.Rows ?? [];
            var current = Current;
            keyed = ByKey(sourceId, _changes!, current, upserts, deletes);
            var statistics = upsert?.Statistics == StatisticsRefresh.Now || delete?.Statistics == StatisticsRefresh.Now
                ? StatisticsRefresh.Now
                : StatisticsRefresh.Defer;
            if (keyed.OnlyAppends)
            {
                // Only keys the table did not hold: an append, every earlier row where it was (D367).
                next = Carry(_factory.Appended(current, keyed.Appended, _keyColumns), statistics, upserts.Count + deletes.Count);
            }
            else
            {
                // The table built from its last snapshot, with what changed recorded for the views that
                // read it (D367): the rows taken out, the rows put in their places, the rows appended.
                var (changed, added) = PocoAppendedRows<T>.Assemble(
                    current.Rows!, current.RowCount, keyed.Deleted, keyed.Replaced, keyed.Appended, _factory.Arrays);
                next = Carry(_factory.Changed(current, changed, keyed, added, _keyColumns!), statistics, upserts.Count + deletes.Count);
                int[] removed = [.. keyed.Deleted.Concat(keyed.Replaced.Select(r => r.Position)).Order()];
                next.Change = new PocoRecordedChange(current.Sequence, removed, added, current.RowCount - keyed.Deleted.Length);
                replaces = true;
            }
        }

        if (advance is not null)
        {
            var timed = _changes!;
            var to = timed.Ticks(advance.Frontier)!.Value;
            if (before is { } from && to < from)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    sourceId,
                    Name,
                    $"the advance would move the table's frontier back, from {timed.Render(from)} to "
                    + $"{timed.Render(to)}. A frontier only moves forward; nothing in the refresh was "
                    + "applied.");
            }

            frontier = frontier is { } reached ? Math.Max(reached, to) : to;
        }

        return new PreparedChange(this, next, frontier, replaces, committing, keyed);
    }

    /// <inheritdoc />
    public override IPreparedReplacement PrepareReplacement(string sourceId, object rows, int through, int? owned)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(through);
        IReadOnlyList<T> given;
        if (owned is { } count)
        {
            if (rows is not T[] array)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    sourceId,
                    Name,
                    $"the rows are {rows.GetType().Name}, which is not a {typeof(T).Name}[] to take over.");
            }

            // The rewrite is the array's first rows; the rest of it is room for the commit.
            given = new ArraySegment<T>(array, 0, count);
        }
        else if (rows is IReadOnlyList<T> list)
        {
            given = list;
        }
        else
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                sourceId,
                Name,
                $"the rows are {rows.GetType().Name}, which is not an IReadOnlyList<{typeof(T).Name}>.");
        }

        if (_changes is { Kind: PocoChangeKind.Keyed } keyed)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                sourceId,
                Name,
                $"the table declares {keyed.Spelling}, so its rows change by key and not only at its "
                + "end. A replacement prepared before its refresh takes the rows appended since its "
                + "cut, and a keyed table has no such rows. Replace it in a refresh instead.");
        }

        // The cut is judged against one snapshot, and the commit compares that snapshot's rewrite
        // count with its own table's: equal only when appends alone came between.
        var current = Current;
        if (through > current.RowCount)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                sourceId,
                Name,
                $"the replacement rewrites the table's rows before row {through}, and the table holds "
                + $"{current.RowCount}. The cut counts rows the table already has.");
        }

        if (!_factory.RandomAccess && through != current.RowCount)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                sourceId,
                Name,
                "the collection was registered as an IReadOnlyCollection<T>, which takes no appends, "
                + $"so a replacement rewrites all of its rows: the cut is its row count, {current.RowCount}.");
        }

        var frontier = _changes is { HasTime: true } timed ? Latest(timed, given) : null;
        var snapshot = owned is { } taken ? _factory.Prepared((T[])rows, taken) : _factory.Prepared(given);
        return new PocoPreparedReplacement<T>(this, snapshot, through, current.Rewrites, frontier);
    }

    /// <summary>
    /// A prepared replacement followed by the rows this table took since its cut (design 69 §3),
    /// appended to it as an append's rows are. Refused when the table was replaced after the
    /// replacement was prepared, and when the rows since the cut do not follow the rewrite in the
    /// table's declared order.
    /// </summary>
    private PocoTableSnapshot<T> Rebase(string sourceId, PocoPreparedReplacement<T> prepared)
    {
        var snapshot = prepared.Snapshot(sourceId);
        var current = Current;
        if (current.Rewrites != prepared.Rewrites || current.RowCount < prepared.Through)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceRefresh,
                sourceId,
                Name,
                "the table's rows were replaced after the replacement was prepared, so the rows before "
                + "its cut are no longer the ones it rewrote. Prepare it again from the rows the table "
                + "holds now; nothing in the refresh was applied.");
        }

        var since = current.RowCount - prepared.Through;
        if (since == 0)
        {
            return snapshot;
        }

        try
        {
            return _factory.Appended(snapshot, new PocoRowSlice<T>(current.Rows!, prepared.Through, since));
        }
        catch (CatalogVerificationException failure) when (failure.RowIndex == prepared.RowCount)
        {
            throw new CatalogVerificationException(
                Name,
                failure.Declaration,
                failure.RowIndex,
                $"the first row appended since the cut, row {prepared.Through} of the table, comes "
                + "before the replacement's last row",
                "A replacement's rows must end where the rows appended after its cut begin; nothing in "
                + "the refresh was applied.");
        }
    }

    /// <summary>
    /// The rows an append-only or as-of table takes from an append: each one's time checked against
    /// the frontier less the lateness, and the rows in time order when the table keeps that order,
    /// which is when its lateness is zero. Returns the rows to append and the frontier after them.
    /// </summary>
    private (IReadOnlyList<T> Rows, long? Frontier) Admit(PocoChanges<T> timed, IReadOnlyList<T> rows, long? frontier)
    {
        var floor = frontier is { } reached ? reached - timed.LatenessTicks : long.MinValue;
        var times = new long[rows.Count];
        var latest = frontier;
        var ordered = true;
        for (var i = 0; i < rows.Count; i++)
        {
            var time = timed.TicksOf(rows[i]) ?? throw PocoChangeRefusals.UntimedRow(Name, timed, i);
            if (time < floor)
            {
                throw PocoChangeRefusals.Late(Name, timed, i, time, frontier!.Value);
            }

            ordered &= i == 0 || times[i - 1] <= time;
            times[i] = time;
            latest = latest is { } most && most >= time ? most : time;
        }

        if (ordered || timed.LatenessTicks != 0)
        {
            return (rows, latest);
        }

        // Stable, so rows of one time keep the order they were given in.
        var order = new int[rows.Count];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => times[a] != times[b] ? times[a].CompareTo(times[b]) : a.CompareTo(b));
        return (Array.ConvertAll(order, i => rows[i]), latest);
    }

    /// <summary>The greatest time among <paramref name="rows"/>, refusing a row that has none.</summary>
    private long? Latest(PocoChanges<T> timed, IReadOnlyCollection<T> rows)
    {
        long? latest = null;
        var i = 0;
        foreach (var row in rows)
        {
            var time = timed.TicksOf(row) ?? throw PocoChangeRefusals.UntimedRow(Name, timed, i);
            latest = latest is { } most && most >= time ? most : time;
            i++;
        }

        return latest;
    }

    private static IReadOnlyCollection<T> Values(PocoTableSnapshot<T> snapshot) => snapshot.Values;

    /// <summary>
    /// What a refresh of upserts and deletes does to a keyed table (D367): each upserted key's row in the
    /// place of the row it replaces, each deleted key's row gone, and the rows of keys the table did not
    /// hold after the rest, in the order they were given. The rows are found by their keys' positions,
    /// not by reading the key of every row.
    /// </summary>
    private PocoKeyedChange<T> ByKey(
        string sourceId,
        PocoChanges<T> keyed,
        PocoTableSnapshot<T> current,
        IReadOnlyList<T> upserts,
        IReadOnlyList<T> deletes)
    {
        var upserted = new Dictionary<object?[], int>(upserts.Count, PocoChanges<T>.KeyComparer);
        for (var i = 0; i < upserts.Count; i++)
        {
            var key = keyed.KeyOf(upserts[i]);
            if (!upserted.TryAdd(key, i))
            {
                throw PocoChangeRefusals.KeyTwice(Name, keyed, upserted[key], i, key);
            }
        }

        foreach (var row in deletes)
        {
            var key = keyed.KeyOf(row);
            if (upserted.ContainsKey(key))
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceRefresh,
                    sourceId,
                    Name,
                    $"the key {PocoChanges<T>.Render(key)} is both upserted and deleted in one refresh. "
                    + "Say once what each key becomes; nothing in the refresh was applied.");
            }
        }

        var positions = _keyPositions!;
        if (!positions.Describes(current))
        {
            positions.Build(current);
        }

        var replaced = new List<(int Position, T Row)>();
        var appended = new List<T>();
        foreach (var row in upserts)
        {
            var at = positions.PositionOf(row);
            if (at >= 0)
            {
                replaced.Add((at, row));
            }
            else
            {
                appended.Add(row);
            }
        }

        var deleted = new SortedSet<int>();
        foreach (var row in deletes)
        {
            var at = positions.PositionOf(row);
            if (at >= 0)
            {
                deleted.Add(at);
            }
        }

        var rows = current.Rows!;
        int[] gone = [.. deleted];
        return new PocoKeyedChange<T>
        {
            Deleted = gone,
            DeletedRows = Array.ConvertAll(gone, at => rows[at]),
            Replaced = [.. replaced.OrderBy(r => r.Position)],
            Appended = [.. appended],
        };
    }

    /// <summary>
    /// Hands the next snapshot whatever statistics the current one has in force, and says whether
    /// this operation deferred them (D271 (g), §7), and counts the <paramref name="changed"/> rows
    /// the operation moved onto the table's changes (D351). A snapshot that carries nothing computes
    /// its own, which is what a table with no freshness policy and no deferred operation behind it
    /// always does.
    /// </summary>
    private PocoTableSnapshot<T> Carry(PocoTableSnapshot<T> next, StatisticsRefresh statistics, long changed)
    {
        var current = Current;
        next.Changes = current.Changes + changed;
        var (carried, computedOver, computedOn, computedChanges, wasDeferred) = current.Carryable;
        if (statistics == StatisticsRefresh.Defer)
        {
            next.Carry(carried, computedOver, computedOn, computedChanges, deferred: true);
            return next;
        }

        // Not deferred. A deferral ends here — this is either the plain refresh it was deferred to,
        // or an operation that asked for the recomputation outright — and so does a growth policy
        // whose statistics were carried past a deferral, because what stands behind them is older
        // than the policy thinks. A snapshot that carries nothing computes its own.
        if (wasDeferred || _statisticsPlan.RefreshWhenGrownBy <= 0)
        {
            return next;
        }

        next.Carry(carried, computedOver, computedOn, computedChanges, deferred: false);
        return next;
    }

    /// <summary>
    /// The rows a replacement moves (D351): every row the table had and every row
    /// <paramref name="next"/> brings, since none of either is known to be the other.
    /// </summary>
    private long Replacing(PocoTableSnapshot<T> next) => (long)Current.RowCount + next.RowCount;

    /// <summary>
    /// What a transaction built for this table, waiting for the engine to say when: a snapshot, a
    /// frontier, or both. An advance alone moves the frontier and publishes no rows.
    /// </summary>
    private sealed class PreparedChange : IPocoTableCommit
    {
        private readonly PocoTableRuntime<T> _table;
        private readonly PocoTableSnapshot<T>? _snapshot;
        private readonly long? _frontier;
        private readonly bool _replaces;
        private readonly PocoPreparedReplacement<T>? _committing;
        private readonly PocoKeyedChange<T>? _keyed;

        public PreparedChange(
            PocoTableRuntime<T> table,
            PocoTableSnapshot<T>? snapshot,
            long? frontier,
            bool replaces,
            PocoPreparedReplacement<T>? committing,
            PocoKeyedChange<T>? keyed)
        {
            _table = table;
            _snapshot = snapshot;
            _frontier = frontier;
            _replaces = replaces;
            _committing = committing;
            _keyed = keyed;
        }

        public void Commit()
        {
            if (_snapshot is not null)
            {
                _table.Publish(_snapshot, _replaces);

                // The key positions move on with the snapshot they now describe, and only when it is
                // published: a refresh that is not committed leaves them describing the one served.
                if (_keyed is not null)
                {
                    _table._keyPositions!.Apply(_snapshot, _keyed);
                }
            }

            _committing?.Committed(_snapshot);

            if (_table._changes is { } changes)
            {
                changes.Frontier = _frontier;
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="next"/> this table's snapshot and retires the one it replaces. The
    /// publish comes first: a reader that arrives between the two takes the new snapshot, and a
    /// reader already on the old one keeps it until it is done.
    /// </summary>
    /// <param name="next">The snapshot to serve.</param>
    /// <param name="rewrites">
    /// Whether <paramref name="next"/> rewrites the table rather than appending to the snapshot it
    /// replaces, which moves the table's rewrite count on.
    /// </param>
    public void Publish(PocoTableSnapshot<T> next, bool rewrites)
    {
        next.OnReleased = Report;

        // Refreshes of a table are serialised, so the snapshot replaced is the one read here.
        var current = Volatile.Read(ref _snapshot);
        next.Rewrites = rewrites ? current.Rewrites + 1 : current.Rewrites;
        var previous = Interlocked.Exchange(ref _snapshot, next);
        previous.Retire();
    }

    private void Report(PocoTableSnapshot<T> snapshot)
    {
        if (snapshot.HostCollection is { } collection)
        {
            Released?.Invoke(Name, collection);
        }

        // The rows an append, a keyed change or a prepared replacement made: their array goes back once
        // no snapshot reads it (F245), to the pool, or to the host when it handed the array over.
        if (snapshot.Rows is PocoAppendedRows<T> rows)
        {
            rows.LetGo();
        }
    }

    private readonly TableEntitlementDescriptor? _entitlement;

    /// <summary>
    /// The snapshot this table is serving, with a reader's reference taken. Capture-and-count is one
    /// step on purpose: a reader that read the reference and counted afterwards could count a
    /// snapshot whose last reader had already left and whose collection the host was already reusing.
    /// </summary>
    public PocoTableSnapshot<T> Acquire()
    {
        while (true)
        {
            var snapshot = Volatile.Read(ref _snapshot);
            if (snapshot.TryAcquire())
            {
                return snapshot;
            }
        }
    }

    /// <summary>
    /// A reader's reference on the snapshot a scan captured when it was created, or — when that one
    /// has been replaced <em>and</em> released in the meantime, so nobody was reading it — on the
    /// table's current one.
    /// </summary>
    public PocoTableSnapshot<T> Lease(PocoTableSnapshot<T> captured) =>
        captured.TryAcquire() ? captured : Acquire();

    /// <summary>The snapshot this table is serving, uncounted. For a caller that only asks its shape.</summary>
    public PocoTableSnapshot<T> Current => Volatile.Read(ref _snapshot);

    public override string Name { get; }

    public override IReadOnlyList<PocoForeignKey> DeclaredForeignKeys { get; }

    public override int ColumnIndex(string nameOrMember)
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            if (string.Equals(_columns[i].Name, nameOrMember, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        foreach (var pair in _byMember)
        {
            if (string.Equals(pair.Key, nameOrMember, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return -1;
    }

    public override void ResolveForeignKeys(IReadOnlyList<ForeignKeyDescriptor> keys) =>
        _foreignKeys = keys;

    public override Type RowType => typeof(T);

    public override HashSet<object?[]> KeySet(IReadOnlyList<int> columns)
    {
        var accessors = new Func<T, object?>[columns.Count];
        for (var i = 0; i < accessors.Length; i++)
        {
            accessors[i] = _columns[columns[i]].LogicalAccessor;
        }

        var rows = Current.Values;
        var set = new HashSet<object?[]>(rows.Count, PocoVerification.PocoKeyComparer.Instance);
        foreach (var row in rows)
        {
            var key = new object?[accessors.Length];
            for (var i = 0; i < accessors.Length; i++)
            {
                key[i] = accessors[i](row);
            }

            set.Add(key);
        }

        return set;
    }

    public override void ProbeForeignKey(
        ForeignKeyDescriptor key, HashSet<object?[]> parentKeys, PocoTableRuntime parent)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(parentKeys);
        ArgumentNullException.ThrowIfNull(parent);

        var accessors = new Func<T, object?>[key.Columns.Count];
        for (var i = 0; i < accessors.Length; i++)
        {
            accessors[i] = _columns[key.Columns[i]].LogicalAccessor;
        }

        var declaration = "foreign key ("
            + string.Join(", ", key.Columns.Select(c => _columns[c].Name))
            + $") references {parent.Name}";

        long index = 0;
        foreach (var row in Current.Values)
        {
            var values = new object?[accessors.Length];
            var complete = true;
            for (var i = 0; i < accessors.Length; i++)
            {
                values[i] = accessors[i](row);
                complete &= values[i] is not null;
            }

            if (complete && !parentKeys.Contains(values))
            {
                throw new CatalogVerificationException(
                    Name,
                    declaration,
                    index,
                    $"key ({string.Join(", ", values.Select(PocoVerification.Render))}) has no row in "
                    + $"'{parent.Name}'");
            }

            index++;
        }
    }

    public IReadOnlyList<PocoColumn<T>> Columns => _columns;

    /// <summary>
    /// The last scan's writer set, if it projected the same columns (ADR 0020 §1). Taken atomically,
    /// so two concurrent scans never share one: whoever loses the exchange builds its own set.
    /// </summary>
    public PocoChunkWriters<T>? TakeSpareWriters(IReadOnlyList<int> projection)
    {
        var spare = Interlocked.Exchange(ref _spareWriters, null);
        return spare is not null && spare.Projects(projection) ? spare : null;
    }

    /// <summary>Keeps a released writer set for the next scan of the same projection.</summary>
    public void ReturnSpareWriters(PocoChunkWriters<T> writers) => Volatile.Write(ref _spareWriters, writers);

    private PocoChunkWriters<T>? _spareWriters;

    /// <summary>
    /// The table as the catalog sees it, off one snapshot captured here and used for all of it: the
    /// row count, the statistics and the index descriptors are one consistent set rather than three
    /// readings of a table a refresh may be moving underneath (§1).
    /// </summary>
    public override TableDescriptor Describe()
    {
        var snapshot = Acquire();
        try
        {
            var statistics = snapshot.Statistics(_columns, _collations, _statisticsPlan);
            var last = Volatile.Read(ref _described);
            var described = Describe(snapshot, statistics, last);
            if (!ReferenceEquals(described, last?.Descriptor))
            {
                Volatile.Write(ref _described, new Described(described, statistics));
            }

            return described;
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <summary>
    /// The table as <paramref name="snapshot"/> serves it with <paramref name="statistics"/>, sharing
    /// what it can of <paramref name="last"/> (F205): its columns when the statistics are the ones it
    /// was given, its indexes when they are the same descriptors, and the whole descriptor when the
    /// row count is the same too. A table a refresh appended to then describes as a new row count over
    /// the parts it had, and one no refresh touched as the descriptor it was.
    /// </summary>
    private TableDescriptor Describe(PocoTableSnapshot<T> snapshot, ColumnStatistics[] statistics, Described? last)
    {
        var columns = last is not null && ReferenceEquals(last.Statistics, statistics)
            ? last.Descriptor.Columns
            : [.. _columns.Select((c, i) => new ColumnDescriptor
            {
                Name = c.Name,
                Type = c.Type,
                Statistics = statistics[i],
            })];
        var indexes = last is not null && SameIndexes(last.Descriptor.Indexes, snapshot)
            ? last.Descriptor.Indexes
            : [.. snapshot.Indexes.Select((_, i) => _factory.DescriptorOf(snapshot, i))];
        if (last is not null
            && ReferenceEquals(columns, last.Descriptor.Columns)
            && ReferenceEquals(indexes, last.Descriptor.Indexes)
            && last.Descriptor.RowCount == snapshot.RowCount)
        {
            return last.Descriptor;
        }

        return new TableDescriptor
        {
            Name = Name,
            Columns = columns,
            RowCount = snapshot.RowCount,
            RowCountKind = RowCountKind.Exact,
            UniqueKeys = _uniqueKeys,
            Collations = _collations,
            Indexes = indexes,
            ForeignKeys = _foreignKeys,
            Entitlement = _entitlement,
        };
    }

    /// <summary>Whether a snapshot's indexes are described by the very descriptors a list holds.</summary>
    private bool SameIndexes(IReadOnlyList<IndexDescriptor> described, PocoTableSnapshot<T> snapshot)
    {
        var indexes = snapshot.Indexes;
        if (described.Count != indexes.Length)
        {
            return false;
        }

        for (var i = 0; i < indexes.Length; i++)
        {
            if (!ReferenceEquals(described[i], _factory.DescriptorOf(snapshot, i)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The descriptor <see cref="Describe()"/> last gave, and the statistics it was given with: what
    /// the next shares where it can (F205). One object, so a reader never pairs one call's descriptor
    /// with another's statistics.
    /// </summary>
    private Described? _described;

    private sealed record Described(TableDescriptor Descriptor, ColumnStatistics[] Statistics);

    /// <inheritdoc />
    public override DeferredStatistics? ComputeDeferredStatistics()
    {
        var snapshot = Acquire();
        try
        {
            if (!snapshot.StatisticsDue(_statisticsPlan))
            {
                return null;
            }

            var statistics = snapshot.ComputeStatistics(_columns, _collations, _statisticsPlan);
            return new DeferredStatistics
            {
                Table = Name,
                Descriptor = Describe(snapshot, statistics, Volatile.Read(ref _described)),
                Statistics = new ComputedStatistics(snapshot.Sequence, snapshot.Changes, statistics),
                RowCount = snapshot.RowCount,
            };
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <inheritdoc />
    public override bool StatisticsDue => Current.StatisticsDue(_statisticsPlan);

    /// <inheritdoc />
    public override void AdmitStatistics(DeferredStatistics statistics)
    {
        if (statistics.Statistics is ComputedStatistics computed)
        {
            Current.Admit(computed.Columns, statistics.RowCount, computed.Snapshot, computed.Changes);
        }
    }

    /// <summary>
    /// Statistics a background run computed, and the snapshot they were computed over with its
    /// <see cref="PocoTableSnapshot{T}.Changes"/>.
    /// </summary>
    private sealed record ComputedStatistics(long Snapshot, long Changes, ColumnStatistics[] Columns);

    public override IEnumerable<(string Index, long BytesPerRow)> IndexSizes() =>
        Current.Indexes.Select(i => (i.Descriptor.Name, i.BytesPerRow));

    public override object? FindIndex(string name) => Current.Indexes.FirstOrDefault(
        i => string.Equals(i.Descriptor.Name, name, StringComparison.OrdinalIgnoreCase));

    public override IAsyncEnumerable<RecordBatch> Scan(
        string sourceId, ScanRequest request, ScanContext context, CancellationToken ct)
    {
        CheckProjection(sourceId, request.Projection, request.OutputSchema);
        return new PocoScan<T>(
            this, Serving(sourceId, context), request.Projection, request.OutputSchema, request.BatchSize,
            request.RowGoal, context, ct);
    }

    public override IColumnarScan ColumnarScan(string sourceId, ScanRequest request, ScanContext context)
    {
        CheckProjection(sourceId, request.Projection, request.OutputSchema);
        return new PocoScan<T>(
            this, Serving(sourceId, context), request.Projection, request.OutputSchema, request.BatchSize,
            request.RowGoal, context, CancellationToken.None).Columnar();
    }

    public override IColumnarScan ColumnarLookup(
        string sourceId, IndexLookupRequest request, ScanContext context) =>
        LookupScan(sourceId, request, context, CancellationToken.None) switch
        {
            PocoClusteredScan<T> clustered => clustered.Columnar(),
            PocoIndexScan<T> positional => positional.Columnar(),
            var rows => ((PocoIndexRowScan<T>)rows).Columnar(),
        };

    /// <summary>
    /// An as-of seek over a permutation index this table built, its bounds compared straight from the
    /// left rows' columns: a position a seek, each once, and nothing allocated for any of them. Any other
    /// index, or a bound of a type its key reads boxed, is asked as ranges instead.
    /// </summary>
    public override IColumnarScan? ColumnarSeek(
        string sourceId, ColumnarSeekRequest request, ScanContext context)
    {
        CheckProjection(sourceId, request.Projection, request.OutputSchema);
        var snapshot = Serving(sourceId, context);
        var indexes = snapshot.Indexes;
        for (var ordinal = 0; ordinal < indexes.Length; ordinal++)
        {
            if (!string.Equals(indexes[ordinal].Descriptor.Name, request.Index, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (indexes[ordinal] is not PermutationIndex<T> index || !snapshot.RandomAccess || !index.CanSeek(request.Bounds))
            {
                return null;
            }

            var shape = new IndexLookupRequest
            {
                Table = request.Table,
                Index = request.Index,
                Ranges = [],
                Projection = request.Projection,
                OutputSchema = request.OutputSchema,
                BatchSize = request.BatchSize,
            };
            return new PocoIndexScan<T>(this, snapshot, ordinal, shape, context, CancellationToken.None, request).Columnar();
        }

        return null;
    }

    public override IAsyncEnumerable<RecordBatch> Lookup(
        string sourceId, IndexLookupRequest request, ScanContext context, CancellationToken ct) =>
        LookupScan(sourceId, request, context, ct);

    private IAsyncEnumerable<RecordBatch> LookupScan(
        string sourceId, IndexLookupRequest request, ScanContext context, CancellationToken ct)
    {
        CheckProjection(sourceId, request.Projection, request.OutputSchema);

        // One capture, used for all of it (§1): the execution's pinned snapshot (F188), or the current
        // one. The index is then named by its ordinal rather than by its object, because the
        // declaration order is shape: index i of any snapshot of this table is the same declared
        // index, built over that snapshot's rows.
        var snapshot = Serving(sourceId, context);
        var indexes = snapshot.Indexes;
        var ordinal = -1;
        for (var i = 0; i < indexes.Length; i++)
        {
            if (string.Equals(indexes[i].Descriptor.Name, request.Index, StringComparison.OrdinalIgnoreCase))
            {
                ordinal = i;
                break;
            }
        }

        if (ordinal < 0)
        {
            throw new SourceContractException(
                ChalkErrorCodes.SourceContract,
                sourceId,
                Name,
                $"there is no index named '{request.Index}' on this table. Declared: "
                + (indexes.Length == 0 ? "(none)" : string.Join(", ", indexes.Select(i => i.Descriptor.Name)))
                + ".");
        }

        var index = indexes[ordinal];
        // What the catalog told the planner about this index, which for a host's is its registration's.
        var declared = _factory.DescriptorOf(snapshot, ordinal);

        foreach (var range in request.Ranges)
        {
            // D393: a range compared with keys column by column belongs to an index that declared
            // it can be searched so; every other is sent ranges of equalities and one open column.
            if (range.Lexicographic
                && (!declared.LexicographicRanges || index is not ILexicographicPocoIndex<T>))
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceContract,
                    sourceId,
                    Name,
                    $"the plan asks index '{declared.Name}' for the lexicographic range {range}, and "
                    + "the index does not declare lexicographic ranges.");
            }

            if (range.BoundedColumns > index.Descriptor.Columns.Count)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceContract,
                    sourceId,
                    Name,
                    $"a range bounds {range.BoundedColumns} key column(s) but index "
                    + $"'{index.Descriptor.Name}' has {index.Descriptor.Columns.Count}.");
            }

            if (index.Descriptor.Kind == Chalk.Ir.IndexKind.Hash && !IsEquality(range))
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceContract,
                    sourceId,
                    Name,
                    $"index '{index.Descriptor.Name}' is a hash index and answers equality only, but "
                    + $"the plan asked for the range {range}.");
            }

            // D282: a prefix range belongs to a PREFIX index and nowhere else. Every other kind is
            // sent the plain half-open range the prefix stands for, resolved before the source sees
            // it, and a PREFIX index is sent nothing but prefixes.
            if (index.Descriptor.Kind == Chalk.Ir.IndexKind.Prefix && range.Prefix is null)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceContract,
                    sourceId,
                    Name,
                    $"index '{index.Descriptor.Name}' is a prefix index and answers prefix lookups "
                    + $"only, but the plan asked for the range {range}.");
            }

            if (index.Descriptor.Kind != Chalk.Ir.IndexKind.Prefix && range.Prefix is not null)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceContract,
                    sourceId,
                    Name,
                    $"index '{index.Descriptor.Name}' is {index.Descriptor.Kind} and was asked for "
                    + $"the prefix range {range}; only a PREFIX index answers one.");
            }
        }

        // D283: a reversed lookup is a requirement rather than a hint — the plan has no sort above
        // it — so an index that cannot serve one says so here rather than answering forwards.
        if (request.Reverse)
        {
            foreach (var range in request.Ranges)
            {
                if (!declared.CanReverse(range.Upper.Count == 0)
                    || index is not IReversiblePocoIndex<T>)
                {
                    throw new SourceContractException(
                        ChalkErrorCodes.SourceContract,
                        sourceId,
                        Name,
                        $"the plan asks index '{declared.Name}' for the range {range} read "
                        + $"backwards, and the index declares reversal {declared.Reversal}.");
                }
            }

            // A window walked from its end costs what it does from its start (D283), so an index that
            // answers in positions is read backwards by position, and nothing is allocated per range.
            return index is IPositionalPocoIndex<T> && snapshot.RandomAccess
                ? new PocoIndexScan<T>(this, snapshot, ordinal, request, context, ct)
                : new PocoIndexRowScan<T>(this, snapshot, ordinal, request, context, ct);
        }

        if (index is IPositionalPocoIndex<T> && snapshot.RandomAccess)
        {
            // D257: a clustered index whose copy carries every projected column answers in slices of
            // that copy — no gather, nothing per row. A projection that reaches outside the covering
            // set takes the positional path for every column, as it does for a permutation index;
            // the mixed case is not built.
            if (index is ClusteredIndex<T> clustered && clustered.Covers(request.Projection))
            {
                return new PocoClusteredScan<T>(
                    this,
                    snapshot,
                    ordinal,
                    new PocoIndexScan<T>(this, snapshot, ordinal, request, context, ct),
                    request,
                    context);
            }

            return new PocoIndexScan<T>(this, snapshot, ordinal, request, context, ct);
        }

        return new PocoIndexRowScan<T>(this, snapshot, ordinal, request, context, ct);
    }

    private static bool IsEquality(IndexKeyRange range) =>
        range.LowerInclusive
        && range.UpperInclusive
        && range.Lower.Count == range.Upper.Count
        && range.Lower.Count > 0
        && range.Lower.Zip(range.Upper).All(pair => Equals(pair.First, pair.Second));

    private void CheckProjection(string sourceId, IReadOnlyList<int> projection, ArrowSchema outputSchema)
    {
        for (var i = 0; i < projection.Count; i++)
        {
            if (projection[i] < 0 || projection[i] >= _columns.Length)
            {
                throw new SourceContractException(
                    ChalkErrorCodes.SourceContract,
                    sourceId,
                    Name,
                    $"projection[{i}] is column {projection[i]}, but the table has {_columns.Length} columns.");
            }
        }

        // Field by field rather than schema against schema: this runs once per scan, so building the
        // schema the projection would produce — and printing every type to compare it — was 1 672 of
        // the bytes a small query's fixed cost was made of (ADR 0020 §1). The mismatch message still
        // builds both, on the path that is about to throw.
        var fields = outputSchema.FieldsList;
        var matches = fields.Count == projection.Count;
        for (var i = 0; matches && i < projection.Count; i++)
        {
            matches = ArrowTypeMapping.AreEquivalent(_columns[projection[i]].Field, fields[i]);
        }

        if (!matches)
        {
            var expected = new ArrowSchema(projection.Select(i => _columns[i].Field), metadata: null);
            throw new SourceContractException(
                ChalkErrorCodes.SourceContract,
                sourceId,
                Name,
                $"the requested output schema {ArrowTypeMapping.DescribeArrow(outputSchema)} is not the one "
                + $"this projection produces, {ArrowTypeMapping.DescribeArrow(expected)}.");
        }
    }
}

/// <summary>
/// The per-batch state every POCO scan shares: one chunk writer per projected column, rented from
/// the execution's arena and returned when the scan ends (ADR 0012).
/// </summary>
internal sealed class PocoChunkWriters<T> : IDisposable
{
    private readonly PocoTableRuntime<T> _table;
    private readonly int[] _projection;
    private readonly PocoChunkWriter<T>[] _writers;
    private ArrowSchema _schema;
    private bool _disposed;

    private PocoChunkWriters(PocoTableRuntime<T> table, IReadOnlyList<int> projection, ArrowSchema schema)
    {
        _table = table;
        _schema = schema;
        _projection = [.. projection];
        _writers = new PocoChunkWriter<T>[projection.Count];
        for (var i = 0; i < _writers.Length; i++)
        {
            _writers[i] = table.Columns[_projection[i]].CreateWriter();
        }
    }

    /// <summary>
    /// One scan's writers, from the table's pool when the last scan projected the same columns
    /// (ADR 0020 §1). The staging is always re-rented from <paramref name="arena"/>: only the
    /// objects are reused, which is the same bargain the engine's own scratch strikes (D64).
    /// </summary>
    public static PocoChunkWriters<T> Acquire(
        PocoTableRuntime<T> table, IReadOnlyList<int> projection, ArrowSchema schema, ExecutionArena arena, int capacity)
    {
        var writers = table.TakeSpareWriters(projection) ?? new PocoChunkWriters<T>(table, projection, schema);
        writers._schema = schema;
        writers._disposed = false;
        foreach (var writer in writers._writers)
        {
            writer.Acquire(arena, capacity);
        }

        return writers;
    }

    /// <summary>Whether this set was built for exactly <paramref name="projection"/>.</summary>
    public bool Projects(IReadOnlyList<int> projection)
    {
        if (projection.Count != _projection.Length)
        {
            return false;
        }

        for (var i = 0; i < _projection.Length; i++)
        {
            if (_projection[i] != projection[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A batch of consecutive rows.</summary>
    public RecordBatch Write(IReadOnlyList<T> rows, int start, int count)
    {
        // A fresh array per batch: the batch we hand over keeps this reference, and reusing it
        // would rewrite a batch the consumer still owns (§4). One array per batch, not per row.
        var arrays = new IArrowArray[_writers.Length];
        for (var i = 0; i < _writers.Length; i++)
        {
            arrays[i] = _writers[i].Write(rows, start, count);
            Check(arrays[i], i);
        }

        return new RecordBatch(_schema, arrays, count);
    }

    /// <summary>
    /// The same batch as column views into the writers' own staging — the columnar fast path of
    /// <c>15-zero-allocation-execution.md</c> §1. Nothing is copied and no Arrow object is made; the
    /// views are valid until the next batch, which is the contract the caller's slot already has.
    /// </summary>
    public void WriteView(ColumnarBatch slot, IReadOnlyList<T> rows, int start, int count)
    {
        slot.Begin(count);
        for (var i = 0; i < _writers.Length; i++)
        {
            slot.Set(i, _writers[i].WriteView(rows, start, count));
        }
    }

    /// <summary>The gather form of <see cref="WriteView(ColumnarBatch, IReadOnlyList{T}, int, int)"/>.</summary>
    public void WriteView(ColumnarBatch slot, IReadOnlyList<T> rows, int[] positions, int start, int count)
    {
        slot.Begin(count);
        for (var i = 0; i < _writers.Length; i++)
        {
            slot.Set(i, _writers[i].WriteView(rows, positions, start, count));
        }
    }

    /// <summary>A batch gathered through a position array.</summary>
    public RecordBatch Write(IReadOnlyList<T> rows, int[] positions, int start, int count)
    {
        var arrays = new IArrowArray[_writers.Length];
        for (var i = 0; i < _writers.Length; i++)
        {
            arrays[i] = _writers[i].Write(rows, positions, start, count);
            Check(arrays[i], i);
        }

        return new RecordBatch(_schema, arrays, count);
    }

    /// <summary>Returns the staging to the arena and this set of writers to the table's pool.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var writer in _writers)
        {
            writer.Release();
        }

        _table.ReturnSpareWriters(this);
    }

    [Conditional("DEBUG")]
    private void Check(IArrowArray array, int column) =>
        Debug.Assert(
            ArrowTypeMapping.DescribeArrow(array.Data.DataType)
                == ArrowTypeMapping.DescribeArrow(_schema.FieldsList[column].DataType),
            "a chunk writer produced an array of the wrong Arrow type");
}

/// <summary>
/// A scan in progress. Written by hand rather than as an <c>async</c> iterator because nothing here
/// awaits: the enumerator holds one chunk writer per projected column — whose staging it rents from
/// the scan's arena and returns when the scan ends — and hands each batch back synchronously, with no
/// state machine and no allocation per row (§5.3, ADR 0012).
/// </summary>
internal sealed class PocoScan<T> : IAsyncEnumerable<RecordBatch>
{
    private readonly PocoTableRuntime<T> _table;
    private readonly PocoTableSnapshot<T> _snapshot;

    /// <summary>The first row read: zero, or where a maintained view's last read ended (D343).</summary>
    private readonly int _from;
    private readonly IReadOnlyList<int> _projection;
    private readonly ArrowSchema _schema;
    private readonly int _batchSize;
    private readonly long? _rowGoal;
    private readonly ScanContext _context;
    private readonly CancellationToken _ct;

    public PocoScan(
        PocoTableRuntime<T> table,
        PocoTableSnapshot<T> snapshot,
        IReadOnlyList<int> projection,
        ArrowSchema schema,
        int batchSize,
        long? rowGoal,
        ScanContext context,
        CancellationToken ct,
        int from = 0)
    {
        _table = table;
        _snapshot = snapshot;
        _from = from;
        _projection = projection;
        _schema = schema;
        _batchSize = batchSize;
        _rowGoal = rowGoal;
        _context = context;
        _ct = ct;
    }

    public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        _snapshot.RandomAccess
            ? new ListEnumerator(
                _table, _snapshot, _projection, _schema, _batchSize, _rowGoal, _context, _ct, cancellationToken, _from)
            : new CollectionEnumerator(
                _table, _snapshot, _projection, _schema, _batchSize, _rowGoal, _context, _ct, cancellationToken);

    /// <summary>
    /// A scan of rows a snapshot holds, gathered by a maintained view from where a replacement took
    /// them out (design 68 §15), read as the snapshot's own would be. Built here rather than by the
    /// scan above so that a plain scan carries nothing for it.
    /// </summary>
    public static IColumnarScan Gathered(
        PocoTableRuntime<T> table,
        PocoTableSnapshot<T> snapshot,
        IReadOnlyList<T> rows,
        IReadOnlyList<int> projection,
        ArrowSchema schema,
        int batchSize,
        long? rowGoal,
        ScanContext context) =>
        new ListEnumerator(
            table, snapshot, projection, schema, batchSize, rowGoal, context, CancellationToken.None,
            CancellationToken.None, gathered: rows);

    /// <summary>The same scan as an <see cref="IColumnarScan"/>, which fills the caller's slot (§1).</summary>
    public IColumnarScan Columnar() =>
        _snapshot.RandomAccess
            ? new ListEnumerator(
                _table, _snapshot, _projection, _schema, _batchSize, _rowGoal, _context, _ct,
                CancellationToken.None, _from)
            : new CollectionEnumerator(
                _table, _snapshot, _projection, _schema, _batchSize, _rowGoal, _context, _ct,
                CancellationToken.None);

    /// <summary>The list path: batches are windows into the collection, read in place.</summary>
    private sealed class ListEnumerator : IAsyncEnumerator<RecordBatch>, IColumnarScan
    {
        private readonly ExecutionStats _stats;
        private readonly CancellationToken _scanToken;
        private readonly CancellationToken _enumerationToken;
        private readonly PocoTableSnapshot<T> _snapshot;
        private readonly IReadOnlyList<T> _rows;
        private readonly PocoChunkWriters<T> _writers;
        private readonly int _batchSize;
        private readonly long? _rowGoal;
        private readonly int _rowCount;
        private int _position;
        private int _previousBatch;
        private bool _finished;

        public ListEnumerator(
            PocoTableRuntime<T> table,
            PocoTableSnapshot<T> captured,
            IReadOnlyList<int> projection,
            ArrowSchema schema,
            int batchSize,
            long? rowGoal,
            ScanContext context,
            CancellationToken scanToken,
            CancellationToken enumerationToken,
            int from = 0,
            IReadOnlyList<T>? gathered = null)
        {
            _stats = context.Stats;
            _scanToken = scanToken;
            _enumerationToken = enumerationToken;
            _batchSize = batchSize;
            _rowGoal = rowGoal;
            _position = from;

            // No lock and no copy: this snapshot's rows are immutable for as long as this reference
            // is counted, so the batching walks a collection nothing can change under it (D260 §1).
            // The row count is the snapshot's rather than the collection's, which is what lets an
            // append share a buffer with the snapshot before it and still leave this scan its prefix.
            _snapshot = table.Lease(captured);
            _rows = gathered ?? _snapshot.Rows!;
            _rowCount = gathered?.Count ?? _snapshot.RowCount;

            try
            {
                _writers = PocoChunkWriters<T>.Acquire(
                    table, projection, schema, context.Arena, Math.Max(1, Math.Min(batchSize, _rowCount)));
            }
            catch
            {
                _snapshot.Release();
                throw;
            }

            Current = null!;
        }

        public RecordBatch Current { get; private set; }

        public ValueTask<bool> MoveNextAsync()
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished || _position >= _rowCount)
            {
                Current = null!;
                Release();
                return ValueTask.FromResult(false);
            }

            var count = Math.Min(NextBatch(), _rowCount - _position);
            Current = _writers.Write(_rows, _position, count);
            _position += count;
            _stats.AddRowsScanned(count);
            return ValueTask.FromResult(true);
        }

        public bool TryNext(ColumnarBatch batch)
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished || _position >= _rowCount)
            {
                Release();
                return false;
            }

            var count = Math.Min(NextBatch(), _rowCount - _position);
            _writers.WriteView(batch, _rows, _position, count);
            _position += count;
            _stats.AddRowsScanned(count);
            return true;
        }

        /// <summary>
        /// The ramp of <see cref="BatchRamp"/>: the batch size, unless the plan stated a row goal,
        /// in which case the first batch is about the goal and each one after it doubles.
        /// </summary>
        private int NextBatch()
        {
            _previousBatch = BatchRamp.Next(_previousBatch, _batchSize, _rowGoal);
            return _previousBatch;
        }

        /// <summary>An in-process collection is always ready, so this only ever reports the end.</summary>
        public ValueTask<bool> WaitAsync(ColumnarBatch batch, CancellationToken ct) =>
            ValueTask.FromResult(TryNext(batch));

        public ValueTask DisposeAsync()
        {
            Current = null!;
            Release();
            return default;
        }

        private void Release()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _writers.Dispose();

            // Last, and after everything of this scan's own is back: a host listening for the
            // release is being told it may reuse the rows, and it may only be told that once
            // nothing here is reading them.
            _snapshot.Release();
        }
    }

    /// <summary>
    /// The enumerate-only path (§1): rows are staged into a pooled <c>T[]</c> of one batch and the
    /// same compiled chunk writers extract from that. One array per scan, not per row.
    /// </summary>
    private sealed class CollectionEnumerator : IAsyncEnumerator<RecordBatch>, IColumnarScan
    {
        private readonly ExecutionStats _stats;
        private readonly CancellationToken _scanToken;
        private readonly CancellationToken _enumerationToken;
        private readonly PocoTableSnapshot<T> _snapshot;
        private readonly IEnumerator<T> _source;
        private readonly PocoChunkWriters<T> _writers;
        private readonly int _batchSize;
        private readonly long? _rowGoal;
        private T[] _staging;
        private int _previousBatch;
        private bool _finished;

        public CollectionEnumerator(
            PocoTableRuntime<T> table,
            PocoTableSnapshot<T> captured,
            IReadOnlyList<int> projection,
            ArrowSchema schema,
            int batchSize,
            long? rowGoal,
            ScanContext context,
            CancellationToken scanToken,
            CancellationToken enumerationToken)
        {
            _stats = context.Stats;
            _scanToken = scanToken;
            _enumerationToken = enumerationToken;
            _batchSize = batchSize;
            _rowGoal = rowGoal;
            _snapshot = table.Lease(captured);
            _source = _snapshot.Values.GetEnumerator();

            var capacity = Math.Max(1, Math.Min(batchSize, Math.Max(_snapshot.RowCount, 1)));

            // The arena rents unmanaged arrays only; a chunk of POCOs comes from the shared pool and
            // goes back cleared, so the scan retains no rows once it ends.
            _staging = ArrayPool<T>.Shared.Rent(capacity);
            try
            {
                _writers = PocoChunkWriters<T>.Acquire(table, projection, schema, context.Arena, capacity);
            }
            catch
            {
                ArrayPool<T>.Shared.Return(_staging, clearArray: true);
                _source.Dispose();
                _snapshot.Release();
                throw;
            }

            Current = null!;
        }

        public RecordBatch Current { get; private set; }

        public ValueTask<bool> MoveNextAsync()
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished)
            {
                Current = null!;
                return ValueTask.FromResult(false);
            }

            var count = 0;
            var wanted = Math.Min(NextBatch(), _staging.Length);
            while (count < wanted && _source.MoveNext())
            {
                _staging[count++] = _source.Current;
            }

            if (count == 0)
            {
                Current = null!;
                Release();
                return ValueTask.FromResult(false);
            }

            Current = _writers.Write(_staging, 0, count);
            _stats.AddRowsScanned(count);
            return ValueTask.FromResult(true);
        }

        public bool TryNext(ColumnarBatch batch)
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished)
            {
                return false;
            }

            var count = 0;
            var wanted = Math.Min(NextBatch(), _staging.Length);
            while (count < wanted && _source.MoveNext())
            {
                _staging[count++] = _source.Current;
            }

            if (count == 0)
            {
                Release();
                return false;
            }

            _writers.WriteView(batch, _staging, 0, count);
            _stats.AddRowsScanned(count);
            return true;
        }

        public ValueTask<bool> WaitAsync(ColumnarBatch batch, CancellationToken ct) =>
            ValueTask.FromResult(TryNext(batch));

        public ValueTask DisposeAsync()
        {
            Current = null!;
            Release();
            return default;
        }

        /// <summary>The ramp of <see cref="BatchRamp"/>, as the staging path takes it.</summary>
        private int NextBatch()
        {
            _previousBatch = BatchRamp.Next(_previousBatch, _batchSize, _rowGoal);
            return _previousBatch;
        }

        private void Release()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _source.Dispose();
            _writers.Dispose();
            ArrayPool<T>.Shared.Return(_staging, clearArray: true);
            _staging = [];
            _snapshot.Release();
        }
    }
}

/// <summary>
/// An index lookup over a positional index: the ranges are turned into position runs, and the same
/// compiled chunk writers gather straight out of the collection (§5). <c>RowsScanned</c> counts the
/// rows the lookup actually read, which is what makes the instrumentation assertions meaningful.
/// </summary>
internal sealed class PocoIndexScan<T> : IAsyncEnumerable<RecordBatch>
{
    private readonly PocoTableRuntime<T> _table;
    private readonly PocoTableSnapshot<T> _snapshot;
    private readonly int _ordinal;
    private readonly IndexLookupRequest _request;
    private readonly ScanContext _context;
    private readonly CancellationToken _ct;
    private readonly ColumnarSeekRequest? _seek;

    /// <param name="seek">An as-of seek's lookups, read by position in place of the ranges, or null.</param>
    public PocoIndexScan(
        PocoTableRuntime<T> table,
        PocoTableSnapshot<T> snapshot,
        int ordinal,
        IndexLookupRequest request,
        ScanContext context,
        CancellationToken ct,
        ColumnarSeekRequest? seek = null)
    {
        _table = table;
        _snapshot = snapshot;
        _ordinal = ordinal;
        _request = request;
        _context = context;
        _ct = ct;
        _seek = seek;
    }

    public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(_table, _snapshot, _ordinal, _request, _seek, _context, _ct, cancellationToken);

    /// <summary>The same lookup as an <see cref="IColumnarScan"/>, which fills the caller's slot (§1).</summary>
    public IColumnarScan Columnar() =>
        new Enumerator(_table, _snapshot, _ordinal, _request, _seek, _context, _ct, CancellationToken.None);

    private sealed class Enumerator : IAsyncEnumerator<RecordBatch>, IColumnarScan
    {
        private readonly ExecutionStats _stats;
        private readonly CancellationToken _scanToken;
        private readonly CancellationToken _enumerationToken;
        private readonly PocoTableSnapshot<T> _snapshot;
        private readonly IReadOnlyList<T> _rows;
        private readonly PocoChunkWriters<T> _writers;
        private readonly IEnumerator<int> _positions;
        private readonly ExecutionArena _arena;
        private readonly int _batchSize;
        private readonly long? _rowGoal;
        private int[] _buffer;
        private int _previousBatch;
        private bool _drained;
        private bool _finished;

        public Enumerator(
            PocoTableRuntime<T> table,
            PocoTableSnapshot<T> captured,
            int ordinal,
            IndexLookupRequest request,
            ColumnarSeekRequest? seek,
            ScanContext context,
            CancellationToken scanToken,
            CancellationToken enumerationToken)
        {
            _stats = context.Stats;
            _scanToken = scanToken;
            _enumerationToken = enumerationToken;
            _snapshot = table.Lease(captured);
            _rows = _snapshot.Rows!;
            _arena = context.Arena;
            _batchSize = request.BatchSize;
            _rowGoal = request.RowGoal;
            _positions = (seek is null
                    ? Positions(
                        (IPositionalPocoIndex<T>)_snapshot.Indexes[ordinal],
                        request.Ranges,
                        request.Reverse,
                        request.RowsPerRange,
                        _rows.Count,
                        context.Arena)
                    : Seeks((PermutationIndex<T>)_snapshot.Indexes[ordinal], seek, _rows.Count, context.Arena))
                .GetEnumerator();
            _buffer = context.Arena.Rent<int>(Math.Max(1, request.BatchSize));
            try
            {
                _writers = PocoChunkWriters<T>.Acquire(
                    table, request.Projection, request.OutputSchema, context.Arena, Math.Max(1, request.BatchSize));
            }
            catch
            {
                _arena.Return(_buffer);
                _positions.Dispose();
                _snapshot.Release();
                throw;
            }

            Current = null!;
        }

        public RecordBatch Current { get; private set; }

        public ValueTask<bool> MoveNextAsync()
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished || _drained)
            {
                Current = null!;
                Release();
                return ValueTask.FromResult(false);
            }

            var count = 0;
            var wanted = Math.Min(NextBatch(), _buffer.Length);
            while (count < wanted && _positions.MoveNext())
            {
                _buffer[count++] = _positions.Current;
            }

            if (count < wanted)
            {
                _drained = true;
            }

            if (count == 0)
            {
                Current = null!;
                Release();
                return ValueTask.FromResult(false);
            }

            Current = _writers.Write(_rows, _buffer, 0, count);
            _stats.AddRowsScanned(count);
            return ValueTask.FromResult(true);
        }

        public bool TryNext(ColumnarBatch batch)
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished || _drained)
            {
                Release();
                return false;
            }

            var count = 0;
            var wanted = Math.Min(NextBatch(), _buffer.Length);
            while (count < wanted && _positions.MoveNext())
            {
                _buffer[count++] = _positions.Current;
            }

            if (count < wanted)
            {
                _drained = true;
            }

            if (count == 0)
            {
                Release();
                return false;
            }

            _writers.WriteView(batch, _rows, _buffer, 0, count);
            _stats.AddRowsScanned(count);
            return true;
        }

        public ValueTask<bool> WaitAsync(ColumnarBatch batch, CancellationToken ct) =>
            ValueTask.FromResult(TryNext(batch));

        public ValueTask DisposeAsync()
        {
            Current = null!;
            Release();
            return default;
        }

        /// <summary>The ramp of <see cref="BatchRamp"/>, as the positional lookup takes it.</summary>
        private int NextBatch()
        {
            _previousBatch = BatchRamp.Next(_previousBatch, _batchSize, _rowGoal);
            return _previousBatch;
        }

        private void Release()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _positions.Dispose();
            _writers.Dispose();
            _arena.Return(_buffer);
            _buffer = [];
            _snapshot.Release();
        }
    }

    /// <summary>
    /// The positions of a window's ordinals, in index order or from its end: a built-in index walks its
    /// leaves (F202), and any other is asked ordinal by ordinal.
    /// </summary>
    private static IEnumerable<int> Walk(IPositionalPocoIndex<T> index, int from, int to, bool reverse)
    {
        var keys = index switch
        {
            PermutationIndex<T> permutation => permutation,
            ClusteredIndex<T> clustered => clustered.Keys,
            _ => null,
        };

        if (keys is not null)
        {
            return keys.PositionsBetween(from, to, reverse);
        }

        return Ordinals(index, from, to, reverse);

        static IEnumerable<int> Ordinals(IPositionalPocoIndex<T> index, int from, int to, bool reverse)
        {
            if (reverse)
            {
                for (var ordinal = to - 1; ordinal >= from; ordinal--)
                {
                    yield return index.GetPosition(ordinal);
                }

                yield break;
            }

            for (var ordinal = from; ordinal < to; ordinal++)
            {
                yield return index.GetPosition(ordinal);
            }
        }
    }

    /// <summary>Marks a position in the bitmap, and says whether it was not marked yet.</summary>
    private static bool Mark(ulong[] seen, int position)
    {
        ref var word = ref seen[position >> 6];
        var bit = 1UL << (position & 63);
        if ((word & bit) != 0)
        {
            return false;
        }

        word |= bit;
        return true;
    }

    /// <summary>
    /// The positions the ranges cover, each once: range by range, each in index order, or from its end
    /// for a reversed lookup (D283); only the first <paramref name="perRange"/> of each range's where a
    /// number is given (D338). The planner emits non-overlapping ranges; more than one is de-duplicated
    /// by a bitmap rented from the execution's arena, the cheap insurance §3 asks for.
    /// </summary>
    private static IEnumerable<int> Positions(
        IPositionalPocoIndex<T> index,
        IReadOnlyList<IndexKeyRange> ranges,
        bool reverse,
        int? perRange,
        int rows,
        ExecutionArena arena)
    {
        if (ranges.Count == 1)
        {
            index.GetWindow(ranges[0], out var from, out var to);
            if (reverse)
            {
                // The last rows of the window, from its end (D283).
                var stop = perRange is { } count ? Math.Max(from, to - Math.Max(count, 0)) : from;
                foreach (var position in Walk(index, stop, to, reverse: true))
                {
                    yield return position;
                }

                yield break;
            }

            foreach (var position in Walk(index, from, Limited(from, to, perRange), reverse: false))
            {
                yield return position;
            }

            yield break;
        }

        // Each position once, marked in a bitmap rented for the lookup rather than a set grown for it.
        var words = (rows + 63) / 64;
        var seen = arena.Rent<ulong>(Math.Max(1, words));
        try
        {
            Array.Clear(seen, 0, Math.Max(1, words));
            for (var r = 0; r < ranges.Count; r++)
            {
                index.GetWindow(ranges[r], out var from, out var to);
                var (first, last) = reverse
                    ? (perRange is { } count ? Math.Max(from, to - Math.Max(count, 0)) : from, to)
                    : (from, Limited(from, to, perRange));

                foreach (var position in Walk(index, first, last, reverse))
                {
                    if (Mark(seen, position))
                    {
                        yield return position;
                    }
                }
            }
        }
        finally
        {
            arena.Return(seen);
        }
    }

    /// <summary>
    /// The rows an as-of seek's lookups find: a position for each seek that finds one, each once, in the
    /// order the seeks first reach them, as the ranges they stand for would give them.
    /// </summary>
    private static IEnumerable<int> Seeks(
        PermutationIndex<T> index,
        ColumnarSeekRequest seek,
        int rows,
        ExecutionArena arena)
    {
        var words = Math.Max(1, (rows + 63) / 64);
        var seen = arena.Rent<ulong>(words);
        try
        {
            Array.Clear(seen, 0, words);
            for (var i = 0; i < seek.RowCount; i++)
            {
                var position = index.Seek(seek.Bounds, seek.Rows[i], seek.Backwards, seek.Inclusive);
                if (position < 0)
                {
                    continue;
                }

                ref var word = ref seen[position >> 6];
                var bit = 1UL << (position & 63);
                if ((word & bit) == 0)
                {
                    word |= bit;
                    yield return position;
                }
            }
        }
        finally
        {
            arena.Return(seen);
        }
    }

    /// <summary>The end of a window cut to its first <paramref name="perRange"/> rows, if a number is given.</summary>
    internal static int Limited(int from, int to, int? perRange) =>
        perRange is { } rows && to - from > rows ? from + Math.Max(rows, 0) : to;
}

/// <summary>
/// An index lookup over an index that yields rows rather than positions — a host-supplied structure,
/// or a collection that only enumerates. Rows are staged a batch at a time, exactly as the
/// enumerate-only scan does.
/// </summary>
internal sealed class PocoIndexRowScan<T> : IAsyncEnumerable<RecordBatch>
{
    private readonly PocoTableRuntime<T> _table;
    private readonly PocoTableSnapshot<T> _snapshot;
    private readonly int _ordinal;
    private readonly IndexLookupRequest _request;
    private readonly ScanContext _context;
    private readonly CancellationToken _ct;

    public PocoIndexRowScan(
        PocoTableRuntime<T> table,
        PocoTableSnapshot<T> snapshot,
        int ordinal,
        IndexLookupRequest request,
        ScanContext context,
        CancellationToken ct)
    {
        _table = table;
        _snapshot = snapshot;
        _ordinal = ordinal;
        _request = request;
        _context = context;
        _ct = ct;
    }

    public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(_table, _snapshot, _ordinal, _request, _context, _ct, cancellationToken);

    /// <summary>The same lookup as an <see cref="IColumnarScan"/>, which fills the caller's slot (§1).</summary>
    public IColumnarScan Columnar() =>
        new Enumerator(_table, _snapshot, _ordinal, _request, _context, _ct, CancellationToken.None);

    private sealed class Enumerator : IAsyncEnumerator<RecordBatch>, IColumnarScan
    {
        private readonly ExecutionStats _stats;
        private readonly CancellationToken _scanToken;
        private readonly CancellationToken _enumerationToken;
        private readonly PocoTableSnapshot<T> _snapshot;
        private readonly PocoChunkWriters<T> _writers;
        private readonly IEnumerator<T> _source;
        private readonly int _batchSize;
        private readonly long? _rowGoal;
        private T[] _staging;
        private int _previousBatch;
        private bool _finished;

        public Enumerator(
            PocoTableRuntime<T> table,
            PocoTableSnapshot<T> captured,
            int ordinal,
            IndexLookupRequest request,
            ScanContext context,
            CancellationToken scanToken,
            CancellationToken enumerationToken)
        {
            _stats = context.Stats;
            _scanToken = scanToken;
            _enumerationToken = enumerationToken;
            _batchSize = request.BatchSize;
            _rowGoal = request.RowGoal;
            _snapshot = table.Lease(captured);
            _source = Rows(_snapshot.Indexes[ordinal], request.Ranges, request.Reverse, request.RowsPerRange)
                .GetEnumerator();
            _staging = ArrayPool<T>.Shared.Rent(Math.Max(1, request.BatchSize));
            try
            {
                _writers = PocoChunkWriters<T>.Acquire(
                    table, request.Projection, request.OutputSchema, context.Arena, Math.Max(1, request.BatchSize));
            }
            catch
            {
                ArrayPool<T>.Shared.Return(_staging, clearArray: true);
                _source.Dispose();
                _snapshot.Release();
                throw;
            }

            Current = null!;
        }

        public RecordBatch Current { get; private set; }

        public ValueTask<bool> MoveNextAsync()
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished)
            {
                Current = null!;
                return ValueTask.FromResult(false);
            }

            var count = 0;
            var wanted = Math.Min(NextBatch(), _staging.Length);
            while (count < wanted && _source.MoveNext())
            {
                _staging[count++] = _source.Current;
            }

            if (count == 0)
            {
                Current = null!;
                Release();
                return ValueTask.FromResult(false);
            }

            Current = _writers.Write(_staging, 0, count);
            _stats.AddRowsScanned(count);
            return ValueTask.FromResult(true);
        }

        public bool TryNext(ColumnarBatch batch)
        {
            _scanToken.ThrowIfCancellationRequested();
            _enumerationToken.ThrowIfCancellationRequested();

            if (_finished)
            {
                return false;
            }

            var count = 0;
            var wanted = Math.Min(NextBatch(), _staging.Length);
            while (count < wanted && _source.MoveNext())
            {
                _staging[count++] = _source.Current;
            }

            if (count == 0)
            {
                Release();
                return false;
            }

            _writers.WriteView(batch, _staging, 0, count);
            _stats.AddRowsScanned(count);
            return true;
        }

        public ValueTask<bool> WaitAsync(ColumnarBatch batch, CancellationToken ct) =>
            ValueTask.FromResult(TryNext(batch));

        public ValueTask DisposeAsync()
        {
            Current = null!;
            Release();
            return default;
        }

        /// <summary>The ramp of <see cref="BatchRamp"/>, as the row-yielding lookup takes it.</summary>
        private int NextBatch()
        {
            _previousBatch = BatchRamp.Next(_previousBatch, _batchSize, _rowGoal);
            return _previousBatch;
        }

        private void Release()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _source.Dispose();
            _writers.Dispose();
            ArrayPool<T>.Shared.Return(_staging, clearArray: true);
            _staging = [];
            _snapshot.Release();
        }
    }

    /// <summary>
    /// The rows the ranges match. With more than one range the union is de-duplicated by reference
    /// where the row type allows it, and structurally otherwise — a value-typed row has no identity,
    /// so the planner's promise of non-overlapping ranges is what actually keeps this honest.
    /// </summary>
    private static IEnumerable<T> Rows(
        IPocoIndex<T> index, IReadOnlyList<IndexKeyRange> ranges, bool reverse, int? perRange)
    {
        if (ranges.Count == 1)
        {
            return Lookup(index, ranges[0], reverse, perRange);
        }

        return Deduplicated(index, ranges, reverse, perRange);
    }

    /// <summary>
    /// The rows one range matches, forwards or — where the plan asked and the index declared it —
    /// from the last to the first (D283); only the first <paramref name="perRange"/> of them where a
    /// number is given (D338), which a host's own index then stops enumerating at.
    /// </summary>
    private static IEnumerable<T> Lookup(IPocoIndex<T> index, IndexKeyRange range, bool reverse, int? perRange)
    {
        var rows = reverse && index is IReversiblePocoIndex<T> reversible
            ? reversible.LookupReversed(range)
            : index.Lookup(range);
        return perRange is { } count ? rows.Take(count) : rows;
    }

    private static IEnumerable<T> Deduplicated(
        IPocoIndex<T> index, IReadOnlyList<IndexKeyRange> ranges, bool reverse, int? perRange)
    {
        var seen = new HashSet<T>();
        foreach (var range in ranges)
        {
            foreach (var row in Lookup(index, range, reverse, perRange))
            {
                if (seen.Add(row))
                {
                    yield return row;
                }
            }
        }
    }
}

/// <summary>
/// A lookup on a clustered index whose copy carries every projected column (D257,
/// <c>docs/design/34-clustered-indexes.md</c> §4): each batch is a <em>slice</em> of the copy's
/// columns over the window the range resolves to. Nothing is gathered, nothing is encoded and
/// nothing at all is allocated per row — the copy was extracted once, at <c>Build()</c>, and the
/// views a batch carries borrow it.
/// </summary>
/// <remarks>
/// The Arrow form of the same lookup — <c>IndexLookupAsync</c>'s <see cref="RecordBatch"/> stream —
/// materialises, because an Arrow array is a materialisation by definition; it keeps the positional
/// gather it has always had and produces exactly the same rows. The slice path is the columnar one,
/// which is the publish the base table's own columns use and the one the engine takes (ADR 0036).
/// </remarks>
internal sealed class PocoClusteredScan<T> : IAsyncEnumerable<RecordBatch>
{
    private readonly PocoTableRuntime<T> _table;
    private readonly PocoTableSnapshot<T> _snapshot;
    private readonly int _ordinal;
    private readonly PocoIndexScan<T> _materialising;
    private readonly IndexLookupRequest _request;
    private readonly ScanContext _context;

    public PocoClusteredScan(
        PocoTableRuntime<T> table,
        PocoTableSnapshot<T> snapshot,
        int ordinal,
        PocoIndexScan<T> materialising,
        IndexLookupRequest request,
        ScanContext context)
    {
        _table = table;
        _snapshot = snapshot;
        _ordinal = ordinal;
        _materialising = materialising;
        _request = request;
        _context = context;
    }

    public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        _materialising.GetAsyncEnumerator(cancellationToken);

    /// <summary>The lookup as slices of the copy, filling the caller's slot (§1, §4).</summary>
    public IColumnarScan Columnar() => new Enumerator(_table, _snapshot, _ordinal, _request, _context);

    private sealed class Enumerator : IAsyncEnumerator<RecordBatch>, IColumnarScan
    {
        private readonly ExecutionStats _stats;
        private readonly PocoTableSnapshot<T> _snapshot;
        private readonly ClusteredIndex<T> _index;
        private readonly int[] _projection;
        private readonly int[] _windows;
        private readonly int _batchSize;
        private readonly long? _rowGoal;
        private int _window;
        private int _position;
        private int _previousBatch;
        private bool _finished;

        public Enumerator(
            PocoTableRuntime<T> table,
            PocoTableSnapshot<T> captured,
            int ordinal,
            IndexLookupRequest request,
            ScanContext context)
        {
            _stats = context.Stats;
            _snapshot = table.Lease(captured);
            _index = (ClusteredIndex<T>)_snapshot.Indexes[ordinal];
            _batchSize = request.BatchSize;
            _rowGoal = request.RowGoal;
            _projection = [.. request.Projection];
            _windows = Windows(_index, request.Ranges, request.RowsPerRange);
            _position = _windows.Length == 0 ? 0 : _windows[0];
            Current = null!;
        }

        public RecordBatch Current { get; private set; }

        /// <summary>
        /// The slice path fills a slot; a caller that wants Arrow objects goes through the
        /// materialising twin. Both are reached from the same scan, so this is unreachable rather
        /// than unimplemented.
        /// </summary>
        public ValueTask<bool> MoveNextAsync() =>
            throw new NotSupportedException(
                "a clustered-copy scan produces column views, not Arrow batches; enumerate the "
                + "lookup through IndexLookupAsync for those.");

        public bool TryNext(ColumnarBatch batch)
        {
            ArgumentNullException.ThrowIfNull(batch);

            while (_window < _windows.Length / 2 && _position >= _windows[(_window * 2) + 1])
            {
                _window++;
                if (_window < _windows.Length / 2)
                {
                    _position = _windows[_window * 2];
                }
            }

            if (_window >= _windows.Length / 2)
            {
                return false;
            }

            var end = _windows[(_window * 2) + 1];
            _previousBatch = BatchRamp.Next(_previousBatch, _batchSize, _rowGoal);
            var count = Math.Min(_previousBatch, end - _position);

            batch.Begin(count);
            for (var i = 0; i < _projection.Length; i++)
            {
                batch.Set(i, _index.Slice(_projection[i], _position, count));
            }

            _position += count;
            _stats.AddRowsScanned(count);
            return true;
        }

        /// <summary>An in-process copy is always ready, so this only ever reports the end.</summary>
        public ValueTask<bool> WaitAsync(ColumnarBatch batch, CancellationToken ct) =>
            ValueTask.FromResult(TryNext(batch));

        public ValueTask DisposeAsync()
        {
            Current = null!;
            if (!_finished)
            {
                _finished = true;
                _snapshot.Release();
            }

            return default;
        }

        /// <summary>
        /// The ranges as half-open ordinal windows of the copy, flattened into (from, to) pairs, each
        /// cut to its first <paramref name="perRange"/> rows where a number is given (D338). The
        /// planner emits sorted, non-overlapping ranges, but an ASOF join's seeks come in the order of
        /// its left rows, so the windows are put in order first; clipping each to where the last one
        /// ended is then the same insurance the positional path's bitmap is, done on intervals — a
        /// row is never emitted twice, and what comes out is in the index's key order, which is what
        /// the IR node promises.
        /// </summary>
        private static int[] Windows(
            ClusteredIndex<T> index, IReadOnlyList<IndexKeyRange> ranges, int? perRange)
        {
            var found = new (int From, int To)[ranges.Count];
            for (var r = 0; r < ranges.Count; r++)
            {
                index.GetWindow(ranges[r], out var from, out var to);
                found[r] = (from, PocoIndexScan<T>.Limited(from, to, perRange));
            }

            Array.Sort(found, static (a, b) => a.From.CompareTo(b.From));

            var windows = new int[ranges.Count * 2];
            var count = 0;
            var emitted = 0;
            foreach (var (start, to) in found)
            {
                var from = Math.Max(start, emitted);
                if (from >= to)
                {
                    continue;
                }

                windows[count++] = from;
                windows[count++] = to;
                emitted = to;
            }

            return count == windows.Length ? windows : windows[..count];
        }
    }
}
