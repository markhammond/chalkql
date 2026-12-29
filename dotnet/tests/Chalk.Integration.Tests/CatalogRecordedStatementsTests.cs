using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// The corpus's statements over two sources or more, with those sources in catalogs of their own: each
/// gives the rows, the disclosures or the refusal it gives where they are one catalog.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogRecordedStatementsTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RemoteFixture Remote => RemoteFixture.Shared;

    /// <summary>
    /// The statements over a table whose partitions are in several sources. Its declaration names a table
    /// of each, so those sources are one catalog's.
    /// </summary>
    private static readonly HashSet<string> Partitioned = new(StringComparer.Ordinal)
    {
        "06_partition_pruning", "07_partition_fan_out", "15_partitions_across_source_kinds", "16_limit_over_the_partitions",
    };

    private static IEnumerable<CorpusQuery> OverSeveral =>
        CorpusQueries.LoadM9().Where(q => !Partitioned.Contains(q.Name))
            .Append(CorpusQueries.LoadM7().Single(q => q.Name == "06_cross_source_join"));

    public static TheoryData<string, bool, PushdownLevel> Federation()
    {
        var data = new TheoryData<string, bool, PushdownLevel>();
        foreach (var query in OverSeveral)
        {
            data.Add(query.Name, false, PushdownLevel.Full);
            data.Add(query.Name, false, PushdownLevel.None);
            data.Add(query.Name, true, PushdownLevel.None);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Federation))]
    public async Task A_federated_statement_gives_the_rows_of_one_catalog(string name, bool reference, PushdownLevel pushdown)
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        await AgreesAsync(
            OverSeveral.Single(q => q.Name == name),
            reference,
            pushdown,
            [new("memory", [Remote.Poco.Source]), new("files", [Remote.Sqlite]), new("warehouse", [Remote.Duck, Remote.Duck2])]);
    }

    public static TheoryData<string> OverAServer() => [.. CorpusQueries.LoadM9().Select(q => q.Name).Where(name => !Partitioned.Contains(name))];

    [Theory]
    [MemberData(nameof(OverAServer))]
    public async Task And_over_PostgreSQL(string name)
    {
        // Attaches the server's database to the fixture, or skips.
        var query = new FederationPostgresTests(sidecar, postgres).Variant(name);
        await AgreesAsync(
            query,
            reference: false,
            PushdownLevel.Full,
            [new("memory", [Remote.Poco.Source]), new("warehouse", [Remote.Duck, Remote.Duck2]), new("server", [Remote.Postgres!])]);
    }

    private async Task AgreesAsync(CorpusQuery query, bool reference, PushdownLevel pushdown, ChalkCatalog[] catalogs)
    {
        await using var apart = await EngineAsync(catalogs, null, reference);
        await using var one = await EngineAsync([], [.. catalogs.SelectMany(c => c.Sources)], reference);
        var (expected, _, plan) = await DifferentialRunner.RunWithPlanAsync(
            one, await one.PrepareAsync(query.Sql, query.PrepareOptions(pushdown), Ct), query);
        var (actual, _) = await DifferentialRunner.RunAsync(
            apart, await apart.PrepareAsync(query.Sql, query.PrepareOptions(pushdown), Ct), query);
        try
        {
            CorpusDifferentialTests.Compare(
                $"{query.Name} in {catalogs.Length} catalogs", expected, actual, DifferentialRunner.ComparisonFor(plan, Remote.PartitionedCatalog()));
        }
        finally
        {
            DifferentialRunner.Dispose(actual);
            DifferentialRunner.Dispose(expected);
        }
    }

    /// <summary>A statement's own limit on what a join may fetch refuses it either way, before anyone is asked.</summary>
    [Fact]
    public async Task What_a_statements_join_policy_refuses_is_refused_apart()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        foreach (var query in CorpusQueries.LoadM9Errors())
        {
            await using var apart = await EngineAsync([new("memory", [Remote.Poco.Source]), new("warehouse", [Remote.Duck])], null, reference: false);
            var refused = await Assert.ThrowsAsync<PlanningException>(async () => await apart.PrepareAsync(query.Sql, query.PrepareOptions(), Ct));
            Assert.Equal(PlanErrorKinds.Unsupported, refused.Kind);
            Assert.Contains("local_join_max_rows", refused.Message);
        }
    }

    [Fact]
    public async Task A_table_with_partitions_in_two_catalogs_is_refused_when_the_engine_is_made()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        var refused = await Assert.ThrowsAsync<CatalogValidationException>(() => EngineAsync(
            [
                new("memory", [Remote.Poco.Source, Remote.Tail]), new("files", [Remote.Sqlite]),
                new("warehouse", [Remote.Duck, Remote.Duck2, Remote.PartitionedView]),
            ],
            null,
            reference: false));
        Assert.Equal(ChalkErrorCodes.InvalidPartitioning, refused.Code);
        Assert.Contains("reaches from the catalog 'warehouse' into", refused.Message);
    }

    /// <summary>
    /// Two sources with tables of one name under one policy, each statement as each principal. The policy
    /// gives each table rules over its own source alone, so the two may be apart.
    /// </summary>
    [Fact]
    public async Task A_statement_over_two_confusable_sources_discloses_what_it_does_in_one_catalog()
    {
        var fixture = NamespaceFixture.Shared;
        await using var apart = await EngineAsync([new("books", [fixture.LedgerSource]), new("store", [fixture.ArchiveSource])], null, reference: false);
        await using var one = await EngineAsync([], [fixture.LedgerSource, fixture.ArchiveSource], reference: false);
        int given = 0, refused = 0;
        foreach (var statement in NamespaceConfusionTests.Family)
        {
            foreach (var (name, principal) in NamespaceFixture.Principals)
            {
                var context = fixture.Entitlements.Bind(principal);
                var expected = await AnswerAsync(one, statement.Sql, context);
                var actual = await AnswerAsync(
                    apart,
                    statement.Sql,
                    RequestContext.ForCatalogs(new Dictionary<string, RequestContext> { ["books"] = context, ["store"] = context }));
                Assert.True(expected == actual, $"{statement.Name} as {name}\n  gave {actual}\n  not  {expected}");
                _ = expected.StartsWith("refused", StringComparison.Ordinal) ? refused++ : given++;
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{given} answered, {refused} refused");
        Assert.True(given > 20 && refused > 0, $"{given} answered, {refused} refused");
    }

    /// <summary>
    /// The tenancy corpus over two sources sees an order along a path that ends in the other, so no
    /// statement of it can be asked with the two apart.
    /// </summary>
    [Fact]
    public async Task A_policy_that_follows_a_path_into_another_catalog_is_refused_when_the_engine_is_made()
    {
        var fixture = TenancySplitFixture.Shared;
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        foreach (var associations in new[] { TenancySplitFixture.Association, [] })
        {
            var refused = await Assert.ThrowsAsync<CatalogValidationException>(async () => await ChalkEngine.CreateAsync(
                new()
                {
                    ContextId = "recorded-split",
                    Catalogs = [new("shop", [fixture.Main]), new("fair", [fixture.Marketplace])],
                    Associations = associations,
                    Planner = sidecar.CreatePlanner(),
                },
                Ct));
            Assert.Equal(ChalkErrorCodes.InvalidTenancyPath, refused.Code);
            Assert.Contains(associations.Count > 0 ? "the association from 'main.order_items'" : "the policy of 'main.", refused.Message);
            Assert.Contains("reaches from the catalog 'shop' into 'fair'", refused.Message);
        }
    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql, RequestContext context)
    {
        try
        {
            var prepared = await engine.WithEntitlements().PrepareAsync(sql, context, ct: Ct);
            var told = string.Join(", ", prepared.Columns.Select(c => $"{c.Name}:{c.Disclosure}")
                .Concat(prepared.Entitlements.Tables.Select(t => $"{t.Schema}.{t.Table}:{t.Visibility}").Order()));
            var rows = new List<string>();
            await using var run = await engine.ExecuteAsync(prepared.Query, ct: Ct);
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(BatchReader.ToRows(batch).Select(r => string.Join('|', r.Select(v => v?.ToString() ?? "NULL"))));
                }
            }

            return $"{told}\n{string.Join('\n', rows)}";
        }
        catch (EntitlementException refused)
        {
            return $"refused: {refused.Message}";
        }
    }

    private async Task<ChalkEngine> EngineAsync(ChalkCatalog[] catalogs, IReadOnlyList<ISourceRuntime>? sources, bool reference)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new()
            {
                ContextId = "recorded-" + catalogs.Length,
                Functions = CorpusFunctions.Register,
                Sources = sources ?? [],
                Catalogs = catalogs,
                Planner = sidecar.CreatePlanner(),
                Execution = new() { Engine = reference ? ExecutionEngine.Reference : ExecutionEngine.Vectorised, BatchSize = 4096 },
            },
            Ct);
    }
}
