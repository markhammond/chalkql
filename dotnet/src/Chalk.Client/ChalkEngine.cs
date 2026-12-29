using System.Diagnostics;
using System.Runtime.CompilerServices;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Client.Rpc;
using Chalk.Execution;
using Chalk.Ir;
using Chalk.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Client;

/// <summary>
/// SQL in, Arrow batches out. Assembles the catalog from its sources, hands statements to an
/// <see cref="IQueryPlanner"/>, and runs the plans it gets back.
/// </summary>
/// <remarks>
/// Thread-safe and reusable, as is every <see cref="PreparedQuery"/> it hands out; a
/// <see cref="QueryExecution"/> is single-use.
/// </remarks>
public sealed partial class ChalkEngine : IAsyncDisposable
{
    private readonly ChalkEngineOptions _options;
    private readonly Dictionary<string, ISourceRuntime> _sources;
    private readonly ExecutionSettings _settings;

    /// <summary>The clock every execution reads, on an engine that names one (D341); null otherwise.</summary>
    private readonly EngineClock? _engineClock;

    /// <summary>The refusals this engine has answered, by request (D330).</summary>
    private readonly RefusalMemo _refusals = new();
    private readonly ArenaPool _arenas;
    private readonly ILogger _log;


    /// <summary>The host's observer of its planning; null when it bound none.</summary>
    private readonly IPlanningObserver? _observer;

    /// <summary>Stable identity handed to every source claim for this engine instance.</summary>
    private readonly object _identity;

    /// <summary>Each source's one-time sharing handshake, cached for the life of the engine.</summary>
    private readonly SourceRegistration[] _sourceRegistrations;
    private readonly Dictionary<string, SourceRegistration>? _sharedSourceRegistrationsById;
    private readonly SourceRegistration[] _sharedSourceRegistrations;
    private readonly SharedSourceState[] _orderedSharedSourceStates;

    /// <summary>
    /// Process-wide coordination exists only for sources that explicitly report Shared. Exclusive
    /// sources never enter this table, so their refresh path remains the engine-local path.
    /// </summary>
    private static readonly ConditionalWeakTable<ISourceRuntime, SharedSourceState> SharedSources = new();
    private static long _nextSharedSourceOrder;

    /// <summary>One refresh at a time; a second caller waits rather than racing the epoch.</summary>
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly ITimer? _refreshTimer;

    private CatalogContext _catalog;
    private readonly Chalk.Sources.HostFunctionSet _functions;

    /// <summary>
    /// The shape of the catalog at <see cref="_shapeEpoch"/>, and the epoch that shape arrived at
    /// (D260 §2). Written only under the refresh lock; read through <see cref="ShapeEpoch"/>.
    /// </summary>
    private CatalogShape _shape;
    private long _shapeEpoch;

    /// <summary>
    /// The epoch a policy last moved at (<see cref="PolicyRoutes"/>): no plan from before it runs, whatever
    /// tables it reads. Written only under the refresh lock.
    /// </summary>
    private long _policyEpoch;

    /// <summary>
    /// The epoch of the last change that put plans out of use, written before anything else of it is. While the
    /// catalog is not yet at it, what is planned and what is held can be of two epochs: see <see cref="WholeAsync"/>.
    /// </summary>
    private long _changingTo;

    /// <summary>The policies the host has given since the engine was created. Written only under the refresh lock.</summary>
    private GivenPolicies _policies = GivenPolicies.None;

    /// <summary>
    /// The epoch at which each table's shape last changed (D271 (d)). Replaced wholesale under the
    /// refresh lock and never mutated in place, so a reader sees one consistent map; a table absent
    /// from it has never changed shape since the engine was created, and a table the catalog no
    /// longer declares is not in it at all — which <see cref="IsCurrent"/> reads as "stale".
    /// </summary>
    private IReadOnlyDictionary<TableKey, long> _tableShapeEpochs;

    /// <summary>
    /// The versions the engine mints and the wire keys on (D271 (a)). The instance is minted once and
    /// never changes; the shape version moves when some table's shape does and the statistics version
    /// when a refresh moves any table's numbers. The host never sees one unless it logs it.
    /// </summary>
    private readonly string _instanceId;
    private string _shapeVersion;
    private string _statisticsVersion;

    /// <summary>
    /// What this engine has actually registered on its planner connection (D271 (b)). A registration
    /// is sent only when a version is new here, and a plan answered with
    /// <see cref="PlanErrorKinds.UnknownCatalogVersion"/> registers again and retries once. Guarded by
    /// <see cref="_registering"/> rather than by the refresh lock, because the recovery path runs
    /// from a prepare and must not wait behind a refresh it does not need.
    /// </summary>
    private readonly SemaphoreSlim _registering = new(1, 1);
    private string _registeredShapeVersion = string.Empty;
    private string _registeredStatisticsVersion = string.Empty;

    private ChalkEngine(
        ChalkEngineOptions options,
        CatalogContext catalog,
        Dictionary<string, ISourceRuntime> sources,
        PlannerInfo plannerInfo,
        Chalk.Sources.HostFunctionSet functions,
        CatalogVersionState versions,
        object identity,
        SourceRegistration[] sourceRegistrations,
        SharedSourceState[] orderedSharedSourceStates)
    {
        _options = options;
        _functions = functions;
        _sources = sources;
        _identity = identity;
        _sourceRegistrations = sourceRegistrations;
        _sharedSourceRegistrations = sourceRegistrations.Where(r => r.Shared is not null).ToArray();
        _sharedSourceRegistrationsById = _sharedSourceRegistrations.Length == 0
            ? null
            : _sharedSourceRegistrations.ToDictionary(r => r.Source.SourceId, StringComparer.Ordinal);
        
        _orderedSharedSourceStates = sourceRegistrations
            .Where(static registration => registration.Shared is not null)
            .Select(static registration => registration.Shared!)
            .Distinct<SharedSourceState>(ReferenceEqualityComparer.Instance)
            .OrderBy(static state => state.Order)
            .ToArray();
        
        _catalog = catalog;
        _shape = versions.Shape;
        _shapeEpoch = catalog.Epoch;
        _tableShapeEpochs = new Dictionary<TableKey, long>();
        _instanceId = versions.InstanceId;
        _shapeVersion = versions.ShapeVersion;
        _statisticsVersion = versions.StatisticsVersion;
        _registeredShapeVersion = versions.ShapeVersion;
        _registeredStatisticsVersion = versions.StatisticsVersion;
        _plannedNumbers = versions.Shape.Statistics;
        _plannerCatalog = catalog;
        _judgedStatisticsVersion = versions.StatisticsVersion;
        PlannerInfo = plannerInfo;
        var loggers = options.LoggerFactory ?? NullLoggerFactory.Instance;
        LoggerFactory = loggers;
        _log = loggers.CreateLogger<ChalkEngine>();
        PlanningLog = loggers.CreateLogger("Chalk.Client.Planning");
        _observer = options.PlanningObserver;
        _engineClock = options.Clock is null ? null : new EngineClock();
        _settings = new ExecutionSettings
        {
            EngineClock = _engineClock,
            EngineCommits = _engineCommits,
            BatchSize = options.Execution.BatchSize,
            PlanNestingLimit = options.Planner.PlanNestingLimit,
            UseReferenceEngine = options.Execution.Engine == ExecutionEngine.Reference,
            ForceBufferedWindows =
                options.Execution.WindowExecution == WindowExecution.Buffered,
            PooledOutput = options.Execution.OutputMemory == OutputMemory.Pooled,
            OutputStrings = options.Output.Strings,
            SelectionCompactionThreshold = options.Execution.SelectionCompactionThreshold,
            ValidateBatchLifetimes = options.Execution.ValidateBatchLifetimes,
            TimeProvider = options.Execution.TimeProvider,
            SourceOptions = options.Execution.SourceOptions,
            RemotePrefetchDepth = options.Execution.RemotePrefetchDepth,
            MaxRemoteConcurrency = options.Execution.MaxRemoteConcurrency,
            CancellationGracePeriod = options.Execution.CancellationGracePeriod,
            Functions = functions,
        };
        _arenas = new ArenaPool(options.Execution.Arena, options.Execution.ArenaPoolSize)
        {
            TimeProvider = options.Execution.TimeProvider,
        };

        var arenaPoolSize = _arenas.Capacity;
        var retainBytes = options.Execution.Arena.RetainBytes;
        var worstCaseBytes = _arenas.WorstCaseBytes;
        var maxBytes = options.Execution.Arena.MaxBytes;

        LogChalkEngineReady(
            sources.Count,
            options.Execution.BatchSize,
            options.Execution.Engine,
            options.Execution.OutputMemory,
            arenaPoolSize,
            retainBytes,
            worstCaseBytes,
            maxBytes is { } max
                ? $"a budget of {max} bytes"
                : "no budget");
        
        if (options.Execution.CatalogRefreshInterval is { } interval)
        {
            if (interval <= TimeSpan.Zero)
            {
                throw new ArgumentException(
                    "CatalogRefreshInterval must be positive", nameof(options));
            }

            _refreshTimer = options.Execution.TimeProvider.CreateTimer(
                static state => ((ChalkEngine)state!).RefreshOnSchedule(), this, interval, interval);
        }
    }

    /// <summary>
    /// The catalog assembled from the sources, as of the current epoch. Replaced wholesale by
    /// <see cref="RefreshCatalogAsync"/>; a plan is only ever valid for the epoch it was planned against.
    /// </summary>
    public CatalogContext Catalog => Volatile.Read(ref _catalog);

    /// <summary>
    /// The ULID a planner keeps this engine's catalog and statistics under, minted for this engine alone
    /// (D271 (a), F269): for a test that addresses the engine's registration itself.
    /// </summary>
    internal string InstanceId => _instanceId;

    /// <summary>
    /// The epoch at which the catalog's <em>shape</em> last changed (D260 §2). A plan is stale when
    /// it was planned before this, and current otherwise — so a refresh that only moved rows or
    /// statistics leaves every prepared query valid, and one that added a column strands them as it
    /// always has (D86).
    /// </summary>
    public long ShapeEpoch => Volatile.Read(ref _shapeEpoch);

    /// <summary>What the planner said about itself when the engine was created.</summary>
    public PlannerInfo PlannerInfo { get; }

    /// <summary>This engine's rule for a bound value: its converters, then D317's exact rule.</summary>
    internal ValueBinding Binding { get; private init; } = ValueBinding.None;

    /// <summary>
    /// Describes every source, assembles and validates the catalog, checks the planner speaks a
    /// compatible IR version, and registers the catalog. Any failure means no engine.
    /// </summary>
    public static async ValueTask<ChalkEngine> CreateAsync(
        ChalkEngineOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var held = ChalkCatalog.Of(options);

        if (options.Execution.BatchSize < 1)
        {
            throw new ArgumentException("BatchSize must be at least 1", nameof(options));
        }

        // D339: the clock is a parameter's name as a statement writes it after its '@'.
        if (options.Clock is { } clock
            && (clock.Length == 0 || clock[0] == '@' || !clock.All(c => char.IsLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException(
                $"Clock names '{clock}', and a clock is named as a parameter is, after its '@': "
                + "letters, digits and underscores, such as \"now\".",
                nameof(options));
        }

        // D244: a host that accepts no layout accepts no STRING column, which is not a query this
        // engine could ever answer. Refused here rather than at the first prepare that has one.
        if (options.Output.Strings is not (
            Chalk.Sources.StringLayouts.Utf8
            or Chalk.Sources.StringLayouts.Utf8View
            or Chalk.Sources.StringLayouts.Any))
        {
            throw new ArgumentException(
                $"Output.Strings names no acceptable layout ({(int)options.Output.Strings}); "
                + "name Utf8, Utf8View, or both (Any)",
                nameof(options));
        }

        // D323: two converters for one type, or one for a type no value's runtime type is, can only
        // ever be a mistake. Refused before a source is claimed.
        var binding = new ValueBinding(options.BindingConverters);

        var identity = new object();
        var claimed = new List<SourceRegistration>(held.Count);

        // Engines may share a planner client; it is disposed with the last of them (F290).
        PlannerLeases.Acquire(options.Planner);

        try
        {
            var sources = new Dictionary<string, ISourceRuntime>(StringComparer.Ordinal);
            foreach (var (_, source) in held)
            {
                if (!sources.TryAdd(source.SourceId, source))
                {
                    throw new ArgumentException(
                        $"two sources share the id '{source.SourceId}'; source ids identify a schema's runtime "
                        + "and must be unique",
                        nameof(options));
                }

                claimed.Add(ClaimSource(source, identity));
            }

            var sourceRegistrations = claimed.ToArray();
            var sharedSourceStates = sourceRegistrations
                .Where(r => r.Shared is not null)
                .Select(r => r.Shared!)
                .OrderBy(s => s.Order)
                .ToArray();

            using var sharedLease = await AcquireSharedSourcesAsync(sharedSourceStates, ct).ConfigureAwait(false);

            var schemas = new List<SchemaDescriptor>(sourceRegistrations.Length);
            for (var i = 0; i < sourceRegistrations.Length; i++)
            {
                schemas.Add(In(held[i].Catalog, sourceRegistrations[i].Source.DescribeSchema()));
            }

            // The engine's instance version (D271 (a)): a ULID minted for this engine alone, unique
            // across engines and restarts, under which a planner keeps its catalog and statistics apart
            // from every other engine's, however the engines are named (F269). The catalog's name, which
            // plans carry, is the host's when it gave one — a test, a corpus recording, anything that
            // needs the same name in two processes — and the instance version otherwise.
            var instanceId = CatalogVersions.Mint();
            var contextId = string.IsNullOrEmpty(options.ContextId) ? instanceId : options.ContextId;

            var catalog = WithJoinPolicy(
                new CatalogContext
                {
                    ContextId = contextId,
                    Epoch = 1,
                    Schemas = schemas,
                    Associations = options.Associations,
                },
                options.JoinPolicy);
            CatalogValidator.Validate(catalog);

            var functions = HostFunctions.Build(options.Functions);
            HostFunctions.CheckCatalog(catalog, functions);

            var info = await options.Planner.GetInfoAsync(ct).ConfigureAwait(false);
            if (!info.Serves(IrVersion.Current))
            {
                throw new IrVersionMismatchException(
                    info.MaxIrVersion,
                    IrVersion.Current,
                    $"The planner serves IR versions {info.MinIrVersion}..{info.MaxIrVersion}.");
            }

            // D256: a source's dialect the planner does not recognise is refused at RegisterCatalog
            // anyway (the sidecar remains the authority — this is not a second, independent policy),
            // but a name a host mistyped is cheaper to report here, naming the source, before the round
            // trip. Only when GetInfo reported a real list (D248): a recorded planner's is empty (D250)
            // because it never asked a sidecar anything, and there is nothing honest to check against.
            if (info.Dialects.Count > 0)
            {
                foreach (var schema in catalog.Schemas)
                {
                    var dialect = schema.DialectProfile.Dialect;
                    if (!string.IsNullOrEmpty(dialect) && !DialectIsAccepted(dialect, info.Dialects))
                    {
                        throw new CatalogValidationException(
                            ChalkErrorCodes.InvalidCapabilities,
                            $"schemas ({schema.SourceId})",
                            $"dialect '{dialect}' is not one of the presets this planner accepts: "
                            + string.Join(", ", info.Dialects.Select(d => d.Name))
                            + ". Leave it empty for ANSI.");
                    }
                }
            }

            // D318: the same for a profile's conformance and libraries, which are names the sidecar
            // either has or refuses; checked here only against a list GetInfo actually reported.
            foreach (var schema in catalog.Schemas)
            {
                var profile = schema.DialectProfile;
                if (profile.Conformance is { } conformance && Unknown(conformance.Name, info.Conformances.Select(c => c.Name)))
                {
                    throw new CatalogValidationException(
                        ChalkErrorCodes.InvalidCapabilities,
                        $"schemas ({schema.SourceId})",
                        $"conformance '{conformance}' is not a level this planner accepts: "
                        + string.Join(", ", info.Conformances) + ".");
                }

                foreach (var library in profile.Libraries)
                {
                    if (Unknown(library.Name, info.Libraries.Select(l => l.Name)))
                    {
                        throw new CatalogValidationException(
                            ChalkErrorCodes.InvalidCapabilities,
                            $"schemas ({schema.SourceId})",
                            $"library '{library}' is not one this planner has: " + string.Join(", ", info.Libraries) + ".");
                    }
                }
            }

            // Registered once, under the versions this engine mints — not once per prepare, as it was
            // before D271 (b). The shape goes first and the numbers follow on their own version; a plan
            // names both, and the planner joins them.
            var shape = CatalogShape.Of(catalog);
            var versions = new CatalogVersionState(
                instanceId, shape, CatalogVersions.Mint(), CatalogVersions.Mint());
            await options.Planner.RegisterCatalogAsync(
                new CatalogRegistration
                {
                    Catalog = catalog,
                    InstanceId = versions.InstanceId,
                    ShapeVersion = versions.ShapeVersion,
                },
                ct).ConfigureAwait(false);
            await options.Planner.RegisterStatisticsAsync(
                StatisticsFor(catalog, versions.InstanceId, versions.StatisticsVersion, tables: null),
                ct).ConfigureAwait(false);

            var engine = new ChalkEngine(
                options,
                catalog,
                sources,
                info,
                functions,
                versions,
                identity,
                sourceRegistrations,
                sharedSourceStates)
            {
                Binding = binding,
            };
            engine.CaptureSharedRevisions();
            return engine;
        }
        catch
        {
            ReleaseClaims(claimed, identity);
            PlannerLeases.Release(options.Planner, retire: false);
            throw;
        }
    }
    
    /// <summary>A source's schema, in the catalog the host put the source in.</summary>
    private static SchemaDescriptor In(string catalog, SchemaDescriptor schema) =>
        schema.Catalog == catalog ? schema : schema.In(catalog);

    private static async ValueTask<SharedSourceLease?> AcquireSharedSourcesAsync(
        IEnumerable<SharedSourceState> sourceStates,
        CancellationToken ct)
    {
        var states = sourceStates
            .Distinct<SharedSourceState>(ReferenceEqualityComparer.Instance)
            .OrderBy(static state => state.Order)
            .ToArray();

        if (states.Length == 0)
        {
            return null;
        }

        var acquired = 0;

        try
        {
#if DEBUG
            for (var i = 1; i < states.Length; i++)
            {
                Debug.Assert(states[i - 1].Order < states[i].Order);
            }
#endif
            
            for (; acquired < states.Length; acquired++)
            {
                await states[acquired]
                    .Refresh
                    .WaitAsync(ct)
                    .ConfigureAwait(false);
            }

            return new SharedSourceLease(states);
        }
        catch
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                states[i].Refresh.Release();
            }

            throw;
        }
    }
    

