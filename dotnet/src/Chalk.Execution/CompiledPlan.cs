using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Execution.Operators;
using Chalk.Execution.Reference;
using Chalk.Execution.Vectors;
using Chalk.Sources;
using ArrowSchema = Apache.Arrow.Schema;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Execution;

/// <summary>
/// A plan that has been validated, resolved, and turned into an operator factory. Every
/// execution builds its own operator tree; everything the tree works in — data-shaped and
/// plan-shaped alike — comes from that execution's <see cref="ExecutionArena"/>.
/// </summary>
internal sealed class CompiledPlan
{
    private readonly OperatorFactory _root;
    private readonly ExecutionSettings _settings;
    private readonly CatalogContext _catalog;
    private readonly IReadOnlyDictionary<string, ISourceRuntime> _sources;
    private readonly ChalkType[] _outputTypes;

    /// <summary>
    /// A concurrent execution that finds the slot empty simply builds its own, so there is no contention
    /// and no pooling policy to tune.
    /// </summary>
    private ExecutionTree? _spare;

    internal CompiledPlan(
        Ir.Plan plan,
        ArrowSchema outputSchema,
        IReadOnlyList<ChalkType> parameterTypes,
        IReadOnlyList<Ir.BoundScalar> boundScalars,
        IReadOnlyList<ChalkType> outputTypes,
        OperatorFactory root,
        CatalogContext catalog,
        IReadOnlyDictionary<string, ISourceRuntime> sources,
        ExecutionSettings settings)
    {
        Plan = plan;
        OutputSchema = outputSchema;
        ParameterTypes = parameterTypes;
        BoundScalars = boundScalars;
        _boundTypes = [.. parameterTypes, .. boundScalars.Select(s => ChalkType.FromProto(s.Type))];
        _outputTypes = [.. outputTypes];
        _root = root;
        _catalog = catalog;
        _sources = sources;
        _settings = settings;
    }

    private readonly ChalkType[] _boundTypes;

    /// <summary>The types an execution binds: the statement's parameters, then the plan's bound scalars.</summary>
    internal IReadOnlyList<ChalkType> BoundTypes => _boundTypes;

    /// <summary>What the plan was compiled against, for a maintained plan to compile it again (D343).</summary>
    internal CatalogContext Catalog => _catalog;

    internal IReadOnlyDictionary<string, ISourceRuntime> Sources => _sources;

    internal ExecutionSettings Settings => _settings;

    /// <summary>
    /// How each expression-evaluating operator's subtrees were shared (D299), by operator path — for
    /// tests, which read how many nodes an operator shares and how often they ran. Empty for a plan
    /// that evaluates no expression.
    /// </summary>
    internal IReadOnlyDictionary<string, Expressions.SharingTally> Sharing { get; init; } =
        new Dictionary<string, Expressions.SharingTally>();

    /// <summary>
    /// The parameters this plan uses as LIKE patterns (D312), checked when it is executed —
    /// <see cref="ExecuteAsync(IReadOnlyList{object?}, ExecutionStats, ExecutionArena?, CancellationToken)"/>
    /// checks them eagerly, and so does the client before it starts an execution.
    /// </summary>
    internal LikeParameters LikeParameters { get; init; } = LikeParameters.None;

    /// <summary>
    /// The context scalars this plan reads at execution, in slot order after
    /// <see cref="ParameterTypes"/> Empty under prepare-time binding.
    /// </summary>
    public IReadOnlyList<Ir.BoundScalar> BoundScalars { get; }

    public Ir.Plan Plan { get; }

    public ArrowSchema OutputSchema { get; }

    /// <summary>One per <c>DynamicParam.index</c>, as the planner inferred them.</summary>
    public IReadOnlyList<ChalkType> ParameterTypes { get; }

