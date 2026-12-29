using System.Collections.Concurrent;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// An access policy changed while the engine runs, with <see cref="RefreshBuilder.Entitle"/> for a table and
/// <see cref="TenancyEngineExtensions.ChangePolicyAsync"/> for a whole policy: every caller is then given what an
/// engine that had the policy from the start gives them, and a policy that is refused changes nothing.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PolicyChangeTests(SharedSidecar sidecar, ITestOutputHelper output)
{
    private const string Ids = "SELECT Id FROM trades ORDER BY Id";

    private static readonly int[] Odd = [1, 3, 5, 7, 9, 11];

    private static readonly TableEntitlementDescriptor ByDesk = new() { RowPredicate = "Desk = @ctx.desk" };

    private static readonly RequestContext Desk1 = RequestContext.Empty.With("desk", 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The policy corpus as each of its 20 callers, on one data source that keeps every plan. The policy is opened
    /// to everyone before it is changed to the narrower one, so what is kept is as wide as a plan can be; and each
    /// answer is then the one an engine with that policy from the start gives.
    /// </summary>
    [Fact]
    public async Task A_policy_given_to_a_running_engine_answers_as_if_it_had_been_there_from_the_start()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (first, second) = (TenancyPolicyFixture.Create(), TenancyPolicyFixture.Create(ResourceOwnerSees.ByRules));
        await using var running = await CorpusEngineAsync(first.Source);
        await using var other = await CorpusEngineAsync(second.Source);
        await using var data = Data(running);
        await using var fresh = Data(other);

        var starts = await Task.WhenAll(AnswersAsync(data, first.Entitlements), AnswersAsync(fresh, second.Entitlements));
        var (underFirst, underSecond) = (starts[0], starts[1]);
        await OpenAsync(running);
        var open = await AnswersAsync(data, first.Entitlements);
        await running.ChangePolicyAsync(second.Entitlements, Ct);
        Same(underSecond, await AnswersAsync(data, second.Entitlements));

        // The three policies are told apart by many answers, or none of this was seen to change.
        var (opened, narrowed) = (Differ(underFirst, open), Differ(underFirst, underSecond));
        output.WriteLine($"{underFirst.Count} answers: {opened} differ once opened, {narrowed} between the two policies");
        Assert.True(opened > 100 && narrowed > 0, $"{opened} answers differ once opened, and {narrowed} between the policies");
    }

    /// <summary>An in-process table by its handle, and a database's by its name: a policy the source knows nothing of.</summary>
    [Fact]
    public async Task Any_source_takes_a_policy_and_keeps_it_when_it_is_read_again()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (database, keepAlive) = AdoNetDatabaseTests.Sqlite();
        await using var _ = keepAlive;
        var builder = new PocoSourceBuilder("desk");
        builder.AddTable("trades", AdoNetDesk.Trades(12), out var trades, t => t.UniqueKey(x => x.Id));
        var desk = builder.Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [desk, database], Planner = sidecar.CreatePlanner() }, Ct);
        await using var data = Data(engine);
        var allTrades = await ReadAsync(data, Ids, Desk1);
        var allFills = await ReadAsync(data, "SELECT id FROM db.fills ORDER BY id", Desk1);
        Assert.Equal(12, allTrades.Count);
        Assert.True(allFills.Count > 2);

        await engine.RefreshAsync(
            r => r.Entitle(trades, ByDesk).Entitle(RefreshTarget.Table("db", "fills"), new() { RowPredicate = "id <= @ctx.desk" }), Ct);
        await CheckAsync();

        // Read again, whole and one source at a time, and with new rows: the policy is the engine's and stands.
        await engine.RefreshAsync(Ct);
        await CheckAsync();
        await engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source(database.SourceId)).Refresh(trades), Ct);
        await CheckAsync();
        await engine.RefreshAsync(r => r.Replace(trades, AdoNetDesk.Trades(12)), Ct);
        await CheckAsync();
        Assert.Equal(ByDesk.RowPredicate, engine.Catalog.Schemas[0].FindTable("trades")!.Entitlement!.RowPredicate);

        async Task CheckAsync()
        {
            Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));
            Assert.Equal([1], await ReadAsync(data, "SELECT id FROM db.fills ORDER BY id", Desk1));
        }
    }

    /// <summary>Of two policies given together one does not type-check: neither is taken, and the next refresh is not in its way.</summary>
    [Fact]
    public async Task A_policy_that_is_refused_changes_nothing()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = new PocoSourceBuilder("desk")
            .AddTable("trades", AdoNetDesk.Trades(12), t => t.UniqueKey(x => x.Id).Entitlement(ByDesk))
            .AddTable("others", AdoNetDesk.Trades(12), t => t.UniqueKey(x => x.Id).Entitlement(ByDesk))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [desk], Planner = sidecar.CreatePlanner() }, Ct);
        await using var data = Data(engine);
        Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));
        var (epoch, version) = (engine.Catalog.Epoch, engine.Version);

        await Assert.ThrowsAnyAsync<Exception>(async () => await engine.RefreshAsync(
            r => r.Entitle(Trades, new()).Entitle(RefreshTarget.Table("main", "others"), new() { RowPredicate = "NoSuchColumn = 1" }), Ct));
        Assert.Equal((epoch, version), (engine.Catalog.Epoch, engine.Version));
        Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));
        await engine.RefreshAsync(Ct);
        Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));

        await engine.RefreshAsync(r => r.Entitle(Trades, new() { RowPredicate = "Desk = @ctx.desk AND Id < 4" }).Version(version + 10), Ct);
        Assert.Equal(version + 10, engine.Version);
        Assert.Equal([1, 3], await ReadAsync(data, Ids, Desk1));
        Assert.Equal(Odd, await ReadAsync(data, "SELECT Id FROM others ORDER BY Id", Desk1));
    }

    /// <summary>What a refresh that changes a policy may not say, refused before anything is held or changed.</summary>
    [Fact]
    public async Task A_refresh_that_changes_a_policy_changes_nothing_else()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, entitlement: ByDesk);
        var engine = desk.Engine;
        foreach (var beside in new Action<RefreshBuilder>[]
        {
            r => r.Replace(desk.Source, "trades", AdoNetDesk.Trades(3)),
            r => r.Refresh(RefreshTarget.Source("desk")),
            r => r.Barrier(),
            r => r.DeferPlanning(),
            r => r.AdvanceClock(DateTimeOffset.UnixEpoch),
        })
        {
            await RefusedAsync(r => beside(r.Entitle(Trades, new())), "in a refresh of its own");
        }

        await RefusedAsync(r => r.Entitle(Trades, new()).Entitle(RefreshTarget.Table("MAIN", "TRADES"), ByDesk), "two policies");
        await RefusedAsync(r => r.Entitle(RefreshTarget.Source("desk"), new()), "Name each table");
        await RefusedAsync(r => r.Entitle(RefreshTarget.Table("main", "nowhere"), new()), "nowhere");
        await using var data = Data(engine);
        Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));

        async Task RefusedAsync(Action<RefreshBuilder> plan, string why)
        {
            var refused = await Assert.ThrowsAnyAsync<ArgumentException>(async () => await engine.RefreshAsync(plan, Ct));
            Assert.Contains(why, refused.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A result being read when the policy changes is finished as it was begun. The statement it came from does not
    /// run again: a host that keeps it is told, and prepares it again.
    /// </summary>
    [Fact]
    public async Task A_result_being_read_finishes_and_its_statement_does_not_run_again()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, entitlement: ByDesk, batchSize: 1);
        var entitled = desk.Engine.WithEntitlements();
        var kept = await entitled.PrepareAsync(Ids, Desk1, ct: Ct);
        await using var data = Data(desk.Engine);
        await using var connection = await data.OpenConnectionAsync(Ct);
        connection.Context = Desk1;
        await using var command = new ChalkCommand(Ids, connection);
        var rows = new List<int>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            Assert.True(await reader.ReadAsync(Ct));
            rows.Add(reader.GetInt32(0));
            await desk.Engine.RefreshAsync(r => r.Entitle(Trades, new() { RowPredicate = "FALSE" }), Ct);
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal(Odd, rows);
        Assert.Empty(await ReadAsync(data, Ids, Desk1));
        Assert.True(kept.Query.IsStale && kept.Query.ChangedShape);
        await Assert.ThrowsAsync<StalePlanException>(async () => await desk.Engine.ExecuteAsync(kept.Query, ct: Ct));
    }

    /// <summary>
    /// Commands run without a pause while the policy goes from one to the other and back. Each is answered under
    /// one of the two and never a mix, and one begun once a change is made is answered under it.
    /// </summary>
    [Fact]
    public async Task Commands_that_run_while_the_policy_changes_are_answered_under_one_policy()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, entitlement: ByDesk);
        await using var data = Data(desk.Engine);
        int[] narrow = [1, 3];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var given = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                given.AddOrUpdate(string.Join(',', await ReadAsync(data, Ids, Desk1)), 1, (_, n) => n + 1);
            }
        }, Ct)).ToList();

        for (var i = 0; i < 20; i++)
        {
            await desk.Engine.RefreshAsync(r => r.Entitle(Trades, new() { RowPredicate = "Desk = @ctx.desk AND Id < 4" }), Ct);
            Assert.Equal(narrow, await ReadAsync(data, Ids, Desk1));
            await desk.Engine.RefreshAsync(r => r.Entitle(Trades, ByDesk), Ct);
            Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));
        }

        await stop.CancelAsync();
        await Task.WhenAll(readers);
        output.WriteLine(string.Join("; ", given.Select(g => $"[{g.Key}] {g.Value} times")));
        Assert.All(given.Keys, rows => Assert.Contains(rows, new[] { string.Join(',', narrow), string.Join(',', Odd) }));
    }

    /// <summary>
    /// A change puts plans out of use a moment before the engine has its new catalog. A command whose plan comes back
    /// between the two, or that begins there, waits for it and is answered under the new policy: it is not told that
    /// its plan is out of use.
    /// </summary>
    [Fact]
    public async Task A_command_caught_part_way_through_a_change_is_answered_under_the_new_policy()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        HeldPlanner planner = null!;
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, entitlement: ByDesk, planner: inner => planner = new HeldPlanner(inner));
        await using var data = Data(desk.Engine);
        var before = desk.Engine.Catalog.Epoch;
        planner.HoldNext();
        var caught = Task.Run(() => ReadAsync(data, Ids, Desk1), Ct);
        await planner.Planned.WaitAsync(Ct);
        List<Task<List<int>>> begun = [];
        var refusedThere = true;
        desk.Engine.BeforeCatalog = () =>
        {
            Assert.Equal(before, desk.Engine.Catalog.Epoch);
            // The command goes on from here on this thread, as far as it can.
            planner.Release();
            refusedThere = caught.IsCompleted;
            begun.AddRange(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ReadAsync(data, Ids, Desk1), Ct)));
        };

        await desk.Engine.RefreshAsync(r => r.Entitle(Trades, new() { RowPredicate = "Desk = @ctx.desk AND Id < 4" }), Ct);

        Assert.Equal([1, 3], await caught);
        Assert.False(refusedThere, "the command ended before the engine had its new catalog");
        Assert.All(await Task.WhenAll(begun), rows => Assert.Equal([1, 3], rows));
    }

    /// <summary>
    /// A table that had no policy is given one while a statement over it is being planned. The plan that comes back
    /// is right for the policy it was asked under and is out of use: the statement is planned again under the new one.
    /// </summary>
    [Fact]
    public async Task A_plan_that_comes_back_to_a_table_since_entitled_is_made_again()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        HeldPlanner planner = null!;
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, planner: inner => planner = new HeldPlanner(inner));
        await using var data = Data(desk.Engine);
        planner.HoldNext();
        var caught = Task.Run(() => ReadAsync(data, Ids, Desk1), Ct);
        await planner.Planned.WaitAsync(Ct);

        await desk.Engine.RefreshAsync(r => r.Entitle(Trades, ByDesk), Ct);
        planner.Release();

        Assert.Equal(Odd, await caught);
    }

    /// <summary>
    /// The sidecar, with one plan of its held until it is let go. What waits for it then goes on where
    /// <see cref="Release"/> is called, before that returns.
    /// </summary>
    private sealed class HeldPlanner(IQueryPlanner inner) : IQueryPlanner
    {
        private readonly TaskCompletionSource _planned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _let = new();
        private int _hold;

        public Task Planned => _planned.Task;

        public void HoldNext() => Volatile.Write(ref _hold, 1);

        public void Release() => _let.TrySetResult();

        public async ValueTask<PlanResult> PlanAsync(PlanRequest request, CancellationToken ct = default)
        {
            var result = await inner.PlanAsync(request, ct).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _hold, 0) == 1)
            {
                _planned.TrySetResult();
                await _let.Task.ConfigureAwait(false);
            }

            return result;
        }

        public bool AcceptsCatalogDeltas => inner.AcceptsCatalogDeltas;

        public ValueTask<PlannerInfo> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);

        public ValueTask RegisterCatalogAsync(CatalogRegistration registration, CancellationToken ct = default) =>
            inner.RegisterCatalogAsync(registration, ct);

        public ValueTask RegisterStatisticsAsync(StatisticsRegistration statistics, CancellationToken ct = default) =>
            inner.RegisterStatisticsAsync(statistics, ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>
    /// A path of a policy goes through a table that may have none of its own: a change of its shape counts as one
    /// of the policy's, and a change of a table no policy goes through does not.
    /// </summary>
    [Fact]
    public void A_table_a_policy_goes_through_counts_as_part_of_it()
    {
        var schema = TenancyPolicyFixture.Shared.Source.DescribeSchema();
        var catalog = new Chalk.Catalog.CatalogContext { ContextId = "routes", Epoch = 1, Schemas = [schema] };
        TableKey Key(string table) => new(schema.SourceId, schema.Name, table);

        Assert.True(PolicyRoutes.Moved(catalog, catalog, [Key("order_items")], []));
        Assert.True(PolicyRoutes.Moved(catalog, catalog, [Key("ITEMS")], []));
        Assert.True(PolicyRoutes.Moved(catalog, catalog, [], [Key("items")]));
        Assert.False(PolicyRoutes.Moved(catalog, catalog, [Key("symbols")], [Key("invites")]));
        Assert.False(PolicyRoutes.Moved(catalog, catalog, [], []));
    }

    /// <summary>
    /// A new policy that forgets a table does not open it: the change is refused, naming the table. One that says
    /// Unrestricted opens it.
    /// </summary>
    [Fact]
    public async Task A_table_a_new_policy_leaves_out_is_not_opened()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, entitlement: ByDesk);
        await using var data = Data(desk.Engine);
        Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));

        var silent = TenancyPolicy.Declare(desk.Engine.Catalog);
        var refused = await Assert.ThrowsAsync<ArgumentException>(
            async () => await desk.Engine.ChangePolicyAsync(silent.Compile(desk.Engine.Catalog), Ct));
        Assert.Contains("does not mention 'main.trades'", refused.Message, StringComparison.Ordinal);
        Assert.Equal(Odd, await ReadAsync(data, Ids, Desk1));

        var open = TenancyPolicy.Declare(desk.Engine.Catalog);
        open.Source("main").Table("trades").Unrestricted();
        await desk.Engine.ChangePolicyAsync(open.Compile(desk.Engine.Catalog), Ct);
        Assert.Equal(12, (await ReadAsync(data, Ids, Desk1)).Count);
    }

    /// <summary>
    /// A table under a given policy is described with everything its source says of it, so a part added to a
    /// description is not lost here; and a description that did not change stays one object, as a publish needs.
    /// </summary>
    [Fact]
    public void A_given_policy_changes_nothing_else_a_source_describes()
    {
        var schema = TenancyPolicyFixture.Shared.Source.DescribeSchema();
        var policy = new TableEntitlementDescriptor { RowPredicate = "FALSE" };
        var table = schema.FindTable("orders")!;
        var given = GivenPolicies.None.With([new(new TableKey(schema.SourceId, schema.Name, "ORDERS"), policy)]);

        var over = given.Over(schema);
        Assert.Same(over, given.Over(schema));
        Assert.Same(schema, GivenPolicies.None.Over(schema));
        Assert.Same(schema.FindTable("members"), over.FindTable("members"));
        Assert.Same(policy, over.FindTable("orders")!.Entitlement);
        AssertSameBut(schema, over, nameof(SchemaDescriptor.Tables));
        AssertSameBut(table, over.FindTable("orders")!, nameof(TableDescriptor.Entitlement), nameof(TableDescriptor.IsPublic));

        // Every part is told apart from its default, so that one not copied is seen: here, by being asked for.
        static void AssertSameBut<T>(T before, T after, params string[] but)
        {
            foreach (var property in typeof(T).GetProperties().Where(p => p.CanWrite && !but.Contains(p.Name)))
            {
                Assert.Equal(property.GetValue(before), property.GetValue(after));
            }
        }
    }

    private static readonly IRefreshTarget Trades = RefreshTarget.Table("main", "trades");

    private static ChalkDataSource Data(ChalkEngine engine) =>
        engine.WithEntitlements().AsDataSource(new ChalkDataSourceOptions { CanonicalContext = context => context, StatementCacheSize = 8192 });

    private async Task<ChalkEngine> CorpusEngineAsync(PocoSource source) => await ChalkEngine.CreateAsync(
        new ChalkEngineOptions
        {
            ContextId = $"policy-change-{Guid.NewGuid():n}",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        },
        Ct);

    /// <summary>Every table under a policy that gives every row and column of it to everyone.</summary>
    private static async Task OpenAsync(ChalkEngine engine) => await engine.RefreshAsync(
        refresh =>
        {
            foreach (var schema in engine.Catalog.Schemas)
            {
                foreach (var table in schema.Tables.Where(t => t.Entitlement is not null))
                {
                    refresh.Entitle(RefreshTarget.Table(schema.Name, table.Name), new());
                }
            }
        },
        Ct);

    /// <summary>What each caller is given for each statement of the corpus: its rows, or that it is refused.</summary>
    private static async Task<ConcurrentDictionary<string, string>> AnswersAsync(ChalkDataSource data, TenancyEntitlements entitlements)
    {
        var answers = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(
            TenancyPolicyFixture.PrincipalsOf(entitlements.Policy),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = Ct },
            async (caller, ct) =>
            {
                await using var connection = await data.OpenConnectionAsync(ct);
                connection.Context = entitlements.Bind(caller.Principal);
                foreach (var query in CorpusQueries.LoadM7Tenancy())
                {
                    await using var command = new ChalkCommand(query.Sql, connection);
                    foreach (var value in CorpusQueries.Parameters(query.Name) ?? [])
                    {
                        command.Parameters.Add(new ChalkParameter { Value = value ?? DBNull.Value });
                    }

                    answers[$"{query.Name} as {caller.Name}"] = await AnswerAsync(command, ct);
                }
            });
        return answers;
    }

    private static async Task<string> AnswerAsync(ChalkCommand command, CancellationToken ct)
    {
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<string>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
            }

            return string.Join('\n', rows);
        }
        catch (ChalkException refused)
        {
            return $"refused: {refused.Code}";
        }
    }

    private static int Differ(IReadOnlyDictionary<string, string> one, IReadOnlyDictionary<string, string> two) =>
        one.Count(a => two[a.Key] != a.Value);

    private static void Same(IReadOnlyDictionary<string, string> wanted, IReadOnlyDictionary<string, string> given)
    {
        var wrong = wanted.Where(w => given[w.Key] != w.Value).Select(w => $"{w.Key}: wanted [{w.Value}], given [{given[w.Key]}]").Order(StringComparer.Ordinal).ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {wanted.Count} answers are not the policy's:\n{string.Join('\n', wrong.Take(5))}");
    }

    private static async Task<List<int>> ReadAsync(ChalkDataSource data, string sql, RequestContext context)
    {
        await using var connection = await data.OpenConnectionAsync(Ct);
        connection.Context = context;
        await using var command = new ChalkCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<int>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
        }

        return values;
    }
}
