using Apache.Arrow;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.TestKit;
using CatalogContext = Chalk.Catalog.CatalogContext;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using SourcePairRule = Chalk.Catalog.SourcePairRule;

namespace Chalk.Integration.Tests;

/// <summary>
/// Every recorded query gives the reference executor's rows whichever way a filter hands on what it
/// keeps: the whole batch with a list of the rows kept, or a copy of those rows alone (D62).
/// </summary>
/// <remarks>
/// <para>
/// A filter chooses by the share it keeps, so an operator that reads a batch without its list is right
/// over a filter that keeps few rows and wrong over one that keeps many. The corpora's filters mostly
/// keep few, which is how a join that looked up rows its filter had left out agreed with the reference
/// executor in every one of them. Here each query runs both ways, at a batch the whole table may fit in
/// and at one of seven rows, where a kept row's place in the list and in the batch soon part.
/// </para>
/// <para>
/// The level matters too. At <c>FULL</c> an index or a database applies most conditions, and at
/// <c>NONE</c> every one of them is a filter here.
/// </para>
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class SelectionDifferentialTests(SharedSidecar sidecar)
{
    private static readonly (double Threshold, int BatchSize)[] Ways = [(0, 4096), (0, 7), (1, 4096), (1, 7)];

    private static readonly IReadOnlyList<CorpusQuery> InProcess =
        [.. CorpusQueries.LoadAll(), .. CorpusQueries.LoadEdge()];

    private static readonly CorpusFixture Small =
        CorpusFixture.Create(barMinutes: Fixtures.BarsSmallMinutes, lineItemRows: 4_000);

    public static TheoryData<string, string> QueriesInProcess() => Named(InProcess);

    public static TheoryData<string, string> QueriesOverDatabases() => Named(CorpusQueries.LoadM7());

    public static TheoryData<string, string> QueriesAcrossSources() => Named(CorpusQueries.LoadM9());

    public static TheoryData<string> QueriesUnderAPolicy() => PolicyConformanceTests.Queries();

    [Theory]
    [MemberData(nameof(QueriesInProcess))]
    public Task A_query_in_process_gives_the_same_rows(string family, string name)
    {
        // The window families' own fixture, small enough for the reference executor's frames (D53).
        var windows = family is WindowDifferentialTests.Milestone or WindowsIiDifferentialTests.Milestone;
        var fixture = windows ? Small : CorpusFixture.Shared;
        var query = InProcess.Single(q => q.Milestone == family && q.Name == name);
        return CompareAsync(
            query,
            [
                ("at FULL", query.PrepareOptions(PushdownLevel.Full)),
                ("at NONE", query.PrepareOptions(PushdownLevel.None)),
            ],
            fixture.Catalog,
            (execution, planner) => ChalkEngine.CreateAsync(new ChalkEngineOptions
            {
                ContextId = CorpusFixture.ContextId,
                Functions = CorpusFunctions.Register,
                Sources = fixture.Sources,
                Planner = planner,
                Execution = execution,
            }));
    }

    [Theory]
    [MemberData(nameof(QueriesOverDatabases))]
    public Task A_query_over_a_database_gives_the_same_rows(string family, string name)
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        var query = CorpusQueries.LoadM7().Single(q => q.Milestone == family && q.Name == name);
        return CompareAsync(
            query,
            [
                ("at FULL", query.PrepareOptions(PushdownLevel.Full)),
                ("at PROJECTION_ONLY", query.PrepareOptions(PushdownLevel.ProjectionOnly)),
            ],
            RemoteFixture.Shared.Catalog(),
            (execution, planner) => ChalkEngine.CreateAsync(new ChalkEngineOptions
            {
                ContextId = CorpusFixture.ContextId,
                Functions = CorpusFunctions.Register,
                Sources = RemoteFixture.Shared.Sources,
                Planner = planner,
                Execution = execution,
            }));
    }

    /// <summary>Each way of joining across sources, asked for in turn, as well as the planner's choice.</summary>
    [Theory]
    [MemberData(nameof(QueriesAcrossSources))]
    public Task A_query_across_sources_gives_the_same_rows_by_every_strategy(string family, string name)
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        var query = CorpusQueries.LoadM9().Single(q => q.Milestone == family && q.Name == name);
        var plans = new List<(string, PrepareOptions)>
        {
            ("at FULL", query.PrepareOptions(PushdownLevel.Full)),
            ("at PROJECTION_ONLY", query.PrepareOptions(PushdownLevel.ProjectionOnly)),
        };

        // A query with a policy of its own is about that policy.
        if (query.JoinPolicy is null)
        {
            plans.AddRange(
                new[] { JoinStrategy.Local, JoinStrategy.Lookup, JoinStrategy.Broadcast, JoinStrategy.Adaptive }
                    .Select(strategy => ($"by {strategy}", query.PrepareOptions(
                        new CrossSourceJoinPolicy { Pairs = [new SourcePairRule { Preferred = strategy }] }))));
        }

        return CompareAsync(
            query,
            plans,
            RemoteFixture.Shared.PartitionedCatalog(),
            (execution, planner) => ChalkEngine.CreateAsync(new ChalkEngineOptions
            {
                ContextId = CorpusFixture.ContextId,
                Functions = CorpusFunctions.Register,
                Sources = RemoteFixture.Shared.FederatedSources,
                Planner = planner,
                Execution = execution,
            }));
    }

    /// <summary>
    /// A policy's row predicate is a filter like any other, and a row it left out is another tenant's.
    /// </summary>
    [Theory]
    [MemberData(nameof(QueriesUnderAPolicy))]
    public async Task A_query_under_a_policy_gives_the_same_rows_to_every_principal(string name)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var query = CorpusQueries.LoadM7Tenancy().Single(q => q.Name == name);
        var refused = query.Expectations
            .Where(e => e.StartsWith("policy(", StringComparison.Ordinal))
            .Select(e => e["policy(".Length..^1])
            .ToHashSet(StringComparer.Ordinal);
        var plans = new Dictionary<string, PlanResult>(StringComparer.Ordinal);
        ValueTask<ChalkEngine> CreateAsync(ExecutionOptions execution) => ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = TenancyFixture.ContextId,
            Sources = [TenancyFixture.Shared.Source],
            Planner = new PlansOnce(sidecar.CreatePlanner(), plans),
            Functions = TenancyAdoFixture.RegisterFunctions,
            Execution = execution,
        });

        await using var reference = await CreateAsync(new ExecutionOptions { Engine = ExecutionEngine.Reference });
        var wrong = new List<string>();
        var expected = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (principal, context) in TenancyFixture.Principals.Where(p => !refused.Contains(p.Name)))
        {
            expected[principal] = await RowsAsync(reference, context);
        }

        foreach (var (threshold, batchSize) in Ways)
        {
            await using var engine = await CreateAsync(
                new ExecutionOptions { BatchSize = batchSize, SelectionCompactionThreshold = threshold });
            foreach (var (principal, context) in TenancyFixture.Principals.Where(p => !refused.Contains(p.Name)))
            {
                var rows = await RowsAsync(engine, context);
                if (!expected[principal].SequenceEqual(rows))
                {
                    wrong.Add(
                        $"{principal}, {How(threshold, batchSize)}:\n  gave {string.Join(" ; ", rows)}\n"
                        + $"  not  {string.Join(" ; ", expected[principal])}");
                }
            }
        }

        Assert.True(wrong.Count == 0, $"{name}\n{string.Join("\n", wrong)}");

        async Task<List<string>> RowsAsync(ChalkEngine engine, RequestContext context)
        {
            var prepared = await engine.WithEntitlements().PrepareAsync(query.Sql, context, query.PrepareOptions());
            var rows = new List<string>();
            await using var execution = await engine.ExecuteAsync(prepared, CorpusQueries.Parameters(name));
            await foreach (var batch in execution.Batches)
            {
                using (batch)
                {
                    rows.AddRange(BatchReader.ToRows(batch).Select(row => LeakScan.Row(row)));
                }
            }

            // The statement orders what it cares to; the rest is compared as a set.
            rows.Sort(StringComparer.Ordinal);
            return rows;
        }
    }

    private static TheoryData<string, string> Named(IEnumerable<CorpusQuery> queries)
    {
        var data = new TheoryData<string, string>();
        foreach (var query in queries)
        {
            data.Add(query.Milestone, query.Name);
        }

        return data;
    }

    /// <summary>Whether a plan drops rows here, by a filter or by a condition over an index's rows.</summary>
    private static bool Filters(Plan plan) => PlanWalker.Rels(plan.Root).Any(rel =>
        rel.KindCase == Rel.KindOneofCase.Filter
        || (rel.KindCase == Rel.KindOneofCase.IndexLookup && rel.IndexLookup.Residual is not null));

    private static string How(double threshold, int batchSize) =>
        (threshold == 0 ? "handing on every batch with its list" : "copying what each filter keeps")
        + $", {batchSize} rows a batch";

    private async Task CompareAsync(
        CorpusQuery query,
        IReadOnlyList<(string What, PrepareOptions Options)> levels,
        CatalogContext catalog,
        Func<ExecutionOptions, IQueryPlanner, ValueTask<ChalkEngine>> createAsync)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var plans = new Dictionary<string, PlanResult>(StringComparer.Ordinal);
        await using var reference = await createAsync(
            new ExecutionOptions { Engine = ExecutionEngine.Reference }, new PlansOnce(sidecar.CreatePlanner(), plans));
        var asWritten = await reference.PrepareAsync(query.Sql, query.PrepareOptions(PushdownLevel.None));
        var (expected, _) = await DifferentialRunner.RunAsync(reference, asWritten, query);
        IReadOnlyList<RecordBatch>? unbounded = null;
        var wrong = new List<string>();
        try
        {
            foreach (var (threshold, batchSize) in Ways)
            {
                await using var engine = await createAsync(
                    new ExecutionOptions { BatchSize = batchSize, SelectionCompactionThreshold = threshold },
                    new PlansOnce(sidecar.CreatePlanner(), plans));
                foreach (var (what, options) in levels)
                {
                    var prepared = await engine.PrepareAsync(query.Sql, options);
                    if ((threshold, batchSize) != Ways[0] && !Filters(prepared.Plan))
                    {
                        continue; // Nothing to hand on: each way is the same run.
                    }

                    var (actual, _, plan) = await DifferentialRunner.RunWithPlanAsync(engine, prepared, query);
                    try
                    {
                        var comparison = EdgeDifferentialTests.ComparisonFor(query, plan, catalog);
                        if (comparison.Mode == ResultComparisonMode.TopKUnderTies)
                        {
                            unbounded ??= await UnboundedAsync(query);
                        }

                        ResultComparer.AssertEquivalent(
                            comparison.Mode == ResultComparisonMode.TopKUnderTies ? unbounded! : expected,
                            actual,
                            comparison);
                    }
                    catch (Xunit.Sdk.XunitException failure)
                    {
                        wrong.Add($"{what}, {How(threshold, batchSize)}: {failure.Message}");
                    }
                    finally
                    {
                        DifferentialRunner.Dispose(actual);
                    }
                }
            }
        }
        finally
        {
            DifferentialRunner.Dispose(expected);
            DifferentialRunner.Dispose(unbounded ?? []);
        }

        Assert.True(wrong.Count == 0, $"{query.Name}\n{string.Join("\n", wrong)}");
    }

    /// <summary>
    /// The rows a <c>LIMIT</c> inside a tie chooses among (D166): the reference executor's, unbounded.
    /// </summary>
    private async Task<IReadOnlyList<RecordBatch>> UnboundedAsync(CorpusQuery query)
    {
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = CorpusFixture.ContextId,
            Functions = CorpusFunctions.Register,
            Sources = CorpusFixture.Shared.Sources,
            Planner = new LimitLiftingPlanner(sidecar.CreatePlanner()),
            Execution = new ExecutionOptions { Engine = ExecutionEngine.Reference },
        });
        var prepared = await engine.PrepareAsync(query.Sql, query.PrepareOptions(PushdownLevel.None));
        return (await DifferentialRunner.RunAsync(engine, prepared, query)).Batches;
    }

    /// <summary>
    /// A planner that asks for each plan once among the engines of one test. They hold the same tables
    /// and differ only in how they run a plan, so what tells one engine's request from another's is left
    /// out of the key.
    /// </summary>
    private sealed class PlansOnce(IQueryPlanner inner, Dictionary<string, PlanResult> plans) : IQueryPlanner
    {
        public bool AcceptsCatalogDeltas => inner.AcceptsCatalogDeltas;

        public ValueTask<PlannerInfo> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);

        public ValueTask RegisterCatalogAsync(CatalogRegistration registration, CancellationToken ct = default) =>
            inner.RegisterCatalogAsync(registration, ct);

        public ValueTask RegisterStatisticsAsync(StatisticsRegistration statistics, CancellationToken ct = default) =>
            inner.RegisterStatisticsAsync(statistics, ct);

        public async ValueTask<PlanResult> PlanAsync(PlanRequest request, CancellationToken ct = default)
        {
            var wire = GrpcQueryPlanner.ToWire(request);
            wire.InstanceId = string.Empty;
            wire.ShapeVersion = string.Empty;
            wire.StatisticsVersion = string.Empty;
            if (wire.PlanningOptions is { } planning)
            {
                planning.RequestId = string.Empty;
            }

            var key = wire.ToString();
            return plans.TryGetValue(key, out var planned)
                ? planned
                : plans[key] = await inner.PlanAsync(request, ct);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
