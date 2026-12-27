using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// A plan for each distinct set of entitlements: the host's <see cref="ChalkDataSourceOptions.CanonicalContext"/>
/// says which callers share one, each is given all the policy gives them, and no form of a context gives a
/// caller another's rows or puts another's name to their run.
/// </summary>
/// <remarks>
/// Each caller has desks, whose trades they read, and is a user, who reads the trade they own whatever its
/// desk. Some are auditors of a desk, who may only aggregate a trade's quantity.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetCanonicalContextTests(SharedSidecar sidecar)
{
    private const string Ids = "SELECT Id FROM trades ORDER BY Id";

    private static readonly int[] Odd = [1, 3, 5, 7, 9, 11];

    private static readonly int[] All = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    private static readonly TableEntitlementDescriptor Policy = new()
    {
        RowPredicate = "Desk IN (@ctx.desks) OR Desk IN (@ctx.audited) OR Id = @ctx.user",
        Columns =
        [
            new ColumnEntitlementDescriptor
            {
                // Qty.
                Column = 2,
                AggregateOnlyFunctions = ["COUNT", "SUM"],
                Rules =
                [
                    new DisclosureRule { When = "Desk IN (@ctx.desks) OR Id = @ctx.user", Then = Disclosure.Full },
                    new DisclosureRule { When = "Desk IN (@ctx.audited)", Then = Disclosure.AggregateOnly },
                ],
                Otherwise = Disclosure.None,
            },
        ],
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RequestContext Caller(int user, int[] desks, int[]? audited = null, string actor = "", string purpose = "") => new()
    {
        Scalars = new Dictionary<string, object?> { ["user"] = user },
        Lists = new Dictionary<string, ContextRelation> { ["desks"] = Desks(desks), ["audited"] = Desks(audited ?? []) },
        Actor = actor,
        Purpose = purpose,
    };

    private static ContextRelation Desks(int[] desks) => new()
    {
        Columns = ["desk"],
        Rows = [.. desks.Select(d => (IReadOnlyList<object?>)[d])],
        ColumnTypes = [ChalkType.Int32()],
    };

    private static ChalkDataSourceOptions By(Func<RequestContext, RequestContext>? canonical, int keeps = 256) =>
        new() { CanonicalContext = canonical, StatementCacheSize = keeps };

    /// <summary>What a host writes: who the caller is stays open, and their desks in one order, each once.</summary>
    private static RequestContext ByDesks(RequestContext context) =>
        context.WithRows("desks", Desks([.. context.Lists["desks"].Rows.Select(r => (int)r[0]!).Distinct().Order()])).Shape(["user"]);

    private async Task<Host> HostAsync(ChalkDataSourceOptions options, IEntitlementsAudit? audit = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = await AdoNetDesk.CreateAsync(sidecar, entitlement: Policy);
        return new Host(desk, desk.Engine.WithEntitlements(audit: audit).AsDataSource(options));
    }

    private sealed record Host(AdoNetDesk Desk, ChalkDataSource Data) : IAsyncDisposable
    {
        public async Task<List<T>> ReadAsync<T>(string sql, RequestContext context, RequestContext? preparedFor = null)
        {
            await using var connection = await Data.OpenConnectionAsync(Ct);
            connection.Context = context;
            connection.PreparedFor = preparedFor;
            return await ReadAsync<T>(sql, connection);
        }

        public static async Task<List<T>> ReadAsync<T>(string sql, ChalkConnection connection)
        {
            await using var command = new ChalkCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var values = new List<T>();
            while (await reader.ReadAsync(Ct))
            {
                values.Add(reader.GetFieldValue<T>(0));
            }

            return values;
        }

        public async ValueTask DisposeAsync()
        {
            await Data.DisposeAsync();
            await Desk.DisposeAsync();
        }
    }

    private sealed class RecordingAudit : IEntitlementsAudit
    {
        public List<EntitlementsAuditEvent> Events { get; } = [];

        public void Executed(EntitlementsAuditEvent audited) => Events.Add(audited);
    }

    /// <summary>
    /// Three people with one desk and one with both: two plans, whatever order a desk list came in, and each
    /// is given their own rows, the trade they own among them.
    /// </summary>
    [Fact]
    public async Task Callers_entitled_to_the_same_share_a_plan_and_read_their_own_rows()
    {
        await using var host = await HostAsync(By(ByDesks));

        Assert.Equal([1, 2, 3, 5, 7, 9, 11], await host.ReadAsync<int>(Ids, Caller(2, [1])));
        Assert.Equal([1, 3, 4, 5, 7, 9, 11], await host.ReadAsync<int>(Ids, Caller(4, [1])));
        Assert.Equal(Odd, await host.ReadAsync<int>(Ids, Caller(5, [1, 1])));
        Assert.Equal(1, host.Data.CachedStatements);

        Assert.Equal(All, await host.ReadAsync<int>(Ids, Caller(2, [0, 1])));
        Assert.Equal(All, await host.ReadAsync<int>(Ids, Caller(4, [1, 0])));
        Assert.Equal(2, host.Data.CachedStatements);
        Assert.Equal(2, host.Data.Statements.Contexts);
        Assert.Equal((3, 2), (host.Data.Statements.Hits, host.Data.Statements.Misses));
    }

    /// <summary>
    /// The identity function, and a host that gives none: a plan for each context, shared only by contexts that
    /// say the same of a caller, whatever their request's purpose and actor.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_context_as_it_is_gives_each_caller_a_plan_of_their_own(bool said)
    {
        await using var host = await HostAsync(said ? By(context => context) : new ChalkDataSourceOptions());

        Assert.Equal([1, 2, 3, 5, 7, 9, 11], await host.ReadAsync<int>(Ids, Caller(2, [1])));
        Assert.Equal([1, 3, 4, 5, 7, 9, 11], await host.ReadAsync<int>(Ids, Caller(4, [1])));
        Assert.Equal([1, 3, 4, 5, 7, 9, 11], await host.ReadAsync<int>(Ids, Caller(4, [1], actor: "assistant", purpose: "billing")));
        Assert.Equal((1, 2), (host.Data.Statements.Hits, host.Data.Statements.Misses));
    }

    /// <summary>
    /// The key a plan is found by is the same where two contexts bind the same, and no other: it is as apart as
    /// <see cref="RequestContext.CanonicalHash"/>, which a host may keep, and takes less to make.
    /// </summary>
    [Fact]
    public void A_plan_is_found_by_everything_a_context_binds()
    {
        var caller = Caller(2, [1, 0]);
        RequestContext[] apart =
        [
            RequestContext.Empty,
            caller,
            Caller(2, [1]),
            Caller(2, [0, 1]),
            Caller(3, [1, 0]),
            Caller(2, [], [1, 0]),
            caller.With("user", 2L),
            caller.With("user", "2"),
            caller.With("extra", 2),
            caller.Shape(),
            caller.Shape(["user"]),
            caller.Shape(["desks"]),
            new RequestContext { Scalars = caller.Scalars, Lists = caller.Lists, FoldMaxRows = 1 },
            new RequestContext { Scalars = caller.Scalars, Relations = caller.Lists },
        ];

        Assert.Equal(apart.Length, apart.Select(c => c.CanonicalHash).Distinct().Count());
        Assert.Equal(apart.Length, apart.Select(c => c.PlanKey).Distinct().Count());
        Assert.Equal(caller.PlanKey, Caller(2, [1, 0], actor: "assistant", purpose: "billing").PlanKey);
    }

    /// <summary>
    /// An auditor may only aggregate a quantity. A plan for everyone refuses it to the desk's own people as
    /// well; a plan for each set of entitlements refuses it to the auditor alone.
    /// </summary>
    [Fact]
    public async Task Each_caller_is_given_all_the_policy_gives_them()
    {
        const string Quantities = "SELECT Qty FROM trades WHERE Desk = 1 ORDER BY Id";
        var (reader, auditor) = (Caller(1, [1]), Caller(1, [], [1]));

        await using (var everyone = await HostAsync(By(context => context.Shape())))
        {
            await Assert.ThrowsAsync<EntitlementException>(() => everyone.ReadAsync<long>(Quantities, reader));
        }

        // Null is a host that says nothing.
        foreach (var canonical in new Func<RequestContext, RequestContext>?[] { null, context => context, ByDesks })
        {
            await using var host = await HostAsync(By(canonical));
            Assert.Equal([100, 300, 500, 700, 900, 1100], await host.ReadAsync<long>(Quantities, reader));
            var refused = await Assert.ThrowsAsync<EntitlementException>(() => host.ReadAsync<long>(Quantities, auditor));
            Assert.Equal("Qty", refused.Refusal?.Column);
        }
    }

    /// <summary>
    /// The host's function cannot change what a caller sees: a form with another value, more or fewer names, or
    /// a name of another kind is refused before anything runs, naming the name and no value.
    /// </summary>
    [Theory]
    [InlineData("another's desks", "gives 'desks' values that are not the caller's")]
    [InlineData("one desk more", "gives 'desks' values that are not the caller's")]
    [InlineData("another user", "gives 'user' values that are not the caller's")]
    [InlineData("a name left out", "leaves out 'audited'")]
    [InlineData("a name added", "gives 'extra', which the caller's context does not bind")]
    [InlineData("another kind", "gives 'desks' as a relation, and the caller's context has it as a list")]
    [InlineData("nothing", "gave no context")]
    public async Task A_form_that_is_not_the_callers_context_is_refused(string how, string why)
    {
        var caller = Caller(2, [1]);
        await using var host = await HostAsync(By(context => how switch
        {
            "another's desks" => Caller(2, [0]).Shape(["user"]),
            "one desk more" => context.WithRows("desks", Desks([1, 0])).Shape(["user"]),
            "another user" => context.With("user", 3),
            "a name left out" => new RequestContext
            {
                Scalars = context.Scalars,
                Lists = new Dictionary<string, ContextRelation> { ["desks"] = context.Lists["desks"] },
            },
            "a name added" => context.With("extra", 1),
            "another kind" => new RequestContext
            {
                Scalars = context.Scalars,
                Lists = new Dictionary<string, ContextRelation> { ["audited"] = context.Lists["audited"] },
                Relations = new Dictionary<string, ContextRelation> { ["desks"] = context.Lists["desks"] },
            },
            _ => null!,
        }));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ReadAsync<int>(Ids, caller));
        Assert.StartsWith("ChalkDataSourceOptions.CanonicalContext " + why, refused.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was run.", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, host.Data.CachedStatements);
    }

    /// <summary>
    /// A connection's own <see cref="ChalkConnection.PreparedFor"/> is held to the same: left as it was set for
    /// one caller when the connection's context becomes another's, it once gave the second the first's rows.
    /// </summary>
    [Fact]
    public async Task A_plan_set_for_another_caller_is_refused()
    {
        await using var host = await HostAsync(By(null));
        await using var connection = await host.Data.OpenConnectionAsync(Ct);
        var alice = connection.Context = connection.PreparedFor = Caller(2, [1]);
        Assert.Equal([1, 2, 3, 5, 7, 9, 11], await Host.ReadAsync<int>(Ids, connection));

        connection.Context = Caller(4, [0]);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Host.ReadAsync<int>(Ids, connection));
        Assert.StartsWith("ChalkConnection.PreparedFor gives 'user' values that are not the caller's", refused.Message, StringComparison.Ordinal);

        connection.PreparedFor = alice.Shape(["user"]);
        refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Host.ReadAsync<int>(Ids, connection));
        Assert.StartsWith("ChalkConnection.PreparedFor gives 'desks' values that are not the caller's", refused.Message, StringComparison.Ordinal);

        connection.PreparedFor = null;
        Assert.Equal([2, 4, 6, 8, 10, 12], await Host.ReadAsync<int>(Ids, connection));
    }

    /// <summary>
    /// Clearing the connection's context leaves nobody to run for: a plan still set for the last caller is refused,
    /// and does not run as them.
    /// </summary>
    [Fact]
    public async Task A_plan_set_for_a_caller_is_refused_once_the_context_is_cleared()
    {
        await using var host = await HostAsync(By(null));
        await using var connection = await host.Data.OpenConnectionAsync(Ct);
        var alice = connection.Context = connection.PreparedFor = Caller(2, [1]);
        Assert.Equal([1, 2, 3, 5, 7, 9, 11], await Host.ReadAsync<int>(Ids, connection));

        connection.Context = null;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Host.ReadAsync<int>(Ids, connection));
        Assert.Contains("which the caller's context does not bind", refused.Message, StringComparison.Ordinal);

        // Left open, what a caller may see has nobody to say it, and the engine asks for them.
        connection.PreparedFor = alice.Shape(["user"]);
        await Assert.ThrowsAsync<ContextRequiredException>(() => Host.ReadAsync<int>(Ids, connection));
        connection.PreparedFor = alice.Shape();
        await Assert.ThrowsAsync<ContextRequiredException>(() => Host.ReadAsync<int>(Ids, connection));
    }

    /// <summary>
    /// A run is audited as the request it is, with its own purpose, actor and list counts, though the plan was
    /// made for another's: the plan that carries its values said once whose it was made for.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_run_of_a_shared_plan_is_audited_as_who_ran_it(bool opensTheUser)
    {
        var audit = new RecordingAudit();
        await using var host = await HostAsync(By(opensTheUser ? ByDesks : context => context), audit);

        await host.ReadAsync<int>(Ids, Caller(1, [1], actor: "alice", purpose: "billing"));
        await host.ReadAsync<int>(Ids, Caller(1, [1], actor: "bob", purpose: "a fraud review"));
        await host.ReadAsync<int>(Ids, Caller(1, [1]));

        Assert.Equal(1, host.Data.CachedStatements);
        Assert.Equal([("alice", "billing", 1), ("bob", "a fraud review", 1), ("", "", 1)], audit.Events.Select(e => (e.Actor, e.Purpose, e.ContextListRowCounts["desks"])));
        Assert.Single(audit.Events.Select(e => e.PlanDigest).Distinct());
    }

    /// <summary>
    /// A caller who never asks the same thing twice takes a quarter of a full cache, and the others keep what
    /// they had; and the statements of a context nobody has any more are the first to go.
    /// </summary>
    [Fact]
    public async Task One_callers_statements_do_not_empty_anothers_cache()
    {
        await using var host = await HostAsync(By(context => context, keeps: 8));
        var (steady, former, busy) = (Caller(1, [1]), Caller(2, [1]), Caller(3, [1]));
        string Nth(int n) => $"SELECT Id FROM trades WHERE Id > {n}";
        async Task<bool> HeldAsync(RequestContext caller, int n)
        {
            var hits = host.Data.Statements.Hits;
            await host.ReadAsync<int>(Nth(n), caller);
            return host.Data.Statements.Hits > hits;
        }

        foreach (var n in new[] { 0, 1, 2 })
        {
            await HeldAsync(former, n);
        }

        foreach (var n in new[] { 0, 1, 2 })
        {
            await HeldAsync(steady, n);
        }

        for (var n = 0; n < 20; n++)
        {
            Assert.False(await HeldAsync(busy, n));
        }

        Assert.Equal(8, host.Data.CachedStatements);
        Assert.True(await HeldAsync(steady, 0) && await HeldAsync(steady, 1) && await HeldAsync(steady, 2));
        Assert.True(await HeldAsync(busy, 19) && await HeldAsync(busy, 18));

        // Two others come: the one whose statements nobody has asked for since the start makes the room.
        await HeldAsync(Caller(4, [1]), 0);
        await HeldAsync(Caller(5, [1]), 0);
        Assert.Equal(8, host.Data.CachedStatements);
        Assert.True(await HeldAsync(steady, 0) && await HeldAsync(steady, 1) && await HeldAsync(steady, 2));
        Assert.False(await HeldAsync(former, 0));
    }

    /// <summary>One context alone has the whole cache, the least recently used dropped first, as before there were several.</summary>
    [Fact]
    public async Task A_context_alone_has_the_whole_cache()
    {
        await using var host = await HostAsync(By(context => context.Shape(), keeps: 4));
        for (var n = 0; n < 5; n++)
        {
            await host.ReadAsync<int>($"SELECT Id FROM trades WHERE Id > {n}", Caller(n, [n % 2]));
        }

        Assert.Equal((4, 1, 1), (host.Data.CachedStatements, host.Data.Statements.Contexts, host.Data.Statements.Evictions));
        await host.ReadAsync<int>("SELECT Id FROM trades WHERE Id > 1", Caller(9, [1]));
        Assert.Equal(1, host.Data.Statements.Hits);
        await host.ReadAsync<int>("SELECT Id FROM trades WHERE Id > 0", Caller(9, [1]));
        Assert.Equal((1, 2), (host.Data.Statements.Hits, host.Data.Statements.Evictions));
    }
}
