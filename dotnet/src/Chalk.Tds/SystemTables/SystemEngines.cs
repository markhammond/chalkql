using Chalk.Client;
using Chalk.Data;
using Chalk.Sources;

namespace Chalk.Tds;

/// <summary>
/// The engines that answer statements about <c>sys</c>: one for each set of rights among the callers connected, made when
/// one of them first asks and let go with the last connection that used it.
/// </summary>
/// <remarks>
/// <para>
/// Callers share an engine only where they would share every answer about the catalog: where <see cref="CallerRights"/>
/// has the same policy context and the same shape of the catalog for them. So a statement one of them wrote is never in
/// an engine another set of rights uses. An engine's rows are read again when the catalog's version moves, which a refresh
/// of the host's data does too: the engine stays, since its tables are the same ones.
/// </para>
/// <para>
/// An engine here shares the host's planner. It has none of the host's sources, functions or policy, and one cannot be
/// reached from the other.
/// </para>
/// </remarks>
internal sealed class SystemEngines(ChalkDataSource host, CallerCatalog catalog) : IAsyncDisposable
{
    /// <summary>How many times a caller's rights may change while their engine is found, before the statement is refused.</summary>
    private const int Attempts = 5;

    private readonly Lock _gate = new();
    private readonly Dictionary<EngineKey, SystemEngine> _engines = [];

    /// <summary>What an engine is for: the policy context of its callers, and the shape of the catalog they see.</summary>
    private readonly record struct EngineKey(long ShapeEpoch, string Context)
    {
        public static EngineKey Of(CallerRights rights) => new(rights.ShapeEpoch, rights.Context);

        public override string ToString() => $"catalog shape {ShapeEpoch}";
    }

    /// <summary>How the statements are read: as the host's are, but for the host's own wishes on how its data is read.</summary>
    private readonly ChalkDataSourceOptions _reading = TdsServer.Reading(new ChalkDataSourceOptions
    {
        Prepare = new PrepareOptions { IncludeRedactedSql = host.Options.Prepare.IncludeRedactedSql },
    });

    /// <summary>Whether the host has a schema named <c>sys</c>. Its callers then read that one, and there are no others.</summary>
    public bool HostHasItsOwn => host.Engine.Catalog.Schemas.Any(s => s.Name.Equals(SystemRows.Sys.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The text of a statement to be answered here; null when it is the host's to run. See <see cref="SystemStatement"/>.</summary>
    public string? Read(string sql, string database) => HostHasItsOwn ? null : SystemStatement.Read(
        sql, database, name => host.Engine.Catalog.Schemas.Any(s => s.Functions.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))));

    /// <summary>A connection's hold, of nothing until its caller first asks.</summary>
    public Lease Hold() => new(this);