    /// <summary>The versions an engine is created with, so the constructor takes one argument.</summary>
    private readonly record struct CatalogVersionState(
        string InstanceId, CatalogShape Shape, string ShapeVersion, string StatisticsVersion);

    private sealed class SourceRegistration
    {
        private long _observedRevision;
        private long _observedShapeRevision;

        internal SourceRegistration(ISourceRuntime source, SharedSourceState? shared)
        {
            Source = source;
            Shared = shared;
        }

        internal ISourceRuntime Source { get; }
        internal SharedSourceState? Shared { get; }
        internal long ObservedRevision => Volatile.Read(ref _observedRevision);
        internal long ObservedShapeRevision => Volatile.Read(ref _observedShapeRevision);

        internal void Observe()
        {
            if (Shared is not { } shared)
            {
                return;
            }

            Volatile.Write(ref _observedShapeRevision, shared.ShapeRevision);
            Volatile.Write(ref _observedRevision, shared.Revision);
        }
    }

    private sealed class SharedSourceState(long order)
    {
        private long _revision;
        private long _shapeRevision;

        internal long Order { get; } = order;
        internal SemaphoreSlim Refresh { get; } = new(1, 1);
        internal long Revision => Volatile.Read(ref _revision);
        internal long ShapeRevision => Volatile.Read(ref _shapeRevision);

        internal void Changed(bool shapeMayHaveChanged)
        {
            if (shapeMayHaveChanged)
            {
                Interlocked.Increment(ref _shapeRevision);
            }

            Interlocked.Increment(ref _revision);
        }
    }

    private sealed class SharedSourceLease : IDisposable
    {
        private SharedSourceState[]? _states;

        internal SharedSourceLease(SharedSourceState[] states)
        {
            _states = states;
        }

        public void Dispose()
        {
            var states = Interlocked.Exchange(ref _states, null);
            if (states is null)
            {
                return;
            }

            for (var i = states.Length - 1; i >= 0; i--)
            {
                states[i].Refresh.Release();
            }
        }
    }

    private static SourceRegistration ClaimSource(ISourceRuntime source, object identity)
    {
        if (!source.TryClaimEngine(identity, out var mode))
        {
            throw new InvalidOperationException(
                $"source '{source.SourceId}' is exclusive and is already claimed by another ChalkEngine.");
        }

        try
        {
            return mode switch
            {
                SourceSharing.Exclusive => new SourceRegistration(source, shared: null),
                SourceSharing.Shared => new SourceRegistration(
                    source,
                    SharedSources.GetValue(
                        source,
                        static _ => new SharedSourceState(
                            Interlocked.Increment(ref _nextSharedSourceOrder)))),
                _ => throw new InvalidOperationException(
                    $"source '{source.SourceId}' returned unsupported sharing mode '{mode}'."),
            };
        }
        catch
        {
            source.ReleaseEngine(identity);
            throw;
        }
    }

    private static void ReleaseClaims(IReadOnlyList<SourceRegistration> registrations, object identity)
    {
        for (var i = registrations.Count - 1; i >= 0; i--)
        {
            registrations[i].Source.ReleaseEngine(identity);
        }
    }

    private async ValueTask<SharedSourceLease?> AcquireSharedSourcesAsync(
        CancellationToken ct)
    {
        var states = _orderedSharedSourceStates;

        if (states.Length == 0)
        {
            return null;
        }

        var acquired = 0;
        try
        {
            for (; acquired < states.Length; acquired++)
            {
                await states[acquired].Refresh.WaitAsync(ct).ConfigureAwait(false);
            }

            return new SharedSourceLease(states);
        }
        catch
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                states[i].Refresh.Release();
            }