    /// <summary>
    /// Runs the plan. Parameter binding happens before anything is enumerated, so an
    /// <see cref="ArgumentException"/> naming the parameter arrives at the call, not mid-stream. The
    /// returned sequence is enumerated once; calling this again starts a fresh execution.
    /// </summary>
    /// <param name="stats"></param>
    /// <param name="arena">
    /// Where this execution's memory comes from. Null means a private one, created and disposed
    /// around the run — correct, but it starts cold, so the engine pools arenas instead. It comes
    /// before the token so the token stays last, as it does on <c>ChalkEngine</c> (ADR 0012, F7).
    /// </param>
    /// <param name="parameters"></param>
    /// <param name="ct"></param>
    public IAsyncEnumerable<RecordBatch> ExecuteAsync(
        IReadOnlyList<object?> parameters,
        ExecutionStats stats,
        ExecutionArena? arena = null,
        CancellationToken ct = default) =>
        ExecuteAsync(parameters, stats, relations: null, arena, ct);

    /// <summary>
    /// The same, with the relations this execution binds by name — what a <c>ContextTable</c>
    /// materialises from (16-entitlements.md §2, §4). Null and empty mean the same thing and are
    /// what every statement over a catalog without entitlements passes.
    /// </summary>
    internal IAsyncEnumerable<RecordBatch> ExecuteAsync(
        IReadOnlyList<object?> parameters,
        ExecutionStats stats,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<object?>>>? relations,
        ExecutionArena? arena = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(stats);
        LikeParameters.Validate(parameters);
        // The statement's own parameters, then this plan's bound scalars: one array, one index each.
        var bound = ParameterBinder.Bind(parameters, _boundTypes);
        return Run(bound, stats, relations, arena, ct);
    }