    /// <summary>How many engines there are.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _engines.Count;
            }
        }
    }

    /// <summary>One connection's hold on the engine its caller uses now.</summary>
    internal sealed class Lease(SystemEngines engines) : IAsyncDisposable
    {
        /// <summary>The engine for a caller as their rights are now, and what the catalog lists for them.</summary>
        public async ValueTask<(ChalkDataSource Engine, SystemRows Rows)> ForAsync(RequestContext? caller, CancellationToken ct)
        {
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                var rights = engines.RightsOf(caller);
                var engine = await HoldAsync(EngineKey.Of(rights)).ConfigureAwait(false);
                var source = await engine.SourceAsync(ct).ConfigureAwait(false);
                var rows = await engine.RowsAsync(rights, caller, ct).ConfigureAwait(false);
                if (EngineKey.Of(engines.RightsOf(caller)) == EngineKey.Of(rights))
                {
                    return (source, rows);
                }
            }

            throw new TdsRefusal("What this caller may see is changing. Send the statement again.");
        }

        private SystemEngine? Held { get; set; }

        private async ValueTask<SystemEngine> HoldAsync(EngineKey key)
        {
            if (Held?.Key == key)
            {
                return Held;
            }

            var left = Held;
            Held = engines.Take(key);
            await engines.LeaveAsync(left).ConfigureAwait(false);
            return Held;
        }

        public ValueTask DisposeAsync()
        {
            var left = Held;
            Held = null;
            return engines.LeaveAsync(left);
        }
    }

    private CallerRights RightsOf(RequestContext? caller) => catalog.RightsOf(caller);

    private SystemEngine Take(EngineKey key)
    {
        lock (_gate)
        {
            if (!_engines.TryGetValue(key, out var engine))
            {
                _engines[key] = engine = new SystemEngine(this, key);
            }

            engine.Connections++;
            return engine;
        }
    }

    private async ValueTask LeaveAsync(SystemEngine? engine)
    {
        if (engine is null)
        {
            return;
        }

        lock (_gate)
        {
            if (--engine.Connections > 0 || !_engines.Remove(engine.Key))
            {
                return;
            }
        }

        await engine.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        List<SystemEngine> left;
        lock (_gate)
        {
            left = [.. _engines.Values];
            _engines.Clear();
        }

        foreach (var engine in left)
        {
            await engine.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<ChalkDataSource> MakeAsync(CancellationToken ct)
    {
        var options = host.Engine.Options;
        var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [new SystemSource()],
                Functions = SystemFunctions.Register,
                Planner = options.Planner,
                LoggerFactory = options.LoggerFactory,
                Redaction = options.Redaction,
                // A catalog is small, and few statements of one caller's read it at once.
                Execution = new ExecutionOptions
                {
                    BatchSize = 1024,
                    TimeProvider = options.Execution.TimeProvider,
                    ArenaPoolSize = 1,
                    Arena = new ArenaOptions { RetainBytes = 1 << 20 },
                },
            },
            ct).ConfigureAwait(false);
        return engine.AsDataSource(_reading);
    }

    /// <summary>An engine, and the rows of the callers it is for. Both are made once, for whoever asks first and all who wait with them.</summary>
    private sealed class SystemEngine(SystemEngines engines, EngineKey key) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _gone = new();
        private readonly Lock _gate = new();
        private Task<ChalkDataSource>? _source;
        private (CallerRights Rights, Task<SystemRows> Read)? _rows;

        public EngineKey Key { get; } = key;

        /// <summary>How many connections use it. Read and changed under the lock of <see cref="SystemEngines"/>.</summary>
        public int Connections { get; set; }

        public Task<ChalkDataSource> SourceAsync(CancellationToken ct)
        {
            Task<ChalkDataSource> made;
            lock (_gate)
            {
                // A failure is not kept: the next statement tries again.
                made = _source = _source is { IsFaulted: false, IsCanceled: false } ? _source : Task.Run(() => engines.MakeAsync(_gone.Token), _gone.Token);
            }

            return made.WaitAsync(ct);
        }

        public Task<SystemRows> RowsAsync(CallerRights rights, RequestContext? caller, CancellationToken ct)
        {
            Task<SystemRows> read;
            lock (_gate)
            {
                if (_rows is not { } rows || rows.Rights != rights || rows.Read is { IsFaulted: true } or { IsCanceled: true })
                {
                    _rows = rows = (rights, Task.Run(() => SystemRows.ReadAsync(engines.Catalog, caller, _gone.Token), _gone.Token));
                }

                read = rows.Read;
            }

            return read.WaitAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _gone.CancelAsync().ConfigureAwait(false);
            Task<ChalkDataSource>? made;
            lock (_gate)
            {
                made = _source;
            }

            if (made is not null)
            {
                try
                {
                    var source = await made.ConfigureAwait(false);
                    await source.DisposeAsync().ConfigureAwait(false);
                    await source.Engine.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException || made.IsFaulted)
                {
                    // It never was made, and there is nothing to let go.
                }
            }

            _gone.Dispose();
        }
    }

    private CallerCatalog Catalog => catalog;
}