            throw;
        }
    }

    private void CaptureSharedRevisions()
    {
        for (var i = 0; i < _sharedSourceRegistrations.Length; i++)
        {
            _sharedSourceRegistrations[i].Observe();
        }
    }

    private bool SharedCatalogCurrent()
    {
        for (var i = 0; i < _sharedSourceRegistrations.Length; i++)
        {
            var registration = _sharedSourceRegistrations[i];
            if (registration.ObservedRevision != registration.Shared!.Revision)
            {
                return false;
            }
        }

        return true;
    }

    private bool SharedShapesCurrent()
    {
        for (var i = 0; i < _sharedSourceRegistrations.Length; i++)
        {
            var registration = _sharedSourceRegistrations[i];
            if (registration.ObservedShapeRevision != registration.Shared!.ShapeRevision)
            {
                return false;
            }
        }

        return true;
    }

    private bool SharedShapeCurrent(string sourceId) =>
        _sharedSourceRegistrationsById is null
        || !_sharedSourceRegistrationsById.TryGetValue(sourceId, out var registration)
        || registration.ObservedShapeRevision == registration.Shared!.ShapeRevision;

    private async ValueTask EnsureSharedCatalogCurrentAsync(CancellationToken ct)
    {
        // The exclusive-only fast path: no CWT access, no global semaphore and no catalogue work.
        if (_sharedSourceRegistrations.Length == 0 || SharedCatalogCurrent())
        {
            return;
        }

        await _refreshing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another prepare on this engine may have repaired the catalogue while this caller waited.
            if (SharedCatalogCurrent())
            {
                return;
            }

            using var shared = await AcquireSharedSourcesAsync(ct).ConfigureAwait(false);
            
            // The shared source is already current: another engine performed the source refresh.
            // Re-publish only this engine's catalogue; do not invoke RefreshAsync on the source again.
            BeginChanges();
            try
            {
                await PublishAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                EndChanges();
            }

            CaptureSharedRevisions();
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>
    /// The statistics message for <paramref name="tables"/>, or for every table when it is null
    /// (D271 (c)). Row counts, their kind and every column's statistics travel here and nowhere else;
    /// what the shape registration carries is the shape.
    /// </summary>
    private static StatisticsRegistration StatisticsFor(
        CatalogContext catalog,
        string instanceId,
        string statisticsVersion,
        IReadOnlyCollection<TableKey>? tables)
    {
        var updates = new List<TableStatisticsUpdate>();
        foreach (var schema in catalog.Schemas)
        {
            foreach (var table in schema.Tables)
            {
                if (tables is not null
                    && !tables.Contains(new TableKey(schema.SourceId, schema.Name, table.Name)))
                {
                    continue;
                }

                var columns = new List<ColumnStatisticsUpdate>();
                foreach (var column in table.Columns)
                {
                    if (Chalk.Catalog.CatalogSerialization.ToProto(column.Statistics, column.Type)
                        is { } statistics)
                    {
                        columns.Add(new ColumnStatisticsUpdate
                        {
                            Column = column.Name,
                            Statistics = statistics,
                        });
                    }
                }

                updates.Add(new TableStatisticsUpdate
                {
                    Schema = schema.Name,
                    Table = table.Name,
                    RowCount = table.RowCount,
                    RowCountKind = table.RowCountKind,
                    Columns = columns,
                });
            }
        }

        return new StatisticsRegistration
        {
            InstanceId = instanceId,
            StatisticsVersion = statisticsVersion,
            Tables = updates,
        };
    }

    /// <summary>
    /// Whether <paramref name="name"/> is missing from a list GetInfo reported (D318). A recorded
    /// planner reports none (D250), and an empty list refuses nothing.
    /// </summary>
    private static bool Unknown(string name, IEnumerable<string> known)
    {
        var names = known.ToList();
        return names.Count > 0 && !names.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>
    /// A statement's conformance and libraries, refused here when the planner said it has no such
    /// name (D318) — naming the option, before the round trip. The sidecar refuses them anyway.
    /// </summary>
    private void CheckVocabulary(PrepareOptions options)
    {
        if (Unknown(options.Conformance.Name, PlannerInfo.Conformances.Select(c => c.Name)))
        {
            throw new ArgumentException(
                $"PrepareOptions.Conformance '{options.Conformance}' is not a level this planner accepts: "
                + string.Join(", ", PlannerInfo.Conformances) + ".",
                nameof(options));
        }

        foreach (var library in options.Libraries)
        {
            if (Unknown(library.Name, PlannerInfo.Libraries.Select(l => l.Name)))
            {
                throw new ArgumentException(
                    $"PrepareOptions.Libraries names '{library}', which is not a library this planner has: "
                    + string.Join(", ", PlannerInfo.Libraries) + ".",
                    nameof(options));
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="name"/> is <paramref name="dialects"/>' own name for a preset or one
    /// of its aliases, matched the way <c>SourceDialects.of</c> matches a <c>DatabaseProduct</c>
    /// (D249): case-insensitively, <c>-</c> and <c>_</c> interchangeable.
    /// </summary>
    private static bool DialectIsAccepted(string name, IReadOnlyList<DialectInfo> dialects)
    {
        var normalized = Normalize(name);
        return dialects.Any(
            d => Normalize(d.Name) == normalized || d.Aliases.Any(alias => Normalize(alias) == normalized));

        static string Normalize(string value) => value.Replace('-', '_').ToLowerInvariant();
    }

    /// <summary>
    /// Plans and compiles a statement. Deliberately naive in M1: the catalog is re-registered on every
    /// call and nothing is cached (that is M3). Every "unsupported" surfaces here rather than
    /// mid-stream, because the plan is compiled eagerly.
    /// </summary>
    public ValueTask<PreparedQuery> PrepareAsync(
        string sql, PrepareOptions? options = null, CancellationToken ct = default) =>
        PrepareAsync(sql, context: null, options, ct);

    /// <summary>
    /// The same, saying what this statement's parameters are expected to be worth so the planner can
    /// estimate a predicate against one instead of guessing at it (D284).
    /// </summary>
    /// <param name="parameterValueHints">
    /// A list by ordinal, a dictionary or an anonymous object or POCO by name, <b>sparse</b>: null
    /// hints nothing about a parameter and <see cref="DBNull.Value"/> says SQL NULL is expected. At
    /// execution null binds SQL NULL, so the two read null differently; a planning API needs three
    /// states where a binding API needs two. Equivalent to
    /// <see cref="PrepareOptions.ParameterValueHints"/>, which is the one mechanism underneath.
    /// </param>
    /// <remarks>
    /// A hint informs an estimate and never a truth: the rows are the rows whatever is hinted, and
    /// the values bound at execution need not resemble the hints. A list parameter hinted with a typical
    /// list has one plan for a list of any length.
    /// </remarks>
    public ValueTask<PreparedQuery> PrepareAsync(
        string sql,
        object? parameterValueHints,
        PrepareOptions? options = null,
        CancellationToken ct = default) =>
        PrepareAsync(sql, context: null, options, parameterValueHints, PrepareReason.Host, ct);

    /// <summary>
    /// Plans and compiles a statement with an execution context, which is the primary binding mode:
    /// the planner folds every scalar and every small list into constants, so the plan is the one this
    /// principal gets and its digest differs from another principal's.
    /// </summary>
    public async ValueTask<IReadOnlyList<Google.Protobuf.WellKnownTypes.Any>> PlanExtensionsAsync(
        string sql,
        RequestContext? context = null,
        PrepareOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        options ??= new PrepareOptions();
        context = context?.Bound(Binding);

        var rewriter = ParameterRewriter.Parse(sql, options.Dialect);
        ParameterBinder.CheckDeclared(rewriter.Parameters, rewriter.Style, options.ParameterTypes);
        var rendered = rewriter.Render(rewriter.PrepareShape());
        var result = await PlanAsync(
            rendered.Sql, ParameterBinder.ForPlaceholders(options, rewriter.Parameters, rendered.Slots), context, ct)
            .ConfigureAwait(false);
        return result.Extensions;
    }

    public ValueTask<PreparedQuery> PrepareAsync(
        string sql,
        RequestContext? context,
        PrepareOptions? options = null,
        CancellationToken ct = default) =>
        PrepareAsync(sql, context, options, parameterValueHints: null, PrepareReason.Host, ct);

    /// <summary>
    /// A statement a view prepares again in place of its own, as the host would, with the context its
    /// own was prepared with, for <paramref name="reason"/>: so a host observing the engine's planning
    /// hears why.
    /// </summary>
    internal ValueTask<PreparedQuery> PrepareAgainAsync(
        string sql, RequestContext? context, PrepareOptions options, PrepareReason reason, CancellationToken ct) =>
        PrepareAsync(sql, context, options, parameterValueHints: null, reason, ct);

    /// <summary>
    /// A statement prepared to run once with <paramref name="parameters"/>, so planned with its optional
    /// values' tests answered from the start, where another prepare plans for every value and leaves the
    /// first run to ask for that plan (F492). A statement whose text is wanted redacted is prepared as
    /// any other, since the text is that of the plan prepared; and so is one the planner refuses, whose
    /// refusal then points into the statement as it is written.
    /// </summary>
    private async ValueTask<PreparedQuery> PrepareOnceAsync(string sql, object? parameters, CancellationToken ct)
    {
        if (parameters is not null
            && !_options.Redaction.IncludeRedactedSql
            && !string.IsNullOrWhiteSpace(sql)
            && ParameterRewriter.Parse(sql) is var rewriter
            && ParameterBinder.Once(rewriter.Parameters, parameters) is { } values)
        {
            // Every value is given, the clock's too where the statement has one.
            int[] shape = [.. rewriter.PrepareShape()];
            if (ParameterBinder.Answered(rewriter.Parameters, values, shape, Binding, clockParameter: -1) is { } answered)
            {
                try
                {
                    return await PrepareAsync(sql, null, null, null, PrepareReason.Host, ct, answered).ConfigureAwait(false);
                }
                catch (Exception refused) when (refused is PlanningException or RecordedPlanMissingException)
                {
                    // Prepared as any other statement below, which refuses it in the host's own terms.
                }
            }
        }

        return await PrepareAsync(sql, options: null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The one prepare underneath all of them. <paramref name="parameterValueHints"/> is what the
    /// hint overload passed; null falls back to the options', which is the same mechanism (D284).
    /// <paramref name="answered"/> is the shape of the one run a statement is prepared for; null for any
    /// other, whose shape is the statement's own.
    /// </summary>
    private ValueTask<PreparedQuery> PrepareAsync(
        string sql,
        RequestContext? context,
        PrepareOptions? options,
        object? parameterValueHints,
        PrepareReason reason,
        CancellationToken ct,
        int[]? answered = null) =>
        ChalkTelemetry.Listening
            ? PrepareObservedAsync(sql, context, options, parameterValueHints, reason, answered, ct)
            : PrepareCoreAsync(sql, context, options, parameterValueHints, reason, answered, ct);

    private async ValueTask<PreparedQuery> PrepareObservedAsync(
        string sql,
        RequestContext? context,
        PrepareOptions? options,
        object? parameterValueHints,
        PrepareReason reason,
        int[]? answered,
        CancellationToken ct)
    {
        // A span for the prepare, and its duration, where a listener asks (D380).
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var activity = ChalkTelemetry.Start(ChalkTelemetry.Prepare);
        try
        {
            var prepared = await PrepareCoreAsync(sql, context, options, parameterValueHints, reason, answered, ct)
                .ConfigureAwait(false);
            ChalkTelemetry.Prepared(activity, started, prepared.PlanDigest, prepared.RedactedSql);
            return prepared;
        }
        catch (Exception failure)
        {
            ChalkTelemetry.Failed(activity, ChalkTelemetry.Prepare, started, failure);
            throw;
        }
    }

    /// <summary>
    /// A statement planned, and planned again where a refresh put its plan out of use before it was finished: one
    /// that changed a policy, or the shape of a table it reads. Each turn is owed to another such refresh.
    /// </summary>
    private async ValueTask<PreparedQuery> PrepareCoreAsync(
        string sql,
        RequestContext? context,
        PrepareOptions? options,
        object? parameterValueHints,
        PrepareReason reason,
        int[]? answered,
        CancellationToken ct)
    {
        while (true)
        {
            var epoch = Catalog.Epoch;
            try
            {
                return await PrepareOnceAsync(sql, context, options, parameterValueHints, reason, answered, ct)
                    .ConfigureAwait(false);
            }
            catch (StalePlanException)
            {
                if (!await MovedPastAsync(epoch, ct).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// Whether the engine has gone on from <paramref name="epoch"/>, so that what was out of use there is worth
    /// planning again; false where nothing changed, and it would be out of use again.
    /// </summary>
    internal async ValueTask<bool> MovedPastAsync(long epoch, CancellationToken ct)
    {
        await WholeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Catalog.Epoch != epoch;
    }

    /// <summary>
    /// Completes when no change is part-way through. Part-way, plans are out of use already and the planner makes
    /// new ones, while the catalog is still the old one. What is left of the change then is a few writes, which
    /// nothing interrupts.
    /// </summary>
    private async ValueTask WholeAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _changingTo) > Catalog.Epoch)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    /// <summary>For tests: called part-way through a change, before the engine has its new catalog.</summary>
    internal Action? BeforeCatalog { get; set; }

    private async ValueTask<PreparedQuery> PrepareOnceAsync(
        string sql,
        RequestContext? context,
        PrepareOptions? options,
        object? parameterValueHints,
        PrepareReason reason,
        int[]? answered,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        options ??= new PrepareOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.PlanCacheSize);
        if (context is not null && context.FoldMaxRows < 0)
        {
            throw new ArgumentException(
                "RequestContext.FoldMaxRows is negative; 0 means the planner's default of "
                + $"{RequestContext.DefaultFoldMaxRows}.",
                nameof(context));
        }

        // The values the planner folds are held to the rule a parameter is (D317, D323, F160), here,
        // at the call that binds them — and the prepared query keeps the bound copy.
        context = context?.Bound(Binding);

        var rewriter = ParameterRewriter.Parse(sql, options.Dialect);

        // What the caller expects each parameter to be worth, resolved against this statement's own
        // parameters (D284). Every refusal — an unknown name, an empty list, a value with no IR type —
        // happens here, before anything is sent. A list expected is a list planned at its length (D409).
        var expected = ParameterBinder.Expected(rewriter.Parameters, parameterValueHints ?? options.ParameterValueHints);
        var shape = answered ?? ParameterBinder.PrepareShape(rewriter, expected);
        var rendered = rewriter.Render(shape);

        // Declared types are one per parameter, a name written twice counted once (F307); the planner
        // takes one per placeholder, so each rendering repeats them where it repeats a parameter.
        ParameterBinder.CheckDeclared(rewriter.Parameters, rewriter.Style, options.ParameterTypes);

        // The same, expanded to the placeholders the planner numbers.
        var hints = ParameterBinder.ResolveHints(rewriter.Parameters, rendered.Slots, expected);

        PlanResult result;
        try
        {
            result = await PlanAsync(
                rendered.Sql, ParameterBinder.ForPlaceholders(options, rewriter.Parameters, rendered.Slots), context, hints, ct)
                .ConfigureAwait(false);
        }
        catch (PlanningException refusal)
            when ((Untyped(refusal, rewriter, rendered, options.Dialect) ?? ListAsOneValue(refusal, rewriter, rendered, options.Dialect)) is { } named)
        {
            throw named;
        }

        // A list is planned with one element, which can read as at most one row. Asked about total
        // ordering, the statement is judged as planned for a list of several values as well, so the
        // verdict holds for every list a run binds and nothing is refused mid-read (design 86 §8 n).
        var totalOrdering = result.TotalOrdering;
        if (options.TotalOrdering != TotalOrderingPolicy.Off && shape.Contains(1))
        {
            var several = rewriter.Render([.. shape.Select(length => length == 1 ? 2 : length)]);
            var judged = await PlanAsync(
                    several.Sql, ParameterBinder.ForPlaceholders(options, rewriter.Parameters, several.Slots), context, ct)
                .ConfigureAwait(false);
            totalOrdering = judged.TotalOrdering;
        }

        var compiled = await CompileAsync(result.Plan, options, context, ct).ConfigureAwait(false);

        // A result read by key names its key among the result's columns, as a view's key must.
        if (options.ResultKey is { } resultKey)
        {
            var columns = compiled.OutputSchema.FieldsList.Select(f => f.Name).ToList();
            foreach (var name in resultKey)
            {
                if (!columns.Any(column => string.Equals(column, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException(
                        $"PrepareOptions.ResultKey names '{name}', which is not a column of the result. Its columns are: "
                        + string.Join(", ", columns) + ".",
                        nameof(options));
                }
            }
        }

        var prepared = new PreparedQuery(
            this, sql, rewriter, options, result, compiled, shape, rendered, context, hints, totalOrdering);
        _log.LogTrace(
            "prepared {Digest:x16} ({Pushdown}) in {Micros}us: {Sql}",
            result.PlanDigest,
            options.Pushdown,
            result.Stats.TotalMicros,
            sql);
        if (_observer is not null)
        {
            Observe(new StatementPrepared(
                prepared.LogicalDigest, result.PlanDigest, reason, System.Diagnostics.Stopwatch.GetElapsedTime(started)));
        }

        return prepared;
    }

    /// <summary>
    /// A planner's refusal of a parameter that nothing beside it gives a type, as in <c>SELECT @level AS
    /// level</c>, said again naming the parameter as the statement writes it; null for any other.
    /// </summary>
    private static PlanningException? Untyped(
        PlanningException refusal, ParameterRewriter rewriter, RenderedStatement rendered, StatementDialect dialect)
    {
        if (rewriter.Style is not (ParameterStyle.Named or ParameterStyle.Ordinal)
            || refusal.Position is not { Line: > 0 } position)
        {
            return null;
        }

        // Refused where it stands, or, where the call around it was asked for its type first, as that
        // call's operand of no type: Cannot apply 'ABS' to arguments of type 'ABS(<UNKNOWN>)'.
        var placeholder =
            refusal.Message.Contains("Illegal use of dynamic parameter", StringComparison.Ordinal)
                ? ParameterRewriter.PlaceholderAt(rendered.Sql, position.Line, position.Column, dialect)
                : refusal.Message.Contains("<UNKNOWN>", StringComparison.Ordinal)
                    ? ParameterRewriter.PlaceholderWithin(rendered.Sql, position, dialect)
                    : -1;
        if (placeholder < 0 || placeholder >= rendered.Slots.Count)
        {
            return null;
        }

        // `@ctx` spelled in a statement is a context reference, refused as one, not a value to type.
        var parameter = rewriter.Parameters[rendered.Slots[placeholder].ParameterIndex];
        if (string.Equals(parameter.Name, "ctx", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new PlanningException(
            refusal.Violations,
            $"Illegal use of dynamic parameter: {parameter} has nothing beside it to give it a type. Write "
            + $"CAST({parameter} AS DOUBLE), say, or declare its type in PrepareOptions.ParameterTypes.",
            position,
            planningState: null,
            refusal);
    }

    /// <summary>
    /// The parser's refusal of <c>IN ?</c>, said again naming the parameter: it follows <c>IN</c>, where
    /// it is a list, and the statement also uses it as one value (F452). Null for any other refusal.
    /// </summary>
    private static PlanningException? ListAsOneValue(
        PlanningException refusal, ParameterRewriter rewriter, RenderedStatement rendered, StatementDialect dialect)
    {
        if (refusal.Kind != PlanErrorKinds.Parse
            || refusal.Position is not { Line: > 0 } position
            || ParameterRewriter.PlaceholderAt(rendered.Sql, position, dialect) is not (>= 0 and var placeholder)
            || placeholder >= rendered.Slots.Count)
        {
            return null;
        }

        var index = rendered.Slots[placeholder].ParameterIndex;
        var parameter = rewriter.Parameters[index];
        if (parameter.AcceptsList || !rewriter.FollowsIn(index))
        {
            return null;
        }

        return new PlanningException(
            refusal.Violations,
            $"{parameter} follows IN, where it is a list, and the statement also uses it as one value. A list "
            + "parameter follows IN or NOT IN wherever it is used, or is tested by IS NULL or IS NOT NULL. Use "
            + $"another parameter for the one value, or write IN ({parameter}) if it is never a list.",
            position,
            planningState: null,
            refusal);
    }

    /// <summary>Binds <c>?</c> or <c>$n</c> parameters and returns a ready-to-enumerate execution.</summary>
    /// <param name="parameters"></param>
    /// <param name="arena">
    /// The arena this execution's memory comes from. Null — the default — rents one from the engine's
    /// pool. A host that passes its own owns it, and must not run two executions on it at once.
    /// </param>
    /// <param name="query"></param>
    /// <param name="ct"></param>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        IReadOnlyList<object?>? parameters = null,
        ExecutionArena? arena = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (values, clock) = Positional(query, parameters);
        return query.ExecuteAsync(values, context: null, arena, ct, clockParameter: clock);
    }

    /// <summary>
    /// Binds this principal's context values, and the statement's own parameters, for a query
    /// prepared under execute-time binding (<c>docs/design/16-entitlements.md</c> §2, D209).
    /// </summary>
    /// <param name="context">
    /// The values, whose shape must be the one the query was prepared with — the same names, the same
    /// kinds, the same types. A shape mismatch is refused before anything runs, because the plan was
    /// built for the shape.
    /// </param>
    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ExecutionArena, CancellationToken)"
    ///     path="/param[@name='arena']"/>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        RequestContext context,
        IReadOnlyList<object?>? parameters = null,
        ExecutionArena? arena = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        var (values, clock) = Positional(query, parameters);
        return query.ExecuteAsync(values, context, arena, ct, clockParameter: clock);
    }

    /// <summary>Binds <c>@name</c> parameters from a dictionary.</summary>
    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ExecutionArena, CancellationToken)"
    ///     path="/param[@name='arena']"/>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        IReadOnlyDictionary<string, object?> parameters,
        ExecutionArena? arena = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        RequireNamed(query);
        var (values, clock) = Named(query, parameters);
        return query.ExecuteAsync(values, context: null, arena, ct, clockParameter: clock);
    }

    /// <summary>Binds <c>@name</c> parameters from an anonymous object or POCO, Dapper-style.</summary>
    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ExecutionArena, CancellationToken)"
    ///     path="/param[@name='arena']"/>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        object parameters,
        ExecutionArena? arena = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        RequireNamed(query);
        var (values, clock) = Named(query, parameters);
        return query.ExecuteAsync(values, context: null, arena, ct, clockParameter: clock);
    }

    /// <summary>Prepare and execute in one call, for a statement run once.</summary>
    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ExecutionArena, CancellationToken)"
    ///     path="/param[@name='arena']"/>
    public async IAsyncEnumerable<RecordBatch> QueryAsync(
        string sql,
        IReadOnlyList<object?>? parameters = null,
        ExecutionArena? arena = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareOnceAsync(sql, parameters, ct).ConfigureAwait(false);
        await using var execution = await ExecuteAsync(prepared, parameters, arena, ct).ConfigureAwait(false);
        await foreach (var batch in execution.Batches.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <inheritdoc cref="QueryAsync(string, IReadOnlyList{object?}, ExecutionArena, CancellationToken)"/>
    public async IAsyncEnumerable<RecordBatch> QueryAsync(
        string sql,
        IReadOnlyDictionary<string, object?> parameters,
        ExecutionArena? arena = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareOnceAsync(sql, parameters, ct).ConfigureAwait(false);
        await using var execution = await ExecuteAsync(prepared, parameters, arena, ct).ConfigureAwait(false);
        await foreach (var batch in execution.Batches.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <inheritdoc cref="QueryAsync(string, IReadOnlyList{object?}, ExecutionArena, CancellationToken)"/>
    public async IAsyncEnumerable<RecordBatch> QueryAsync(
        string sql,
        object parameters,
        ExecutionArena? arena = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareOnceAsync(sql, parameters, ct).ConfigureAwait(false);
        await using var execution = await ExecuteAsync(prepared, parameters, arena, ct).ConfigureAwait(false);
        await foreach (var batch in execution.Batches.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <summary>
    /// The same execution, on an arena rented from <paramref name="pool"/> instead of from the
    /// engine's own (D258, <c>08-execution-arena.md</c> §2.1).
    /// </summary>
    /// <param name="pool">
    /// The host's pool. The execution rents an arena from it and hands it back when the run ends;
    /// beyond the pool's capacity it gets a transient arena, exactly as the engine's own pool
    /// behaves. The pool is the host's to dispose, and must outlive any pooled output batch taken
    /// through it.
    /// </param>
    /// <param name="query"></param>
    /// <param name="parameters"></param>
    /// <param name="ct"></param>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        IReadOnlyList<object?>? parameters,
        ArenaPool pool,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(pool);
        var (values, clock) = Positional(query, parameters);
        return query.ExecuteAsync(values, context: null, arena: null, ct, pool, clock);
    }

    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ArenaPool, CancellationToken)"
    ///     path="/param[@name='pool']"/>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        RequestContext context,
        IReadOnlyList<object?>? parameters,
        ArenaPool pool,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pool);
        var (values, clock) = Positional(query, parameters);
        return query.ExecuteAsync(values, context, arena: null, ct, pool, clock);
    }

    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ArenaPool, CancellationToken)"
    ///     path="/param[@name='pool']"/>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        IReadOnlyDictionary<string, object?> parameters,
        ArenaPool pool,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(pool);
        RequireNamed(query);
        var (values, clock) = Named(query, parameters);
        return query.ExecuteAsync(values, context: null, arena: null, ct, pool, clock);
    }

    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ArenaPool, CancellationToken)"
    ///     path="/param[@name='pool']"/>
    public ValueTask<QueryExecution> ExecuteAsync(
        PreparedQuery query,
        object parameters,
        ArenaPool pool,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(pool);
        RequireNamed(query);
        var (values, clock) = Named(query, parameters);
        return query.ExecuteAsync(values, context: null, arena: null, ct, pool, clock);
    }

    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ArenaPool, CancellationToken)"
    ///     path="/param[@name='pool']"/>
    public async IAsyncEnumerable<RecordBatch> QueryAsync(
        string sql,
        IReadOnlyList<object?>? parameters,
        ArenaPool pool,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareOnceAsync(sql, parameters, ct).ConfigureAwait(false);
        await using var execution = await ExecuteAsync(prepared, parameters, pool, ct).ConfigureAwait(false);
        await foreach (var batch in execution.Batches.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ArenaPool, CancellationToken)"
    ///     path="/param[@name='pool']"/>
    public async IAsyncEnumerable<RecordBatch> QueryAsync(
        string sql,
        IReadOnlyDictionary<string, object?> parameters,
        ArenaPool pool,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareOnceAsync(sql, parameters, ct).ConfigureAwait(false);
        await using var execution = await ExecuteAsync(prepared, parameters, pool, ct).ConfigureAwait(false);
        await foreach (var batch in execution.Batches.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <inheritdoc cref="ExecuteAsync(PreparedQuery, IReadOnlyList{object?}, ArenaPool, CancellationToken)"
    ///     path="/param[@name='pool']"/>
    public async IAsyncEnumerable<RecordBatch> QueryAsync(
        string sql,
        object parameters,
        ArenaPool pool,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareOnceAsync(sql, parameters, ct).ConfigureAwait(false);
        await using var execution = await ExecuteAsync(prepared, parameters, pool, ct).ConfigureAwait(false);
        await foreach (var batch in execution.Batches.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <summary>
    /// Re-describes every source, assembles a new catalog one epoch on, validates it and registers
    /// it with the planner (D86). Returns the new epoch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order matters and is the conservative one: introspect, validate, register, and only then
    /// publish. A refresh that fails at any of those steps leaves the engine on the epoch it was
    /// already serving, so a database that is briefly unreachable or briefly wrong does not take
    /// the catalog with it.
    /// </para>
    /// <para>
    /// Executions already running are untouched: they hold their own compiled plan, their batches
    /// and their arena, and they finish against the catalog they started with. Everything after the
    /// swap plans against the new one, and every <see cref="PreparedQuery"/> from an earlier epoch
    /// is stale — <see cref="PreparedQuery.IsStale"/> says so, and executing one throws
    /// <see cref="Chalk.Sources.StalePlanException"/> rather than running a plan compiled for a
    /// shape the source may no longer have.
    /// </para>
    /// </remarks>
    public ValueTask<long> RefreshCatalogAsync(CancellationToken ct = default) => RefreshAsync(ct);

    /// <inheritdoc cref="RefreshCatalogAsync"/>
    /// <remarks>
    /// The D260 spelling of <see cref="RefreshCatalogAsync"/>, and the same call. Every source is
    /// asked to re-read whatever its descriptor came from first, which for a POCO source means every
    /// <c>Func</c> registration and the snapshots built from them
    /// (<c>docs/design/35-poco-refresh.md</c> §2).
    /// </remarks>
    public async ValueTask<long> RefreshAsync(CancellationToken ct = default)
    {
        await _refreshing.WaitAsync(ct).ConfigureAwait(false);
        BeginChanges();
        TakenIn? taken;
        long published;
        long version;
        try
        {
            // Exclusive-only engines take exactly the pre-sharing path: the engine semaphore and
            // source refreshes, with no process-wide source coordination.
            if (_orderedSharedSourceStates.Length == 0)
            {
                taken = AdmitBackgroundPlanning();
                foreach (var registration in _sourceRegistrations)
                {
                    await registration.Source.RefreshAsync(ct).ConfigureAwait(false);
                }

                published = await PublishAsync(ct).ConfigureAwait(false);
                version = Version;
                NamedEvery(published);
            }
            else
            {
                using var shared = await AcquireSharedSourcesAsync(ct).ConfigureAwait(false);
                taken = AdmitBackgroundPlanning();

                foreach (var registration in _sourceRegistrations)
                {
                    await registration.Source.RefreshAsync(ct).ConfigureAwait(false);
                    registration.Shared?.Changed(shapeMayHaveChanged: true);
                }

                published = await PublishAsync(ct).ConfigureAwait(false);
                version = Version;
                NamedEvery(published);
                CaptureSharedRevisions();
            }
        }
        finally
        {
            EndChanges();
            _refreshing.Release();
        }

        // After the lock: what the refresh took in of the background's work, for the host's observer,
        // with the version it published, read under the lock.
        ObserveTakenIn(taken, published, version);
        return published;
    }

    /// <summary>
    /// One refresh transaction (D260, <c>docs/design/35-poco-refresh.md</c> §2): the tables
    /// <paramref name="plan"/> names, across any number of sources, replaced under one catalog
    /// epoch. Returns the new epoch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In order: every entry is validated — a source this engine holds, a source that can refresh,
    /// a table it has, the row type its table was built over — so a transaction with one bad entry
    /// in it changes nothing anywhere and moves no epoch. Then every source builds its new state off
    /// the execution path, while executions continue to read the state it will replace. Then all of
    /// it is published at once, the sources are described again, and the epoch moves once.
    /// </para>
    /// <para>
    /// The engine refresh lock is held for all of it; when this engine contains shared sources, their
    /// process-wide refresh gates are held too. A scheduled or second-engine refresh therefore waits
    /// rather than publishing between two of the swaps: an execution sees this transaction whole or not at all.
    /// Executions already running read every table as it was when they began, since an execution pins
    /// what it reads under the process-wide gate the commits take (F188), in this engine or any other
    /// sharing a source. A re-introspection the transaction names publishes as it reads, before the
    /// commits, so it is not part of what an execution sees whole. A <see cref="PreparedQuery"/>
    /// survives — a replacement changes rows, and rows are not shape — though one over a table whose
    /// rows moved tenfold reads as stale, so that a host prepares it again for the numbers there are
    /// now (<see cref="PreparedQuery.IsStale"/>, D342).
    /// </para>
    /// </remarks>
    public ValueTask<long> RefreshAsync(Action<RefreshBuilder> plan, CancellationToken ct = default)
    {
        var builder = new RefreshBuilder();
        try
        {
            ArgumentNullException.ThrowIfNull(plan);
            plan(builder);
        }
        catch (Exception failure)
        {
            return ValueTask.FromException<long>(failure);
        }

        return RunRefreshAsync(builder, ct);
    }

    /// <summary>
    /// The same refresh transaction, its plan given <paramref name="state"/>: a <c>static</c> lambda that
    /// reads all it needs from the state captures nothing, so the call allocates no closure and no
    /// delegate, which a refresh on a host's hot path otherwise pays for every time.
    /// </summary>
    /// <remarks>
    /// <paramref name="plan"/> runs before this returns, as the other form's does, so the state is not
    /// kept: a struct passed here is never copied to the heap.
    /// </remarks>
    /// <example>
    /// <code>
    /// await engine.RefreshAsync((ticks, batch), static (refresh, s) => refresh.Append(s.ticks, s.batch), ct);
    /// </code>
    /// </example>
    /// <inheritdoc cref="RefreshAsync(Action{RefreshBuilder}, CancellationToken)" path="/returns"/>
    public ValueTask<long> RefreshAsync<TState>(
        TState state, Action<RefreshBuilder, TState> plan, CancellationToken ct = default)
    {
        var builder = new RefreshBuilder();
        try
        {
            ArgumentNullException.ThrowIfNull(plan);
            plan(builder, state);
        }
        catch (Exception failure)
        {
            return ValueTask.FromException<long>(failure);
        }

        return RunRefreshAsync(builder, ct);
    }

    /// <summary>The refresh transaction <paramref name="builder"/> recorded, whichever form recorded it.</summary>
    private async ValueTask<long> RunRefreshAsync(RefreshBuilder builder, CancellationToken ct)
    {
        const string plan = "plan";
        var deferred = builder.PlanningDeferred;
        if (builder.Policies.Count > 0)
        {
            return await RunPolicyRefreshAsync(builder, plan, ct).ConfigureAwait(false);
        }

        if (builder.Entries.Count == 0
            && builder.Scopes.Count == 0
            && builder.VersionGiven is null
            && builder.ClockGiven is null
            && !builder.BarrierGiven
            && !deferred)
        {
            return await RefreshAsync(ct).ConfigureAwait(false);
        }

        if (deferred && builder.Scopes.Count > 0)
        {
            throw new ArgumentException(
                (builder.PlanningNow ? "the refresh plans now and re-reads " : "the refresh defers its planning and re-reads ")
                + string.Join(", ", builder.Scopes.Select(Describe))
                + ". A re-read describes its tables with their statistics now, which is what deferring "
                + "leaves to the background; re-read in a refresh of its own.",
                plan);
        }

        if (builder.ClockGiven is not null && _options.Clock is null)
        {
            throw new ArgumentException(
                "the refresh advances the clock, and this engine declares none. Name one with "
                + "ChalkEngineOptions.Clock; it is what a standing view reads as the current time.",
                plan);
        }

        // Every scope is resolved to a source before the lock is taken, so a target this engine does
        // not serve is refused without holding anything up and without changing anything (D271 (f)).
        var scopes = new List<(ISourceRuntime Source, string Table)>(builder.Scopes.Count);
        foreach (var target in builder.Scopes)
        {
            scopes.Add((Resolve(target, plan), target.Table));
        }

        // Grouped by source instance, in the order the entries were written, so a source hears about
        // all of its tables at once and the validation message names the entry the host wrote.
        var bySource =
            new List<(ISourceRuntime Runtime, IRefreshableSource Refreshable, List<SourceRefreshEntry> Entries)>();
        foreach (var (source, given) in builder.Entries)
        {
            // Deferred, every table this refresh changes keeps the statistics it had (design 69 §4).
            var entry = deferred ? Deferred(given) : given;
            if (!_sources.TryGetValue(source.SourceId, out var held) || !ReferenceEquals(held, source))
            {
                throw new ArgumentException(
                    $"the source '{source.SourceId}' is not one this engine was built with; a refresh "
                    + "replaces the rows of a source the engine is already serving.",
                    plan);
            }

            if (source is not IRefreshableSource refreshable)
            {
                throw new ArgumentException(
                    $"the source '{source.SourceId}' is a {source.GetType().Name}, which does not "
                    + "implement IRefreshableSource, so its rows cannot be replaced from a refresh. "
                    + "An in-process POCO source can; a source over a database is refreshed by "
                    + "changing the database.",
                    plan);
            }

            var found = bySource.FindIndex(g => ReferenceEquals(g.Refreshable, refreshable));
            if (found < 0)
            {
                bySource.Add((source, refreshable, [entry]));
            }
            else
            {
                bySource[found].Entries.Add(entry);
            }
        }

        // Every source refuses what it cannot do before any of them builds anything.
        foreach (var (_, source, entries) in bySource)
        {
            source.ValidateRefresh(entries);
        }

        await _refreshing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The version and the clock are checked against the epoch this refresh follows, which
            // only the lock fixes, and before anything is applied.
            CheckStamp(builder.VersionGiven, builder.ClockGiven);
        }
        catch
        {
            _refreshing.Release();
            throw;
        }

        // Odd only from the first change a reader could see to the epoch that names it: the scopes,
        // which publish as they read, or else the commits. Building the new state changes nothing
        // anyone can read, so a view does not wait for it.
        var changing = false;
        var numbersBehind = false;
        TakenIn? taken = null;
        long published;
        long version;
        try
        {
            SharedSourceLease? sharedLease = null;
            if (_orderedSharedSourceStates.Length != 0)
            {
                sharedLease = await AcquireSharedSourcesAsync(ct).ConfigureAwait(false);
            }

            using (sharedLease)
            {
                // What background runs produced since the last refresh takes effect here, first, so
                // that the snapshots this refresh builds carry the statistics they computed.
                taken = AdmitBackgroundPlanning();

                // The scopes first: a re-introspection is the source going to look again, and a
                // replacement in the same transaction is the host saying what the rows are. The host's
                // word is the one that survives, so it is applied last.
                if (scopes.Count > 0)
                {
                    BeginChanges();
                    changing = true;
                }

                foreach (var (source, table) in scopes)
                {
                    if (table.Length == 0)
                    {
                        await source.RefreshAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await source.RefreshTableAsync(table, ct).ConfigureAwait(false);
                    }

                    if (_sharedSourceRegistrationsById is { } sharedById
                        && sharedById.TryGetValue(source.SourceId, out var sharedRegistration))
                    {
                        sharedRegistration.Shared!.Changed(shapeMayHaveChanged: true);
                    }
                }

                var commits =
                    new List<(ISourceRuntime Runtime, ISourceRefreshCommit Commit)>(bySource.Count);
                foreach (var (runtime, source, entries) in bySource)
                {
                    commits.Add((
                        runtime,
                        await source.PrepareRefreshAsync(entries, ct).ConfigureAwait(false)));
                }

                // The commits are a handful of reference writes with nothing between them that can
                // fail: everything that could was done above. Replace/Append cannot change table shape,
                // so cross-engine shape invalidation is not needed for this publication.
                if (!changing)
                {
                    BeginChanges();
                    changing = true;
                }

                // The states the commits replace are held across them, so one that no execution reads
                // is let go after the gate: the host hears of its release while nothing waits on it.
                var replaced = Replaced(bySource);
                replaced?.Pin();
                try
                {
                    // Under the gate every execution in the process takes to pin the tables it reads
                    // (F188): it pins before the first commit here or after the last, never between two.
                    lock (ExecutionReadSet.Gate)
                    {
                        foreach (var (runtime, commit) in commits)
                        {
                            commit.Commit();
                            if (_sharedSourceRegistrationsById is { } sharedById
                                && sharedById.TryGetValue(runtime.SourceId, out var sharedRegistration))
                            {
                                sharedRegistration.Shared!.Changed(shapeMayHaveChanged: false);
                            }
                        }

                        // The clock moves with the rows: an execution pins both in one hold (D341).
                        if (builder.ClockGiven is { } clock)
                        {
                            _engineClock?.Set(clock);
                        }

                        // And the count of commits, which the epoch's stamp records (design 78 §1).
                        _engineCommits.Advance();

                        // And the refresh, for each view that must publish it itself (design 78 §4, §5).
                        HoldCommitted(builder.BarrierGiven);
                    }
                }
                finally
                {
                    replaced?.Unpin();
                    LetGoOfOverrun();
                }

                // What the refresh wrote, for a view to tell whether it touched what it reads (design 78 §2).
                _writing = (WriteSet(builder.Entries), builder.ClockGiven is not null);
                var (epoch, behind) = await PublishAsync(builder.VersionGiven, builder.ClockGiven, deferred, ct)
                    .ConfigureAwait(false);
                numbersBehind = behind;
                Named(scopes, epoch);
                CaptureSharedRevisions();
                published = epoch;
                version = Version;
            }
        }
        finally
        {
            if (changing)
            {
                EndChanges();
            }

            _refreshing.Release();
        }

        // After the lock: the statistics and plans this refresh left behind are worked out beside the
        // next refreshes, not in front of them — when it left any (D351). One that plans now asks for a
        // run whatever it left, and takes the run's plans in as soon as it ends.
        if (builder.PlanningNow)
        {
            PlanNowInBackground();
        }
        else if (deferred && BackgroundPlanningDue(numbersBehind))
        {
            RequestBackgroundPlanning();
        }

        ObserveTakenIn(taken, published, version);
        return published;
    }

    /// <summary>
    /// A refresh that changes policies, and so nothing else: no source is read again, and the policies are
    /// checked by the catalog's rules and by the planner before the epoch that has them is published.
    /// </summary>
    private async ValueTask<long> RunPolicyRefreshAsync(RefreshBuilder builder, string parameterName, CancellationToken ct)
    {
        if (builder.Entries.Count > 0 || builder.Scopes.Count > 0 || builder.ClockGiven is not null
            || builder.BarrierGiven || builder.PlanningDeferred)
        {
            throw new ArgumentException(
                "the refresh changes an access policy and something else. A policy that is refused must leave "
                + "everything as it was, so change it in a refresh of its own; that one may be numbered with Version.",
                parameterName);
        }

        var given = new Dictionary<TableKey, Chalk.Entitlements.TableEntitlementDescriptor>();
        foreach (var (target, policy) in builder.Policies)
        {
            var table = Declared(Resolve(target, parameterName), target.Table);
            if (!given.TryAdd(table, policy))
            {
                throw new ArgumentException(
                    $"the refresh gives '{table}' two policies. A table has one: put what each says in one descriptor.",
                    parameterName);
            }
        }

        await _refreshing.WaitAsync(ct).ConfigureAwait(false);
        TakenIn? taken;
        long published;
        long version;
        try
        {
            CheckStamp(builder.VersionGiven, clock: null);
            BeginChanges();
            try
            {
                using var shared = _orderedSharedSourceStates.Length == 0
                    ? null
                    : await AcquireSharedSourcesAsync(ct).ConfigureAwait(false);
                taken = AdmitBackgroundPlanning();
                (published, _) = await PublishAsync(
                    builder.VersionGiven, clock: null, deferStatistics: false, ct, _policies.With(given)).ConfigureAwait(false);
                version = Version;
                NamedEvery(published);
                CaptureSharedRevisions();
            }
            finally
            {
                EndChanges();
            }
        }
        finally
        {
            _refreshing.Release();
        }

        ObserveTakenIn(taken, published, version);
        return published;
    }

    /// <summary>A table a source is known to declare, by the name the catalog has for it.</summary>
    private TableKey Declared(ISourceRuntime source, string table)
    {
        var schema = Catalog.Schemas.First(s =>
            string.Equals(s.SourceId, source.SourceId, StringComparison.Ordinal) && s.FindTable(table) is not null);
        return new TableKey(schema.SourceId, schema.Name, schema.FindTable(table)!.Name);
    }

    /// <summary>The entry a refresh that defers its planning applies: the same, with its statistics deferred.</summary>
    private static SourceRefreshEntry Deferred(SourceRefreshEntry entry) =>
        entry.Statistics == StatisticsRefresh.Defer
            ? entry
            : new SourceRefreshEntry
            {
                Table = entry.Table,
                Kind = entry.Kind,
                RowType = entry.RowType,
                Rows = entry.Rows,
                Statistics = StatisticsRefresh.Defer,
                Frontier = entry.Frontier,
            };

    /// <summary>A scope as a refusal names it.</summary>
    private static string Describe(IRefreshTarget target) =>
        target.Table.Length > 0
            ? $"'{(target.Schema.Length > 0 ? target.Schema : target.SourceId)}.{target.Table}'"
            : $"source '{(target.SourceId.Length > 0 ? target.SourceId : target.Schema)}'";

    /// <summary>
    /// Builds a replacement for <paramref name="table"/> from <paramref name="rows"/>, the host's
    /// rewrite of the table's rows before row <paramref name="through"/>, for a later refresh to commit
    /// with <see cref="RefreshBuilder.Commit"/> (design 69 §3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The build runs on the caller's task and takes no refresh lock: the table's appends, and every
    /// other refresh, keep landing while it runs. Its indexes are built and its declarations verified
    /// here, as a <c>Replace</c> builds and verifies them, so the commit has only the rows appended since
    /// the cut left to add.
    /// </para>
    /// <para>
    /// The rows may be any rewrite of rows <c>[0, through)</c>: a compaction that keeps each key's last
    /// row, or drops the rows before a time. They are copied into an array Chalk owns, so the list is the
    /// host's again once this returns, and is never reported released.
    /// </para>
    /// <para>
    /// Refused for a table that declares <c>Keyed(…)</c>, whose rows change by key rather than at its
    /// end, and for a cut past the rows the table holds. Only an in-process POCO source prepares one.
    /// </para>
    /// </remarks>
    /// <param name="source">A source this engine was built with.</param>
    /// <param name="table">The table, as it is named in that source's schema.</param>
    /// <param name="rows">The rewrite, of the type the table was built over.</param>
    /// <param name="through">The cut: how many of the table's rows the rewrite covers.</param>
    /// <param name="ct">Checked before the build starts.</param>
    public ValueTask<PreparedReplacement> PrepareReplaceAsync<T>(
        ISourceRuntime source, string table, IReadOnlyList<T> rows, int through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return PrepareAsync<T>(source, table, rows, through, owned: null, ct);
    }

    /// <summary>
    /// Builds a replacement from the first <paramref name="count"/> rows of <paramref name="rows"/>,
    /// taking the array over rather than copying it (F245): the rest of the array is room the commit
    /// writes the rows appended since the cut into.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The array is Chalk's from this call until it is given back: leave it alone until then. It goes
    /// back once no snapshot reads it, to the pool the table was declared with
    /// (<c>PocoTableBuilder.ArrayPool</c>), or else reported through <c>PocoSource.SnapshotReleased</c>,
    /// as a list a <c>Replace</c> took over is. A replacement disposed before a refresh commits it gives
    /// its array back the same way. A prepare that is refused takes nothing: the array is the host's
    /// again.
    /// </para>
    /// <para>
    /// The commit writes the rows appended since the cut into the array's room; when they do not fit,
    /// the rows move into a larger array from the table's pool, and the host's goes back once no
    /// snapshot reads it. Otherwise this is <see cref="PrepareReplaceAsync{T}(ISourceRuntime, string, IReadOnlyList{T}, int, CancellationToken)"/>.
    /// A host that rents its compactions' arrays from the pool the table was declared with, and hands
    /// them over here, allocates no row arrays for a compaction or the appends after it once the pool
    /// holds what they need.
    /// </para>
    /// </remarks>
    /// <param name="source">A source this engine was built with.</param>
    /// <param name="table">The table, as it is named in that source's schema.</param>
    /// <param name="rows">The array the rewrite is the first rows of, of the type the table was built over.</param>
    /// <param name="count">How many of its first rows are the rewrite.</param>
    /// <param name="through">The cut: how many of the table's rows the rewrite covers.</param>
    /// <param name="ct">Checked before the build starts.</param>
    public ValueTask<PreparedReplacement> PrepareReplaceAsync<T>(
        ISourceRuntime source, string table, T[] rows, int count, int through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, rows.Length);
        return PrepareAsync<T>(source, table, rows, through, owned: count, ct);
    }

    /// <summary>
    /// The same, naming the table by its handle (D271 (h)): the source travels with the name, and the
    /// row type is checked by the compiler.
    /// </summary>
    /// <param name="table">The handle a source builder yielded, or one looked up on the source.</param>
    /// <param name="rows">The array the rewrite is the first rows of.</param>
    /// <param name="count">How many of its first rows are the rewrite.</param>
    /// <param name="through">The cut: how many of the table's rows the rewrite covers.</param>
    /// <param name="ct">Checked before the build starts.</param>
    public ValueTask<PreparedReplacement> PrepareReplaceAsync<T>(
        ITableTarget<T> table, T[] rows, int count, int through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        return PrepareReplaceAsync(table.Runtime, table.Table, rows, count, through, ct);
    }

    /// <summary>
    /// A replacement's build, from a list it copies or, with <paramref name="owned"/>, an array it takes
    /// over: both <c>PrepareReplaceAsync</c> forms.
    /// </summary>
    private async ValueTask<PreparedReplacement> PrepareAsync<T>(
        ISourceRuntime source, string table, object rows, int through, int? owned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentOutOfRangeException.ThrowIfNegative(through);

        if (!_sources.TryGetValue(source.SourceId, out var held) || !ReferenceEquals(held, source))
        {
            throw new ArgumentException(
                $"the source '{source.SourceId}' is not one this engine was built with; a replacement "
                + "is prepared for a source the engine is already serving.",
                nameof(source));
        }

        if (source is not IPreparableSource preparable)
        {
            throw new ArgumentException(
                $"the source '{source.SourceId}' is a {source.GetType().Name}, which cannot prepare a "
                + "replacement before a refresh. An in-process POCO source can; any refreshable source "
                + "can still replace a table's rows in a refresh.",
                nameof(source));
        }

        var prepared = await preparable.PrepareReplaceAsync(table, typeof(T), rows, through, owned, ct)
            .ConfigureAwait(false);
        return new PreparedReplacement(source, prepared);
    }

    /// <summary>
    /// The same, naming the table by its handle (D271 (h)): the source travels with the name, and the
    /// row type is checked by the compiler.
    /// </summary>
    /// <param name="table">The handle a source builder yielded, or one looked up on the source.</param>
    /// <param name="rows">The rewrite, of the type the table was built over.</param>
    /// <param name="through">The cut: how many of the table's rows the rewrite covers.</param>
    /// <param name="ct">Checked before the build starts.</param>
    public ValueTask<PreparedReplacement> PrepareReplaceAsync<T>(
        ITableTarget<T> table, IReadOnlyList<T> rows, int through, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        return PrepareReplaceAsync(table.Runtime, table.Table, rows, through, ct);
    }

    /// <summary>
    /// An ADO.NET command's named values, under the connection's context when it has one (D379): what
    /// the public named overloads do, which take no context.
    /// </summary>
    internal ValueTask<QueryExecution> ExecuteNamedAsync(
        PreparedQuery query,
        RequestContext? context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken ct,
        RequestContext? request = null)
    {
        RequireNamed(query);
        var (values, clock) = Named(query, parameters);
        return query.ExecuteAsync(values, context, arena: null, ct, clockParameter: clock, request: request);
    }

    /// <summary>
    /// The same for <c>?</c> and <c>$n</c> parameters: <paramref name="context"/> for a statement that binds
    /// its values at each run, or <paramref name="request"/>, whose run it is, for one that carries them.
    /// </summary>
    internal ValueTask<QueryExecution> ExecutePositionalAsync(
        PreparedQuery query,
        RequestContext? context,
        IReadOnlyList<object?>? parameters,
        CancellationToken ct,
        RequestContext? request)
    {
        var (values, clock) = Positional(query, parameters);
        return query.ExecuteAsync(values, context, arena: null, ct, clockParameter: clock, request: request);
    }

    /// <summary>
    /// A statement's named values, with the engine's clock left to bind the parameter named after it
    /// when the host binds none (D341): the values, with a placeholder of the right type there, and that
    /// parameter's position among the statement's, or -1. The execution writes the clock in when it pins.
    /// </summary>
    private (object?[] Values, int Clock) Named(PreparedQuery query, object parameters)
    {
        var bag = ParameterBinder.Properties(parameters);
        var clock = ClockParameter(query);
        if (clock < 0)
        {
            return (ParameterBinder.ResolveNamed(query.Parameters, bag), -1);
        }

        var bare = query.Parameters[clock].Name!.TrimStart('@');
        foreach (var key in bag.Keys)
        {
            if (string.Equals(key.TrimStart('@'), bare, StringComparison.OrdinalIgnoreCase))
            {
                return (ParameterBinder.ResolveNamed(query.Parameters, bag), -1);
            }
        }

        var filled = new Dictionary<string, object?>(bag, StringComparer.OrdinalIgnoreCase)
        {
            [bare] = ClockPlaceholder(query.Parameters[clock]),
        };
        return (ParameterBinder.ResolveNamed(query.Parameters, filled), clock);
    }

    /// <summary>
    /// A statement's values from a list, with the engine's clock binding the parameter named after it
    /// when the list leaves it out (D341): a named statement given one value fewer than it has
    /// parameters, the list filling the others in their order. A list that binds every parameter binds
    /// the clock's too, as the host's value.
    /// </summary>
    private (object?[] Values, int Clock) Positional(PreparedQuery query, IReadOnlyList<object?>? parameters)
    {
        var clock = query.ParameterStyle == ParameterStyle.Named
            && (parameters?.Count ?? 0) == query.Parameters.Count - 1
                ? ClockParameter(query)
                : -1;
        if (clock < 0)
        {
            return (ParameterBinder.ResolvePositional(query.Parameters, parameters, query.ParameterStyle), -1);
        }

        var values = new object?[query.Parameters.Count];
        for (int i = 0, given = 0; i < values.Length; i++)
        {
            values[i] = i == clock ? ClockPlaceholder(query.Parameters[i]) : parameters![given++];
        }

        return (values, clock);
    }

    /// <summary>The position of the parameter named after this engine's clock, or -1.</summary>
    private int ClockParameter(PreparedQuery query)
    {
        if (_engineClock is null || _options.Clock is not { } name)
        {
            return -1;
        }

        var bare = name.TrimStart('@');
        for (var i = 0; i < query.Parameters.Count; i++)
        {
            if (string.Equals(query.Parameters[i].Name?.TrimStart('@'), bare, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>A placeholder of the clock parameter's own type, so the binding takes it; boxed apart (F189).</summary>
    private static object ClockPlaceholder(ParameterDescriptor parameter)
    {
        if (parameter.Type.Kind == Chalk.Ir.TypeKind.TimestampTz)
        {
            return DateTimeOffset.UnixEpoch;
        }

        return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
    }

    /// <summary>Whether this engine names a clock that no refresh has set yet (D341).</summary>
    internal bool ClockUnset => _engineClock is { Committed: null };

    /// <summary>
    /// The epoch of the last refresh that named a table of a source outside epochs (D340): by table, by
    /// source, and for every source. Written inside the change count's odd window, before the epoch is
    /// let be read, so a standing view never replays a read the refresh asked it to make again.
    /// </summary>
    private readonly Lock _namedGate = new();
    private readonly Dictionary<(string SourceId, string Table), long> _tablesNamed = [];
    private readonly Dictionary<string, long> _sourcesNamed = new(StringComparer.Ordinal);
    private long _everyNamed;

    /// <summary>
    /// The epoch of the last refresh that named <paramref name="table"/> of
    /// <paramref name="sourceId"/>: by itself, by its source, or with every source, as a plain or
    /// scheduled refresh does. Zero when none has. A standing view over a database reads a table again
    /// when this passes the epoch it last read it at (D340).
    /// </summary>
    internal long NamedAt(string sourceId, string table)
    {
        lock (_namedGate)
        {
            var at = _everyNamed;
            if (_sourcesNamed.TryGetValue(sourceId, out var source) && source > at)
            {
                at = source;
            }

            if (_tablesNamed.TryGetValue((sourceId, table.ToUpperInvariant()), out var named) && named > at)
            {
                at = named;
            }

            return at;
        }
    }

    private void Named(List<(ISourceRuntime Source, string Table)> scopes, long epoch)
    {
        lock (_namedGate)
        {
            foreach (var (source, table) in scopes)
            {
                if (table.Length == 0)
                {
                    _sourcesNamed[source.SourceId] = epoch;
                }
                else
                {
                    _tablesNamed[(source.SourceId, table.ToUpperInvariant())] = epoch;
                }
            }
        }
    }

    private void NamedEvery(long epoch)
    {
        lock (_namedGate)
        {
            _everyNamed = epoch;
        }
    }

    /// <summary>
    /// The tables a transaction's commits replace, in sources that pin, for the engine to hold across
    /// the commits (F188); null when there are none.
    /// </summary>
    private static ExecutionReadSet? Replaced(
        List<(ISourceRuntime Runtime, IRefreshableSource Refreshable, List<SourceRefreshEntry> Entries)> bySource)
    {
        var tables = new List<(string SourceId, string Table, IPinnableSource Source)>();
        foreach (var (runtime, refreshable, entries) in bySource)
        {
            if (refreshable is not IPinnableSource pinnable)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                tables.Add((runtime.SourceId, entry.Table, pinnable));
            }
        }

        return tables.Count == 0 ? null : new ExecutionReadSet([.. tables]);
    }

    /// <summary>
    /// The source a scoped refresh names (D271 (f)): by the runtime's id when the target carries one,
    /// and by the schema's federation-level name otherwise. A target this engine does not serve is
    /// refused here, naming what it looked for.
    /// </summary>
    private ISourceRuntime Resolve(IRefreshTarget target, string parameterName)
    {
        if (target.SourceId.Length > 0)
        {
            if (_sources.TryGetValue(target.SourceId, out var byId))
            {
                RequireTable(byId, target, parameterName);
                return byId;
            }

            throw new ArgumentException(
                $"the refresh names the source '{target.SourceId}', which is not one this engine was "
                + "built with. The sources it serves are: "
                + string.Join(", ", _sources.Keys.Select(id => $"'{id}'")) + ".",
                parameterName);
        }

        foreach (var schema in Catalog.Schemas)
        {
            if (string.Equals(schema.Name, target.Schema, StringComparison.OrdinalIgnoreCase)
                && _sources.TryGetValue(schema.SourceId, out var bySchema))
            {
                RequireTable(bySchema, target, parameterName);
                return bySchema;
            }
        }

        throw new ArgumentException(
            $"the refresh names the schema '{target.Schema}', which this engine's catalog does not "
            + "declare. The schemas it serves are: "
            + string.Join(", ", Catalog.Schemas.Select(s => $"'{s.Name}'")) + ".",
            parameterName);
    }

    /// <summary>
    /// Refuses a table target whose table that source does not have — the mistake the typed handles
    /// exist to make impossible, caught here for the string spellings that can still express it.
    /// </summary>
    private void RequireTable(ISourceRuntime source, IRefreshTarget target, string parameterName)
    {
        if (target.Table.Length == 0)
        {
            return;
        }

        foreach (var schema in Catalog.Schemas)
        {
            if (!string.Equals(schema.SourceId, source.SourceId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var declared in schema.Tables)
            {
                if (string.Equals(declared.Name, target.Table, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        throw new ArgumentException(
            $"the refresh names the table '{target.Table}' on source '{source.SourceId}', which does "
            + "not declare it. A table is named by its schema and its own name together, and never by "
            + "its name alone.",
            parameterName);
    }

    /// <summary>
    /// Describes every source, assembles the next catalog, validates and registers it, and publishes
    /// it one epoch on. The caller holds the engine refresh lock and, when shared sources exist, all
    /// of this engine's shared-source refresh gates.
    /// </summary>
    private async ValueTask<long> PublishAsync(CancellationToken ct) =>
        (await PublishAsync(version: null, clock: null, deferStatistics: false, ct).ConfigureAwait(false)).Epoch;

    /// <summary>
    /// The same, numbering the epoch with the host's <paramref name="version"/> and moving the clock
    /// to <paramref name="clock"/> when given (D339): one past the last version and the clock where
    /// it was otherwise. With <paramref name="deferStatistics"/>, no table's numbers are sent to the
    /// planner: a background run sends them (design 69 §4), and <c>Behind</c> says whether some
    /// table's are now ahead of the planner's. <paramref name="given"/>, when it is not null, replaces the
    /// policies the host has given, once they are published.
    /// </summary>
    private async ValueTask<(long Epoch, bool Behind)> PublishAsync(
        long? version, DateTimeOffset? clock, bool deferStatistics, CancellationToken ct, GivenPolicies? given = null)
    {
        var policies = given ?? _policies;
        var schemas = new List<SchemaDescriptor>(_sourceRegistrations.Length);
        for (var i = 0; i < _sourceRegistrations.Length; i++)
        {
            schemas.Add(In(Catalog.Schemas[i].Catalog, policies.Over(_sourceRegistrations[i].Source.DescribeSchema())));
        }

        var current = Catalog;
        var next = WithJoinPolicy(
            new CatalogContext
            {
                ContextId = current.ContextId,
                Epoch = current.Epoch + 1,
                Schemas = schemas,
                Associations = _options.Associations,
            },
            _options.JoinPolicy);
        // What moved since the published catalog, read by reference (F205). A refresh that changed
        // rows and nothing else leaves every other part of the catalog the object it was: only the row
        // counts, the statistics computed again (F243) and the join policy it moved are validated, and
        // the shape is taken from the last one with only the moved tables read. Anything more is
        // validated and taken whole, as before.
        var change = CatalogChange.Between(current, next);
        if (change.NumbersOnly)
        {
            CatalogValidator.ValidateChange(next, change);
        }
        else
        {
            CatalogValidator.Validate(next);
            if (change.Structural)
            {
                HostFunctions.CheckCatalog(next, _functions);
            }
        }

        // Per table since D271 (d): which tables changed shape, which changed only in their numbers,
        // and which did not change at all. A shape change registers a delta naming the changed
        // tables; a data-only change publishes statistics alone; a refresh that moved nothing sends
        // nothing at all.
        var shape = _shape.Next(current, next, change) ?? CatalogShape.Of(next);
        var changed = shape.ShapeChangesSince(_shape);
        var removed = shape.RemovedSince(_shape);
        var schemaChange = changed.Count > 0 || removed.Count > 0;

        // The join policy and the cost profiles decide how the next plan is built and nothing about
        // whether a prepared one is still right (F145): a refresh that moved only these registers a
        // version of its own so the planner plans under them, and strands no plan doing so.
        var policiesMoved = !schemaChange && shape.PoliciesChangedSince(_shape);
        var nextShapeVersion = schemaChange || policiesMoved ? CatalogVersions.Mint() : _shapeVersion;

        if (schemaChange)
        {
            await RegisterShapeAsync(next, nextShapeVersion, changed, removed, ct).ConfigureAwait(false);
        }
        else if (policiesMoved)
        {
            await RegisterPoliciesAsync(next, nextShapeVersion, ct).ConfigureAwait(false);
        }

        // The numbers the planner does not hold: sent now, or left to the background (design 69 §4).
        var sent = 0;
        var behind = false;
        if (deferStatistics)
        {
            behind = NoteNumbers(next, shape);
        }
        else
        {
            sent = await SendNumbersAsync(next, shape, ct).ConfigureAwait(false);
        }

        // The shape first, so a reader that sees the new catalog has already seen the epoch its
        // shape belongs to. The other order would let a plan from the old epoch be thought current
        // for as long as the two writes are apart, which is the direction that runs a stale plan.
        if (schemaChange)
        {
            var epochs = new Dictionary<TableKey, long>(_tableShapeEpochs);
            foreach (var table in changed)
            {
                epochs[table] = next.Epoch;
            }

            foreach (var table in removed)
            {
                epochs.Remove(table);
            }

            // Worked out before the first write: whoever reads _changingTo waits for the last one.
            var policyMoved = PolicyRoutes.Moved(current, next, changed, removed);
            Volatile.Write(ref _changingTo, next.Epoch);
            Volatile.Write(ref _shape, shape);
            _shapeVersion = nextShapeVersion;
            Volatile.Write(ref _tableShapeEpochs, epochs);
            Volatile.Write(ref _shapeEpoch, next.Epoch);
            if (policyMoved)
            {
                Volatile.Write(ref _policyEpoch, next.Epoch);
            }
        }
        else
        {
            // The numbers or the policies moved and the shape did not, so the per-table shapes and
            // their epochs are the ones already held; what is replaced is what the next comparison
            // reads, and the version the planner now holds where a policy moved.
            Volatile.Write(ref _shape, shape);
            if (policiesMoved)
            {
                _shapeVersion = nextShapeVersion;
            }
        }

        _policies = policies;
        BeforeCatalog?.Invoke();
        Volatile.Write(ref _catalog, next);
        Stamped(next.Epoch, version, clock);
        _log.LogInformation(
            "catalog refreshed: epoch {Epoch} -> {NextEpoch}, {Sources} sources, {Tables} tables, "
            + "{Change} (shape epoch {ShapeEpoch}, {Moved} statistics published{Deferred})",
            current.Epoch,
            next.Epoch,
            schemas.Count,
            schemas.Sum(s => s.Tables.Count),
            schemaChange
                ? $"shape changed in {changed.Count} table(s), {removed.Count} removed"
                : policiesMoved ? "policies only" : "data only",
            ShapeEpoch,
            sent,
            behind ? ", the rest deferred" : string.Empty);
        return (next.Epoch, behind);
    }

    /// <summary>
    /// Installs one shape version (D271 (b), (d)): a delta naming the changed and removed tables when
    /// the planner still holds the version this engine last registered, and the whole catalog
    /// otherwise — which is also what a delta falls back to when the planner reports its base gone.
    /// </summary>
    private ValueTask RegisterShapeAsync(
        CatalogContext next,
        string shapeVersion,
        IReadOnlyList<TableKey> changed,
        IReadOnlyList<TableKey> removed,
        CancellationToken ct) =>
        RegisterShapeAsync(next, shapeVersion, changed, removed, policiesOnly: false, ct);

    /// <summary>
    /// The same for a refresh that moved the join policy or a cost profile and no table's shape
    /// (F145): a delta that names every schema without its tables, so the planner replaces the
    /// catalog's and each schema's properties and keeps every table — and every prepared plan stays
    /// current, since no table's shape epoch moves.
    /// </summary>
    private ValueTask RegisterPoliciesAsync(CatalogContext next, string shapeVersion, CancellationToken ct) =>
        RegisterShapeAsync(next, shapeVersion, [], [], policiesOnly: true, ct);

    private async ValueTask RegisterShapeAsync(
        CatalogContext next,
        string shapeVersion,
        IReadOnlyList<TableKey> changed,
        IReadOnlyList<TableKey> removed,
        bool policiesOnly,
        CancellationToken ct)
    {
        var whole = new CatalogRegistration
        {
            Catalog = next,
            InstanceId = _instanceId,
            ShapeVersion = shapeVersion,
        };

        if (!_options.Planner.AcceptsCatalogDeltas || _registeredShapeVersion.Length == 0)
        {
            await _options.Planner.RegisterCatalogAsync(whole, ct).ConfigureAwait(false);
            _registeredShapeVersion = shapeVersion;
            return;
        }

        var delta = new CatalogRegistration
        {
            Catalog = Delta(next, changed, propertiesOfEverySchema: policiesOnly),
            InstanceId = _instanceId,
            ShapeVersion = shapeVersion,
            BaseShapeVersion = _registeredShapeVersion,
            RemovedTables = [.. removed.Select(t => $"{t.Schema}.{t.Table}")],
        };

        try
        {
            await _options.Planner.RegisterCatalogAsync(delta, ct).ConfigureAwait(false);
        }
        catch (PlanningException failure) when (failure.Kind == PlanErrorKinds.UnknownCatalogVersion)
        {
            // The planner no longer holds the base — it evicted it, or it restarted. Memory policy,
            // recovered here: the whole catalog, and the numbers with it, because a planner that lost
            // the base lost those too.
            _log.LogDebug(
                "the planner no longer holds catalog version {Base}; registering the catalog whole",
                _registeredShapeVersion);
            await _options.Planner.RegisterCatalogAsync(whole, ct).ConfigureAwait(false);
            await _registering.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await RegisterNumbersAsync(next, CatalogShape.Of(next), tables: null, ct).ConfigureAwait(false);
            }
            finally
            {
                _registering.Release();
            }
        }

        _registeredShapeVersion = shapeVersion;
    }

    /// <summary>
    /// The catalog reduced to the tables whose shape changed (D271 (d)), each carried whole, inside
    /// the schema it belongs to and with that schema's own properties. The catalog's own properties —
    /// the id, the epoch, the join policy, the associations — travel whole, because they are small
    /// and a delta that could leave one of them behind would be a second thing to reason about.
    /// </summary>
    private static CatalogContext Delta(CatalogContext next, IReadOnlyList<TableKey> changed) =>
        Delta(next, changed, propertiesOfEverySchema: false);

    /// <summary>
    /// The delta a registration sends: the catalog's own properties whole, and the schemas whose tables
    /// changed with only those tables. With <paramref name="propertiesOfEverySchema"/>, every schema
    /// is named with no tables at all, which the planner reads as that schema's properties replaced and
    /// its tables kept — the shape of a refresh that moved a policy and nothing else (F145).
    /// </summary>
    private static CatalogContext Delta(
        CatalogContext next, IReadOnlyList<TableKey> changed, bool propertiesOfEverySchema)
    {
        var schemas = new List<SchemaDescriptor>();
        foreach (var schema in next.Schemas)
        {
            var tables = schema.Tables
                .Where(t => changed.Contains(new TableKey(schema.SourceId, schema.Name, t.Name)))
                .ToList();
            if (tables.Count == 0 && !propertiesOfEverySchema)
            {
                continue;
            }

            schemas.Add(new SchemaDescriptor
            {
                SourceId = schema.SourceId,
                Name = schema.Name,
                Kind = schema.Kind,
                Dialect = schema.Dialect,
                Capabilities = schema.Capabilities,
                DialectProfile = schema.DialectProfile,
                CostProfile = schema.CostProfile,
                Tables = tables,
                Functions = schema.Functions,
                TrustSourceRowLevelSecurity = schema.TrustSourceRowLevelSecurity,
                Zone = schema.Zone,
                Catalog = schema.Catalog,
            });
        }

        return new CatalogContext
        {
            ContextId = next.ContextId,
            Epoch = next.Epoch,
            Schemas = schemas,
            Associations = next.Associations,
            JoinPolicy = next.JoinPolicy,
        };
    }

    /// <summary>
    /// The cadence's callback. A scheduled refresh that fails is logged and dropped: the engine
    /// keeps the epoch it has, and the next tick tries again.
    /// </summary>
    private void RefreshOnSchedule() => _ = RefreshQuietlyAsync();

    private async Task RefreshQuietlyAsync()
    {
        try
        {
            await RefreshCatalogAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _log.LogWarning(
                failure,
                "scheduled catalog refresh failed; staying on epoch {Epoch}",
                Catalog.Epoch);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_refreshTimer is not null)
        {
            await _refreshTimer.DisposeAsync().ConfigureAwait(false);
        }

        await StopBackgroundPlanningAsync().ConfigureAwait(false);

        await _refreshing.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ReleaseClaims(_sourceRegistrations, _identity);
        }
        finally
        {
            _refreshing.Release();
        }

        _arenas.Dispose();
        _refreshing.Dispose();

        // The planner client goes with the last engine using it, and not before (F290).
        if (Interlocked.Exchange(ref _plannerReleased, 1) == 0
            && PlannerLeases.Release(_options.Planner, retire: true))
        {
            await _options.Planner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private int _plannerReleased;

    internal ExecutionSettings Settings => _settings;

    /// <summary>What the engine was made with, for an engine made beside it on the same planner.</summary>
    internal ChalkEngineOptions Options => _options;

    /// <summary>
    /// The engine's own pool of arenas: one is rented for every execution that brings neither an
    /// arena nor a pool of its own (<c>08-execution-arena.md</c> §2.1). Read-only — it is built from
    /// <c>ExecutionOptions.Arena</c> and <c>ExecutionOptions.ArenaPoolSize</c>, it is unnamed, and
    /// disposing the engine disposes it. A host that wants memory kept apart from this builds its own
    /// <see cref="ArenaPool"/> and passes it to an execution (D258).
    /// </summary>
    public ArenaPool Arenas => _arenas;

    internal ILogger Log => _log;

    /// <summary>The host's logger factory, or a null one: what an extension such as the ADO.NET provider logs through.</summary>
    internal ILoggerFactory LoggerFactory { get; }

    /// <summary>
    /// The engine's planning log, under its own category so that a host can keep it alone: background
    /// runs, the plans they take in, the planner's word on a margin.
    /// </summary>
    internal ILogger PlanningLog { get; }

    /// <summary>What times this engine's own upkeep, as its idle arenas': never what a statement reads as now.</summary>
    internal TimeProvider Clock => _options.Execution.TimeProvider;

    /// <summary>Plans one rendered statement against the version the engine currently holds.</summary>
    internal ValueTask<PlanResult> PlanAsync(string sql, PrepareOptions options, CancellationToken ct) =>
        PlanAsync(sql, options, context: null, ct);

    /// <summary>The same, with the values this statement binds by name (step 26).</summary>
    internal ValueTask<PlanResult> PlanAsync(
        string sql,
        PrepareOptions options,
        RequestContext? context,
        CancellationToken ct) =>
        PlanAsync(sql, options, context, narrowFrom: 0, ct);

    /// <summary>The same, with what this request expects its parameters to be worth (D284).</summary>
    internal ValueTask<PlanResult> PlanAsync(
        string sql,
        PrepareOptions options,
        RequestContext? context,
        IReadOnlyList<ParameterValueHint> hints,
        CancellationToken ct) =>
        PlanAsync(sql, options, context, narrowFrom: 0, hints, ct);

    /// <summary>
    /// The same, naming the plan this one narrows. A hint: the context is already the union,
    /// so the plan is the same whether the sidecar still holds that one's tree or converts again.
    /// </summary>
    internal ValueTask<PlanResult> PlanAsync(
        string sql,
        PrepareOptions options,
        RequestContext? context,
        ulong narrowFrom,
        CancellationToken ct) =>
        PlanAsync(sql, options, context, narrowFrom, [], knownPlanDigest: 0, pricePlans: false, cheaperBy: null, ct);

    /// <summary>The same, with this request's parameter value hints (D284).</summary>
    internal ValueTask<PlanResult> PlanAsync(
        string sql,
        PrepareOptions options,
        RequestContext? context,
        ulong narrowFrom,
        IReadOnlyList<ParameterValueHint> hints,
        CancellationToken ct) =>
        PlanAsync(sql, options, context, narrowFrom, hints, knownPlanDigest: 0, pricePlans: false, cheaperBy: null, ct);

    /// <summary>
    /// A statement planned again in the background, naming the plan it runs: a planner that comes to
    /// that plan says so and sends none, which the statement then keeps. With
    /// <paramref name="pricePlans"/>, the planner keeps the plan it answers with, and prices the one
    /// named when it keeps it (design 70 §3); with <paramref name="cheaperBy"/> too, it holds back a
    /// plan that does not save that fraction of the named plan's cost, and sends none.
    /// </summary>
    internal ValueTask<PlanResult> PlanAgainAsync(
        string sql,
        PrepareOptions options,
        RequestContext? context,
        IReadOnlyList<ParameterValueHint> hints,
        ulong knownPlanDigest,
        bool pricePlans,
        double? cheaperBy,
        CancellationToken ct) =>
        PlanAsync(sql, options, context, narrowFrom: 0, hints, knownPlanDigest, pricePlans, cheaperBy, ct);

    /// <summary>The same, naming a plan the caller holds, whose digest the planner may answer with.</summary>
    private async ValueTask<PlanResult> PlanAsync(
        string sql,
        PrepareOptions options,
        RequestContext? context,
        ulong narrowFrom,
        IReadOnlyList<ParameterValueHint> hints,
        ulong knownPlanDigest,
        bool pricePlans,
        double? cheaperBy,
        CancellationToken ct)
    {
        CheckVocabulary(options);
        await EnsureSharedCatalogCurrentAsync(ct).ConfigureAwait(false);

        // Nothing is registered here since D271 (b): the catalog crossed the wire when its version
        // was minted, and a prepare against a steady catalog carries no catalog bytes at all. What it
        // carries instead is the two versions, and a planner that does not hold the shape answers by
        // name — which is recovered below, not reported.

        // This statement's own options, or the engine's (D234). One whole or the other, because a
        // half-overridden budget is a budget nobody wrote.
        var planning = options.Planning ?? _options.Planning;
        // A planning a stop could address needs a name, and only such a planning gets one: a
        // prepare with no stop token sends no id and takes no entry in the sidecar's registry.
        var requestId = planning.StopToken.CanBeCanceled ? Guid.NewGuid().ToString("n") : string.Empty;

        // The epoch the planner is asked for, and the counts a prepared statement keeps to judge drift
        // by (D342): the planner's, which are what the plan is made on, and which a refresh that
        // deferred its planning has left behind the catalog's (design 69 §4). Read before the
        // versions: a refresh between the reads gives the plan newer numbers than the ones kept, which
        // can make the statement stale once too often but never hides a drift.
        var catalog = Catalog;
        CatalogContext plannedOn;
        lock (_plannedGate)
        {
            plannedOn = _plannerCatalog;
        }

        var request = new PlanRequest
        {
            Sql = sql,
            ContextId = catalog.ContextId,
            CatalogEpoch = catalog.Epoch,
            InstanceId = _instanceId,
            ShapeVersion = _shapeVersion,
            StatisticsVersion = _statisticsVersion,
            ClientIrVersion = IrVersion.Current,
            Context = context,
            NarrowFrom = narrowFrom,
            ParameterTypes = options.ParameterTypes ?? [],
            ParameterSameAs = options.ParameterSameAs ?? [],
            Planning = planning,
            PlanningRequestId = requestId,
            Redaction = RedactionFor(options),
            ParameterHints = hints,
            KnownPlanDigest = knownPlanDigest,
            PricePlans = pricePlans,
            CheaperBy = cheaperBy,
            Options = new Chalk.Client.PlannerOptions
            {
                Pushdown = options.Pushdown,
                IncludePlanText = options.IncludePlanText,
                VerbosePlanText = options.VerbosePlanText,
                Conformance = options.Conformance,
                Dialect = options.Dialect,
                Database = options.Database,
                Libraries = options.Libraries,
                DisabledCapabilities = options.DisabledCapabilities,
                JoinPolicy = options.JoinPolicy,
                TotalOrdering = options.TotalOrdering,
                ResultKey = options.ResultKey,
                Extensions = options.Extensions,
            },
        };

        // The stop token, wired to the second RPC for as long as this call is in flight. The
        // registration is disposed whatever happens, so a token a host keeps for the life of a page
        // does not accumulate one callback per prepare.
        using var stop = planning.StopToken.CanBeCanceled
            ? planning.StopToken.Register(
                static state =>
                {
                    var (planner, id, log) = ((IQueryPlanner, string, ILogger))state!;
                    // Fire and forget on purpose: a stop is advice, the plan comes back on the Plan
                    // call, and nothing here should be able to fail a prepare.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await planner.StopPlanningAsync(id, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            log.LogDebug(e, "stop for planning {RequestId} was not delivered", id);
                        }
                    });
                },
                (_options.Planner, requestId, _log))
            : default;

        // A request this engine has already seen refused is refused again without asking the planner
        // (D330), carrying the one model the first refusal built. No key is computed until something
        // has been remembered, so an engine that is never refused pays nothing for this.
        var refusalKey = _refusals.Any ? RefusalMemo.Key(request) : null;
        if (refusalKey is not null && _refusals.Find(refusalKey) is { } remembered)
        {
            throw remembered.Refuse();
        }

        PlanResult result;
        try
        {
            try
            {
                result = await _options.Planner.PlanAsync(request, ct).ConfigureAwait(false);
            }
            catch (PlanningException failure) when (failure.Kind == PlanErrorKinds.UnknownCatalogVersion)
            {
                // The planner evicted this version, or it restarted (D271 (b), (e)). Memory policy
                // and never correctness: register the version again and retry exactly once. A host
                // sees nothing — no callback, no re-prepare, no error — which is what makes the
                // planner's bounds and its lifetime its own business.
                _log.LogDebug(
                    "the planner does not hold catalog version {Version}; registering it and retrying once",
                    request.ShapeVersion);
                await ReregisterAsync(ct).ConfigureAwait(false);
                result = await _options.Planner.PlanAsync(request, ct).ConfigureAwait(false);
            }
        }
        catch (Chalk.Entitlements.EntitlementException refused)
        {
            // What was refused as a host reads it, and the table model in the layouts this engine
            // declares its schemas in (D329); remembered for the next identical request (D330).
            if (refused.Refusals.Count == 0 && refused.WireError is { } wire)
            {
                refused.Refusals = Chalk.Entitlements.EntitlementRefusal.From(wire, _settings.OutputStrings);
            }

            _refusals.Remember(new RefusalMemo.Remembered(
                refusalKey ?? RefusalMemo.Key(request),
                refused.Violations,
                refused.PlannerMessage,
                refused.Position,
                refused.Refusals));
            throw;
        }

        // No plan came back, as the caller holds this one, or keeps it for the margin it set: nothing
        // to check.
        if (result.Unchanged || result.Held)
        {
            result.PlannedOn = plannedOn;
            result.PlannedOnVersion = request.StatisticsVersion;
            return result;
        }

        // A plan is checked, and compiled, against the catalog it was made on or a later one, never an earlier.
        await WholeAsync(ct).ConfigureAwait(false);

        // The entitlement invariant, re-established from *this* catalog and never from the planner's claim,
        // before anything executes. It is given the client's own answer to "is this table entitled,
        // and how many columns has it", and it walks the physical plan to see whether that can be believed.
        // The clause that compares the plan against a *report* needs the report, so it is the entitlement
        // wrapper that asks for it; this clause is catalog data and stays here, where every prepare passes.
        try
        {
            PlanValidator.Validate(
                result.Plan,
                new PlanValidationOptions
                {
                    EntitledTables = EntitledColumnCount,
                    PopulationAggregates = IsPopulationAggregate,
                    NestingLimit = PlanNestingLimit,
                });
        }
        catch (PlanTooDeepException tooDeep)
        {
            // The one limit, held here for a planner that hands over a plan without parsing one
            // (F102, F161): refused by name, never as the stack overflow reading it could be.
            throw new PlanningException(
                ChalkErrorCodes.PlanTooDeep,
                PlanErrorKinds.Internal, tooDeep.Message, position: null, planningState: null, tooDeep);
        }
        catch (ChalkException) when (!IsCurrent(result.Plan))
        {
            // Right for the policy it was made under, which has changed since: out of use, and to be made again.
            RequireCurrentCatalog(result.Plan);
            throw;
        }

        result.PlannedOn = plannedOn;
        result.PlannedOnVersion = request.StatisticsVersion;
        return result;
    }

    /// <summary>
    /// Registers the versions this engine currently holds, whole, after a planner reported one of
    /// them unknown (D271 (b)). Whole rather than as a delta, because a planner that lost a version
    /// has no base to apply one to; and both versions, because it lost the statistics with the shape.
    /// </summary>
    /// <remarks>
    /// Under its own lock and not the refresh lock: this runs from a prepare, and a prepare that
    /// waited behind a refresh it does not need would turn a recovery into a queue. Two prepares that
    /// race here register once and the second finds the version already registered, which the
    /// planner treats as a no-op anyway.
    /// </remarks>
    private async ValueTask ReregisterAsync(CancellationToken ct)
    {
        await _registering.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var catalog = Catalog;
            var shapeVersion = _shapeVersion;
            await _options.Planner.RegisterCatalogAsync(
                new CatalogRegistration
                {
                    Catalog = catalog,
                    InstanceId = _instanceId,
                    ShapeVersion = shapeVersion,
                },
                ct).ConfigureAwait(false);

            // The numbers whole, under a version minted now, so that a planner which kept newer ones
            // takes these all the same and holds exactly what this engine records it holds.
            await RegisterNumbersAsync(catalog, CatalogShape.Of(catalog), tables: null, ct).ConfigureAwait(false);
            _registeredShapeVersion = shapeVersion;
        }
        finally
        {
            _registering.Release();
        }
    }

    /// <summary>
    /// What this prepare asks to have redacted, or null when it asks for nothing — which is the
    /// default and every statement of an engine that never turns redaction on (D262).
    /// </summary>
    internal RedactionRequest? RedactionFor(PrepareOptions options) =>
        options.IncludeRedactedSql ?? _options.Redaction.IncludeRedactedSql
            ? new RedactionRequest
            {
                Salt = Salt(),
                Scope = _options.Redaction.Scope,
                KeepStructural = _options.Redaction.KeepStructural,
            }
            : null;

    /// <summary>
    /// The salt every redaction of this engine is keyed by: the host's, or a random 32-byte one
    /// generated <em>once, on first use</em> (D262, design 37 §2). No property returns it — a salt
    /// a host did not supply is the engine's own secret, and one it did supply is already the
    /// host's.
    /// </summary>
    /// <remarks>
    /// Lazily, so an engine that never redacts never asks the operating system for entropy; and
    /// under a lock, so two prepares racing on first use cannot key one process's log lines two
    /// different ways.
    /// </remarks>
    private ReadOnlyMemory<byte> Salt()
    {
        if (!_options.Redaction.Salt.IsEmpty)
        {
            return _options.Redaction.Salt;
        }

        var generated = Volatile.Read(ref _redactionSalt);
        if (generated is not null)
        {
            return generated;
        }

        lock (_redactionSaltLock)
        {
            _redactionSalt ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            return _redactionSalt;
        }
    }

    private readonly Lock _redactionSaltLock = new();
    private byte[]? _redactionSalt;

    /// <summary>
    /// Redacts a statement this engine never prepared (D262) — above all one that failed to parse,
    /// which is where a host most wants a text it can keep. Paid per call, and keyed by the same
    /// salt every prepared statement of this engine is.
    /// </summary>
    public ValueTask<RedactedSql> RedactSqlAsync(string sql, CancellationToken ct = default) =>
        RedactSqlAsync(sql, SqlConformance.Default, ct);

    /// <summary>
    /// The same, saying which dialect the text is written in (D34, D259), so the token fallback
    /// lexes it with the grammar a prepare would have used.
    /// </summary>
    public ValueTask<RedactedSql> RedactSqlAsync(
        string sql, SqlConformance conformance, CancellationToken ct = default) =>
        RedactSqlAsync(sql, conformance, StatementDialect.ChalkQL, ct);

    /// <summary>The same, for text written in another database's SQL.</summary>
    internal async ValueTask<RedactedSql> RedactSqlAsync(
        string sql, SqlConformance conformance, StatementDialect dialect, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sql);

        // A named parameter is rewritten to `?` exactly as a prepare rewrites it, and the name is
        // put back into the text that comes back, so the statement reads as the host wrote it
        // (D287). Any other style, and any text the rewrite cannot read, goes as it is: this call
        // exists above all for text that failed to parse, and is not the place to refuse one.
        var text = sql;
        IReadOnlyList<string>? names = null;
        try
        {
            var rewriter = ParameterRewriter.Parse(sql, dialect);
            if (rewriter.Style == ParameterStyle.Named)
            {
                var rendered = rewriter.Render(rewriter.PrepareShape());
                text = rendered.Sql;
                names = rewriter.SlotNames(rendered);
            }
        }
        catch (ArgumentException)
        {
            // Mixed styles, or a gap in the ordinals: not a statement a prepare would take.
        }

        var redacted = await _options.Planner.RedactSqlAsync(
            new RedactSqlRequest
            {
                Sql = text,
                Conformance = conformance,
                Dialect = dialect,
                Redaction = new RedactionRequest
                {
                    Salt = Salt(),
                    Scope = _options.Redaction.Scope,
                    KeepStructural = _options.Redaction.KeepStructural,
                },
            },
            ct).ConfigureAwait(false);
        if (names is null)
        {
            return redacted;
        }

        return new RedactedSql
        {
            Sql = ParameterNames.Substitute(redacted.Sql, names, indexed: false),
            Parsed = redacted.Parsed,
            StructuralHash = redacted.StructuralHash,
        };
    }

    /// <summary>The one nesting limit every read of a plan applies: the planner's (F102, F161).</summary>
    internal int PlanNestingLimit => _options.Planner.PlanNestingLimit;

    /// <summary>
    /// How many columns this table has, when this client's own catalog says it carries an
    /// entitlement, and null when it does not — the one question I-IR-E asks of the catalog.
    /// </summary>
    internal int? EntitledColumnCount(Chalk.Ir.TableRef table)
    {
        foreach (var schema in Catalog.Schemas)
        {
            if (!string.Equals(schema.SourceId, table.SourceId, StringComparison.Ordinal)
                || !string.Equals(schema.Name, table.Schema, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var declared in schema.Tables)
            {
                if (string.Equals(declared.Name, table.Table, StringComparison.OrdinalIgnoreCase))
                {
                    return declared.Entitlement is null ? null : declared.Columns.Count;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Whether this client's own catalog declares the user aggregate a plan names — <c>schema.name</c>,
    /// as a measure spells it — <c>Population()</c> (D295): the second question I-IR-E asks of the
    /// catalog, of an aggregate over a population-only column.
    /// </summary>
    internal bool IsPopulationAggregate(string qualified)
    {
        var dot = qualified.LastIndexOf('.');
        var schemaName = dot < 0 ? null : qualified[..dot];
        var name = dot < 0 ? qualified : qualified[(dot + 1)..];
        var schema = schemaName is null ? Catalog.Schemas.FirstOrDefault() : Catalog.FindSchema(schemaName);
        return schema?.FindFunction(name) is { Kind: Chalk.Ir.FunctionKind.Aggregate, Population: true };
    }

    /// <summary>
    /// The catalog with the host's cross-source join policy in it (D104). Called at engine creation
    /// and on every refresh — and given the catalog it is about to describe, so a policy may read
    /// the sources it will be planning joins between. A null policy leaves the shipped default,
    /// which is adaptive everywhere.
    /// </summary>
    private static CatalogContext WithJoinPolicy(CatalogContext catalog, ICrossSourceJoinPolicy? policy)
    {
        if (policy is null)
        {
            return catalog;
        }

        var built = policy.Build(catalog)
            ?? throw new InvalidOperationException(
                $"{policy.GetType().Name}.Build returned null; a cross-source join policy must "
                + "return a descriptor, and CrossSourceJoinPolicy.Default is the shipped one.");
        return new CatalogContext
        {
            ContextId = catalog.ContextId,
            Epoch = catalog.Epoch,
            Schemas = catalog.Schemas,
            Associations = catalog.Associations,
            JoinPolicy = built,
        };
    }

    /// <summary>Compiles a plan against the live catalog and sources.</summary>
    internal CompiledPlan Compile(Plan plan)
    {
        RequireCurrentCatalog(plan);
        return PlanCompiler.Compile(plan, Catalog, _sources, _settings);
    }

    /// <summary>
    /// The same, with each pushed query's text redacted first when this prepare asked for that
    /// (D262). One round trip per distinct pushed query, at prepare and never at execution: the
    /// failure path quotes what was computed here and makes no call of its own.
    /// </summary>
    internal async ValueTask<CompiledPlan> CompileAsync(
        Plan plan, PrepareOptions options, RequestContext? context, CancellationToken ct)
    {
        RequireCurrentCatalog(plan);
        if (RedactionFor(options) is not { } redaction)
        {
            return PlanCompiler.Compile(plan, Catalog, _sources, _settings);
        }

        Dictionary<string, string>? redacted = null;
        foreach (var text in PushedQueryTexts(plan))
        {
            redacted ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (redacted.ContainsKey(text))
            {
                continue;
            }

            var result = await _options.Planner.RedactSqlAsync(
                new RedactSqlRequest
                {
                    Sql = text,
                    Conformance = options.Conformance,
                    Redaction = redaction,
                    // A folded value in the pushed text is labelled with the name it was bound
                    // under, which the sidecar can only do from the context that folded it (D286).
                    Context = context,
                },
                ct).ConfigureAwait(false);
            redacted[text] = result.Sql;
        }

        return PlanCompiler.Compile(plan, Catalog, _sources, _settings, redacted);
    }

    /// <summary>
    /// Every pushed query text in the plan, which is what a source failure quotes (D262). One case
    /// covers them all: a lookup join's own query is a <c>RemoteQuery</c> subtree, and
    /// <see cref="PlanWalker"/> descends into both its branches. Empty for a plan that pushes
    /// nothing, which is every plan over a single in-process source.
    /// </summary>
    private static IEnumerable<string> PushedQueryTexts(Plan plan)
    {
        foreach (var rel in PlanWalker.Rels(plan))
        {
            if (rel.KindCase == Rel.KindOneofCase.RemoteQuery
                && rel.RemoteQuery.QueryText.Length > 0)
            {
                yield return rel.RemoteQuery.QueryText;
            }
        }
    }

    /// <summary>
    /// A stale plan run against a changed schema is a wrong-answer bug, so this is checked before
    /// every compilation and every execution.
    /// </summary>
    internal void RequireCurrentCatalog(Plan plan) => RequireCurrentCatalog(plan, TablesRead(plan));

    /// <summary>
    /// The same, given the tables this plan reads, which a <see cref="PreparedQuery"/> collected once
    /// when it was prepared rather than on every execution.
    /// </summary>
    internal void RequireCurrentCatalog(Plan plan, IReadOnlyList<TableKey>? tables)
    {
        if (!string.Equals(plan.ContextId, Catalog.ContextId, StringComparison.Ordinal))
        {
            throw new StalePlanException(
                plan.ContextId, plan.CatalogEpoch, Catalog.ContextId, Catalog.Epoch);
        }

        if (plan.CatalogEpoch < Volatile.Read(ref _policyEpoch))
        {
            throw new StalePlanException(
                plan.ContextId, plan.CatalogEpoch, Catalog.ContextId, Catalog.Epoch);
        }

        if (tables is null)
        {
            // No honest list of tables (a pushed query whose subtree is absent): the whole catalog's
            // shape epoch decides, as it did before D271 (d). A shared source refreshed by another
            // engine is conservatively stale until this engine has re-described it.
            if (!SharedShapesCurrent() || plan.CatalogEpoch < ShapeEpoch)
            {
                throw new StalePlanException(
                    plan.ContextId, plan.CatalogEpoch, Catalog.ContextId, Catalog.Epoch);
            }

            return;
        }

        if (StaleTable(plan, tables) is { } stale)
        {
            throw new StalePlanException(
                plan.ContextId,
                plan.CatalogEpoch,
                Catalog.ContextId,
                Catalog.Epoch,
                $"{stale.Schema}.{stale.Table}");
        }
    }

    /// <summary>
    /// Whether a plan is still one this engine may run: the same catalog, the same access policies, and
    /// no table <em>it reads</em> changed shape since it was planned (D260 §2, per table since D271 (d)). A refresh
    /// that replaced rows or moved statistics leaves every shape where it was, and a refresh that
    /// changed one table's shape strands only the plans that read that table — the compiled plan
    /// holds column positions and source references for the tables it reads, and nothing else.
    /// </summary>
    internal bool IsCurrent(Plan plan) => IsCurrent(plan, TablesRead(plan));

    /// <inheritdoc cref="IsCurrent(Plan)"/>
    internal bool IsCurrent(Plan plan, IReadOnlyList<TableKey>? tables) =>
        string.Equals(plan.ContextId, Catalog.ContextId, StringComparison.Ordinal)
        && plan.CatalogEpoch >= Volatile.Read(ref _policyEpoch)
        && (tables is null
            ? SharedShapesCurrent() && plan.CatalogEpoch >= ShapeEpoch
            : StaleTable(plan, tables) is null);

    /// <summary>
    /// The first table this plan reads whose shape has moved since it was planned, or null when none
    /// has. A table the catalog no longer declares counts as moved: it cannot be scanned at all.
    /// </summary>
    private TableKey? StaleTable(Plan plan, IReadOnlyList<TableKey> tables)
    {
        var epochs = Volatile.Read(ref _tableShapeEpochs);
        var live = Catalog;
        for (var i = 0; i < tables.Count; i++)
        {
            var table = tables[i];
            if (!SharedShapeCurrent(table.SourceId))
            {
                return table;
            }

            if (epochs.TryGetValue(table, out var changedAt))
            {
                if (changedAt > plan.CatalogEpoch)
                {
                    return table;
                }

                continue;
            }

            // Not in the map: either it has never changed shape, or the catalog has dropped it.
            if (!Declares(live, table))
            {
                return table;
            }
        }

        return null;
    }

    private static bool Declares(CatalogContext catalog, TableKey table)
    {
        // Indexed rather than enumerated, as a view asks at every update (F244).
        var schemas = catalog.Schemas;
        for (var i = 0; i < schemas.Count; i++)
        {
            var schema = schemas[i];
            if (!string.Equals(schema.SourceId, table.SourceId, StringComparison.Ordinal)
                || !string.Equals(schema.Name, table.Schema, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tables = schema.Tables;
            for (var j = 0; j < tables.Count; j++)
            {
                if (string.Equals(tables[j].Name, table.Table, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Every table this plan reads, from its reads and index lookups and from the ones inside a
    /// pushed <c>RemoteQuery</c> — which <see cref="PlanWalker"/> stops at, because a pushed subtree
    /// is not an input. Collected once, when the statement is prepared, because it is what every
    /// staleness question then reads.
    /// </summary>
    /// <returns>
    /// Null when the plan holds a pushed query whose subtree it does not carry, and there is
    /// therefore no honest list of the tables it reads. Staleness then falls back to the whole
    /// catalog's shape epoch, which is what it was before D271 — conservative in the only direction
    /// that is safe.
    /// </returns>
    internal static IReadOnlyList<TableKey>? TablesRead(Plan plan)
    {
        List<TableKey> tables = [];
        if (!Collect(plan.Root, tables))
        {
            return null;
        }

        // A statement over several catalogs reads every table in a catalog's part, beside the root.
        for (var i = 0; i < plan.Shared.Count; i++)
        {
            if (plan.Shared[i].Catalog.Length > 0 && !Collect(plan.Shared[i].Rel, tables))
            {
                return null;
            }
        }

        return tables;
    }

    private static bool Collect(Rel? root, List<TableKey> tables)
    {
        if (root is null)
        {
            return true;
        }

        // The inclusive walk: a table read only under a pushed query is read by this statement, and
        // its staleness is this statement's (F92, ADR 0057 §4). A remote query that carries no
        // pushed plan is one whose reads cannot be enumerated at all, and the answer is "unknown"
        // rather than "none" — which is what the null return means to the caller.
        foreach (var rel in PlanWalker.Rels(root))
        {
            switch (rel.KindCase)
            {
                case Rel.KindOneofCase.Read:
                    Add(tables, rel.Read.Table);
                    break;
                case Rel.KindOneofCase.IndexLookup:
                    Add(tables, rel.IndexLookup.Table);
                    break;
                case Rel.KindOneofCase.RemoteQuery:
                    if (rel.RemoteQuery.PushedPlan is null)
                    {
                        return false;
                    }

                    break;
                default:
                    break;
            }
        }

        return true;
    }

    private static void Add(List<TableKey> tables, TableRef? table)
    {
        if (table is null)
        {
            return;
        }

        var key = new TableKey(table.SourceId, table.Schema, table.Table);
        if (!tables.Contains(key))
        {
            tables.Add(key);
        }
    }

    private static void RequireNamed(PreparedQuery query)
    {
        if (query.ParameterStyle is not (ParameterStyle.Named or ParameterStyle.None))
        {
            throw new ArgumentException(
                $"this statement uses {query.ParameterStyle} parameters; bind them with a list, not by name");
        }
    }

    [LoggerMessage(
        LogLevel.Information,
        "chalk engine ready: {Sources} sources, batch size {BatchSize}, {Engine} engine, {Output} output; " +
        "{ArenaPoolSize} pooled arenas x {RetainBytes} retained bytes = at most {WorstCaseBytes} bytes " +
        "held between executions, {Budget} per execution")]
    partial void LogChalkEngineReady(
        int sources,
        int batchSize,
        ExecutionEngine engine,
        OutputMemory output,
        int arenaPoolSize,
        long retainBytes,
        long worstCaseBytes,
        string budget);
}