    /// <summary>
    /// Holds the arena for the length of the execution — claimed before the first batch, released
    /// after the last one or after a failure, so a second concurrent execution on the same arena is
    /// refused rather than corrupting it.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> Run(
        ScalarValue[] parameters,
        ExecutionStats stats,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<object?>>>? relations,
        ExecutionArena? supplied,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var arena = supplied ?? new ExecutionArena();
        arena.BeginExecution(stats);
        try
        {
            var batches = _settings.UseReferenceEngine
                ? new ReferenceExecutor(this, _catalog, _sources, _settings, relations)
                    .ExecuteAsync(parameters, stats, arena, ct)
                : Vectorised(parameters, stats, relations, arena, ct);

            await foreach (var batch in batches.WithCancellation(ct).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
        finally
        {
            arena.EndExecution();
            if (supplied is null)
            {
                arena.Dispose();
            }
        }
    }

    /// <summary>
    /// The pipeline's own batches, without the Arrow output boundary — what
    /// <c>15-zero-allocation-execution.md</c> §5's steady-state gate measures ("anywhere between a
    /// source and the root"). The batches are the root operator's reused slot: valid until the next
    /// one, never handed to a host. Tests and the benchmark only.
    /// </summary>
    internal async IAsyncEnumerable<ColumnarBatch> ExecuteColumnarAsync(
        IReadOnlyList<object?> parameters,
        ExecutionStats stats,
        ExecutionArena arena,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(stats);
        var bound = ParameterBinder.Bind(parameters, ParameterTypes);
        arena.BeginExecution(stats);
        var tree = Rent();
        tree.Context.ReadSet ??= NewReadSet();
        tree.Context.Begin(stats, arena, bound, PinNow(tree.Context.ReadSet, arena));

        // As in Vectorised: the token has to reach the tree before the first pull creates the
        // operators' enumerators.
        _ = tree.Root.ExecuteAsync(ct);

        var completed = false;
        try
        {
            while (true)
            {
                if (tree.Root.TryNext(out var batch))
                {
                    stats.AddRowsProduced(batch!.Count);
                    stats.AddBatchesProduced(1);
                    yield return batch;
                    continue;
                }

                if (tree.Root.IsDone || !await tree.Root.WaitAsync(ct).ConfigureAwait(false))
                {
                    break;
                }

                stats.AddRowsProduced(tree.Root.Current!.Count);
                stats.AddBatchesProduced(1);
                yield return tree.Root.Current!;
            }

            completed = true;
        }
        finally
        {
            await tree.Root.DisposeAsync().ConfigureAwait(false);
            Unpin(tree.Context.ReadSet, arena);
            tree.Context.End();
            arena.EndExecution();
            if (completed)
            {
                Return(tree);
            }
        }
    }

    /// <summary>The output row's logical types, in order. The reference executor builds batches from these.</summary>
    internal IReadOnlyList<ChalkType> OutputTypes => _outputTypes;

    /// <summary>
    /// The same plan with a decorated output schema, for the per-column disclosure the entitlement
    /// report carries (step 26, <c>docs/design/16-entitlements.md</c> §3.12): every batch then holds
    /// the <c>chalk.disclosure</c> field metadata a typed consumer reads.
    /// </summary>
    /// <remarks>
    /// The schema is decorated here rather than in <see cref="PlanCompiler"/> because the disclosure
    /// is in the planner's report and not in the plan: the compiler has no way to know it, and
    /// threading it through would put a policy word in every operator's constructor for nothing.
    /// The field order, names, types, and nullability are the compiler's own and are unchanged.
    /// </remarks>
    public CompiledPlan WithOutputSchema(ArrowSchema outputSchema)
    {
        ArgumentNullException.ThrowIfNull(outputSchema);
        if (outputSchema.FieldsList.Count != OutputSchema.FieldsList.Count)
        {
            throw new ArgumentException(
                "a decorated output schema must have the compiler's own fields, in order",
                nameof(outputSchema));
        }

        return new CompiledPlan(
            Plan, outputSchema, ParameterTypes, BoundScalars, _outputTypes, _root, _catalog, _sources,
            _settings)
        {
            Sharing = Sharing,
            LikeParameters = LikeParameters,
        };
    }

    /// <summary>
    /// The same plan at another batch size, for the gate measurements of
    /// <c>15-zero-allocation-execution.md</c> §5, which vary the batch count over one query. The
    /// operator factories read the batch size from the execution's settings, so nothing is
    /// recompiled; the copy has its own warm-tree slot, which is what makes each measurement
    /// independent.
    /// </summary>
    internal CompiledPlan WithBatchSize(int batchSize) => new(
        Plan,
        OutputSchema,
        ParameterTypes,
        BoundScalars,
        _outputTypes,
        _root,
        _catalog,
        _sources,
        new ExecutionSettings
        {
            BatchSize = batchSize,
            UseReferenceEngine = _settings.UseReferenceEngine,
            PooledOutput = _settings.PooledOutput,
            TimeProvider = _settings.TimeProvider,
            ValidateBatchLifetimes = _settings.ValidateBatchLifetimes,
            SelectionCompactionThreshold = _settings.SelectionCompactionThreshold,
        })
    {
        Sharing = Sharing,
        LikeParameters = LikeParameters,
    };

    /// <summary>
    /// The same plan reading <paramref name="clock"/> as the current time, for a standing view, whose
    /// statement reads its epoch's clock (D339). Kept once per clock, so a view that sets its clock
    /// before each update keeps one copy and its warm tree; a query that is not a view never makes one.
    /// </summary>
    internal CompiledPlan WithClock(TimeProvider clock)
    {
        if (_clocked is { } kept && ReferenceEquals(kept._settings.TimeProvider, clock))
        {
            return kept;
        }

        var copy = new CompiledPlan(
            Plan, OutputSchema, ParameterTypes, BoundScalars, _outputTypes, _root, _catalog, _sources,
            _settings with { TimeProvider = clock, EngineClock = null })
        {
            Sharing = Sharing,
            LikeParameters = LikeParameters,
        };
        _clocked = copy;
        return copy;
    }

    private CompiledPlan? _clocked;

    /// <summary>
    /// The same plan keeping its reads of sources outside epochs in <paramref name="reads"/>, for a
    /// standing view over a database (D340), which replays them until a refresh names their tables.
    /// Kept once per keeper, as <see cref="WithClock"/> is per clock, so the view keeps its warm tree.
    /// </summary>
    internal CompiledPlan WithReads(IReadKeeper reads)
    {
        if (_keeping is { } kept && ReferenceEquals(kept._settings.Reads, reads))
        {
            return kept;
        }

        var copy = new CompiledPlan(
            Plan, OutputSchema, ParameterTypes, BoundScalars, _outputTypes, _root, _catalog, _sources,
            _settings with { Reads = reads })
        {
            Sharing = Sharing,
            LikeParameters = LikeParameters,
        };
        _keeping = copy;
        return copy;
    }

    private CompiledPlan? _keeping;

    /// <summary>
    /// The same plan writing the engine's clock into <paramref name="slots"/> (D341): the parameter
    /// named as the clock, which the host left for the engine to bind. Kept once per set of slots, so a
    /// statement run alike keeps one copy and its warm tree, and an execution carries nothing more.
    /// </summary>
    internal CompiledPlan WithClockSlots(int[] slots)
    {
        if (_slotted is { } kept && kept._settings.ClockSlots is { } held && held.SequenceEqual(slots))
        {
            return kept;
        }

        var copy = new CompiledPlan(
            Plan, OutputSchema, ParameterTypes, BoundScalars, _outputTypes, _root, _catalog, _sources,
            _settings with { ClockSlots = slots })
        {
            Sharing = Sharing,
            LikeParameters = LikeParameters,
        };
        _slotted = copy;
        return copy;
    }

    private CompiledPlan? _slotted;

    /// <summary>The tables this plan reads from sources that pin (F188), found the first time it runs.</summary>
    private (string SourceId, string Table, IPinnableSource Source)[]? _pinnable;

    /// <summary>A read set for one execution of this plan, or null when it reads no table a source pins.</summary>
    internal ExecutionReadSet? NewReadSet()
    {
        _pinnable ??= Pinnable();
        return _pinnable.Length == 0 ? null : new ExecutionReadSet(_pinnable);
    }

    /// <summary>
    /// Pins the execution's tables (F188) and reads its time, in one hold of the gate: on an engine
    /// that names a clock, the clock as the last refresh committed it, so the tables and the time are
    /// of one refresh (D341); otherwise the settings' clock, the wall clock unless a test says not.
    /// </summary>
    internal DateTimeOffset PinNow(ExecutionReadSet? readSet, ExecutionArena arena)
    {
        if (arena.ReadAt is { } held && PinHeld(readSet, arena, held))
        {
            return held.Clock ?? _settings.TimeProvider.GetUtcNow();
        }

        if (_settings.EngineClock is not { } clock)
        {
            Pin(readSet, arena, _settings.EngineCommits);
            return _settings.TimeProvider.GetUtcNow();
        }

        DateTimeOffset? committed;
        lock (ExecutionReadSet.Gate)
        {
            readSet?.PinHeld();
            committed = clock.Committed;
            arena.PinnedCommit = _settings.EngineCommits?.Committed ?? -1;
        }

        if (readSet is not null)
        {
            arena.ReadSet = readSet;
        }

        // Unset only for a plan that reads no time: the client refuses the others first.
        return committed ?? _settings.TimeProvider.GetUtcNow();
    }

    /// <summary>
    /// Writes the engine's clock into each slot the host left to it (D341): the parameter named as the
    /// clock, bound for the host, of each slot's own type. One small array per slot, on an engine with a
    /// clock and a statement that names it only.
    /// </summary>
    internal void ClockInto(ScalarValue[] parameters, DateTimeOffset now)
    {
        if (_settings.ClockSlots is not { } slots)
        {
            return;
        }

        foreach (var slot in slots)
        {
            var type = ParameterTypes[slot];

            // Boxed apart, as F189 taught: in one conditional the DateTime would widen to an offset.
            object value;
            if (type.Kind == Ir.TypeKind.TimestampTz)
            {
                value = now.ToUniversalTime();
            }
            else
            {
                value = DateTime.SpecifyKind(now.UtcDateTime, DateTimeKind.Unspecified);
            }

            parameters[slot] = ParameterBinder.Bind([value], [type])[0];
        }
    }

    /// <summary>Whether the plan reads the current time (D341), found once.</summary>
    internal bool ReadsCurrentTime => _readsTime ??= PlanTables.ReadsCurrentTime(Plan);

    private bool? _readsTime;

    /// <summary>
    /// Whether the plan holds a quarantine (F302, design 82), found once: an execution of one keeps a
    /// ledger of what its policy could not decide, and one of a plan without any keeps nothing.
    /// </summary>
    internal bool Quarantined => _quarantined ??= HasQuarantine(Plan.Root) || HasQuarantine(Plan.Shared);

    private bool? _quarantined;

    /// <summary>The same of the parts of a statement over several catalogs, which its policies stand in.</summary>
    private static bool HasQuarantine(Google.Protobuf.Collections.RepeatedField<Chalk.Ir.SharedPlan> parts)
    {
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].Catalog.Length > 0 && HasQuarantine(parts[i].Rel))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasQuarantine(Chalk.Ir.Rel? rel)
    {
        if (rel is null)
        {
            return false;
        }

        if (rel.Quarantine.Length > 0)
        {
            return true;
        }

        foreach (var input in Chalk.Ir.PlanWalker.Inputs(rel))
        {
            if (HasQuarantine(input))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Pins every table the execution reads, while no refresh commit is swapping one, and hands them
    /// to its scans through the arena (F188). The whole of a refresh transaction is then seen, or none
    /// of it, whichever of the execution's scans starts first.
    /// </summary>
    internal static void Pin(ExecutionReadSet? readSet, ExecutionArena arena, IEngineCommits? commits = null)
    {
        if (arena.ReadAt is { } held && PinHeld(readSet, arena, held))
        {
            return;
        }

        if (commits is not null)
        {
            // The count of commits in the same hold as the pins, so the tables read are named (design 78 §1).
            lock (ExecutionReadSet.Gate)
            {
                readSet?.PinHeld();
                arena.PinnedCommit = commits.Committed;
            }
        }
        else if (readSet is not null)
        {
            readSet.Pin();
        }

        if (readSet is not null)
        {
            arena.ReadSet = readSet;
        }
    }

    /// <summary>
    /// Pins the tables as a refresh committed them, held for a standing view (design 78 §4, §5), and names
    /// the pin by that refresh; false where it does not hold them all, and the tables are pinned as they
    /// stand, which names the pin otherwise.
    /// </summary>
    private static bool PinHeld(ExecutionReadSet? readSet, ExecutionArena arena, RetainedTables held)
    {
        if (readSet is not null)
        {
            if (!readSet.PinFrom(held))
            {
                return false;
            }

            arena.ReadSet = readSet;
        }

        arena.PinnedCommit = held.Commit;
        return true;
    }

    /// <summary>Lets the execution's pinned tables go, once its scans are done with them.</summary>
    internal static void Unpin(ExecutionReadSet? readSet, ExecutionArena arena)
    {
        if (readSet is null)
        {
            return;
        }

        arena.ReadSet = null;
        readSet.Unpin();
    }

    /// <summary>Every table the plan reads, by its source, from a source that pins: once each.</summary>
    private (string SourceId, string Table, IPinnableSource Source)[] Pinnable()
    {
        var found = new List<(string SourceId, string Table, IPinnableSource Source)>();
        foreach (var (sourceId, table) in PlanTables.Of(Plan))
        {
            if (_sources.TryGetValue(sourceId, out var source) && source is IPinnableSource pinnable)
            {
                found.Add((sourceId, table, pinnable));
            }
        }

        return [.. found];
    }

    /// <summary>Builds the immutable half of an execution context.</summary>
    internal OperatorContext NewContext() => new()
    {
        Settings = _settings,
        Catalog = _catalog,
        Sources = _sources,
        PlanDigest = Plan.PlanDigest,
    };

    /// <summary>
    /// The vectorized path, driven through the synchronous pull: <c>TryNext</c> first, and
    /// <c>WaitAsync</c> only when the root says it is not ready — which an in-process pipeline
    /// never does. Awaiting an incomplete <see cref="ValueTask"/> is the one place the async
    /// machinery allocates, and this is where it is confined.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> Vectorised(
        ScalarValue[] parameters,
        ExecutionStats stats,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<object?>>>? relations,
        ExecutionArena arena,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var tree = Rent();
        tree.Context.ReadSet ??= NewReadSet();
        var now = PinNow(tree.Context.ReadSet, arena);
        ClockInto(parameters, now);
        tree.Context.Begin(stats, arena, parameters, now, relations);

        // Points the tree at this execution's token *before* the first pull. `TryNext` comes first
        // by design and creates the body's enumerator, so an operator that genuinely blocks on
        // its first pull — a remote fetch, a fan-out — would otherwise run with `None` and never see
        // a cancellation at all. M1-M4 never noticed: every operator's first pull was synchronous
        // and `WaitAsync` had set the token by the time one of them waited (ADR 0022).
        _ = tree.Root.ExecuteAsync(ct);

        var started = _settings.TimeProvider.GetTimestamp();
        var completed = false;
        try
        {
            while (true)
            {
                if (!tree.Root.TryNext(out var batch))
                {
                    if (tree.Root.IsDone)
                    {
                        break;
                    }

                    if (!await tree.Root.WaitAsync(ct).ConfigureAwait(false))
                    {
                        break;
                    }

                    batch = tree.Root.Current;
                }

                ct.ThrowIfCancellationRequested();
                var arrow = tree.Output.Materialise(batch!);
                stats.AddRowsProduced(arrow.Length);
                stats.AddBatchesProduced(1);
                yield return arrow;
            }

            completed = true;
        }
        finally
        {
            stats.Elapsed = _settings.TimeProvider.GetElapsedTime(started);
            await tree.Root.DisposeAsync().ConfigureAwait(false);
            Unpin(tree.Context.ReadSet, arena);
            tree.Context.End();

            // Only a tree that ran to the end is known to be in a state the next execution can use.
            if (completed)
            {
                Return(tree);
            }
        }
    }

    /// <summary>
    /// A warm tree if one is spare, else a fresh one. ADR 0019 re-measured what D64 asked about: with
    /// the plan-shaped scratch moved into the arena a fresh tree costs 10 272 bytes for the gate's
    /// three-operator pipeline — 0.10 bytes per row on the 100 800-row benchmark — which is on the
    /// wrong side of the tenth of a byte D64 set as the line, and over §5's 4 096-byte fixed budget.
    /// So the slot stays; what it holds is now objects only, because every buffer behind them is the
    /// arena's for the length of one execution.
    /// </summary>
    private ExecutionTree Rent() => Interlocked.Exchange(ref _spare, null) ?? Build();

    private void Return(ExecutionTree tree) => Volatile.Write(ref _spare, tree);

    /// <summary>
    /// A fresh operator tree. Everything plan-shaped — each expression node's scratch and each
    /// operator's copiers — rents from the arena at <see cref="OperatorContext.Begin"/> and returns
    /// at <see cref="OperatorContext.End"/>, so a tree holds objects and nothing else.
    /// </summary>
    private ExecutionTree Build()
    {
        var context = NewContext();
        IBatchOperator root;
        OutputMaterialiser output;
        using (new ScratchScope(context))
        {
            root = _root(context);
            output = new OutputMaterialiser(context, OutputSchema, _outputTypes, _settings.PooledOutput);
        }

        return new ExecutionTree(root, output, context);
    }

    /// <summary>One operator tree and the context it reads its per-execution state from.</summary>
    private sealed class ExecutionTree
    {
        public ExecutionTree(IBatchOperator root, OutputMaterialiser output, OperatorContext context)
        {
            Root = root;
            Output = output;
            Context = context;
        }

        public IBatchOperator Root { get; }

        public OutputMaterialiser Output { get; }

        public OperatorContext Context { get; }
    }
}
