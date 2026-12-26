using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// The plans a list parameter runs (D409). Prepared with a typical list, a statement is planned once and
/// that plan serves a list of any length; without one, each short length is planned and longer ones share
/// a plan. A plan written for another length is the one the planner makes for it, and an entitled one is
/// checked as a planned one is.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ListParameterPlansTests(SharedSidecar sidecar, ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly int[] Lengths = [1, 2, 3, 7, 19, 20, 60, 180];

    /// <summary>
    /// Statements with a list <c>@xs</c> of integers: a table in process, one in DuckDB and one in SQLite;
    /// an index and none; <c>NOT IN</c>; other parameters beside it; a join, a grouping, a bound, two uses.
    /// </summary>
    public static TheoryData<string> Statements() =>
    [
        "SELECT id, desk FROM main.fills WHERE id IN @xs",
        "SELECT id, desk FROM main.fills WHERE qty IN @xs AND desk <> @desk",
        "SELECT id FROM main.fills WHERE id NOT IN @xs AND id < 400",
        "SELECT f.id, d.name FROM main.fills AS f JOIN main.desks AS d ON d.id = f.desk WHERE f.id IN @xs AND d.id <> @desk",
        "SELECT desk, COUNT(*) AS n FROM main.fills WHERE qty IN @xs GROUP BY desk HAVING COUNT(*) > @desk",
        "SELECT id FROM main.fills WHERE id IN @xs AND qty NOT IN @xs ORDER BY id LIMIT 500",
        "SELECT id FROM main.fills WHERE desk IN (SELECT id FROM main.desks WHERE id IN @xs) AND id < 300",
        "SELECT found, COUNT(*) AS n FROM (SELECT CASE WHEN id IN @xs THEN 1 ELSE 0 END AS found FROM main.fills) AS t GROUP BY found",
        "SELECT o_orderkey, o_custkey FROM duck.orders WHERE o_custkey IN @xs",
        "SELECT o_orderkey FROM duck.orders WHERE o_custkey NOT IN @xs AND o_orderkey > @desk",
        "SELECT o_custkey, COUNT(*) AS n FROM duck.orders WHERE o_custkey IN @xs GROUP BY o_custkey ORDER BY o_custkey LIMIT 9",
        "SELECT o_orderkey, c_name FROM duck.orders JOIN duck.customer ON c_custkey = o_custkey WHERE c_custkey IN @xs AND o_orderkey IN @xs",
        "SELECT o_orderkey FROM sqlite.orders WHERE o_custkey IN @xs OR o_orderkey = @desk",
        "SELECT f.id, o.o_orderkey FROM main.fills AS f JOIN duck.orders AS o ON o.o_custkey = f.id WHERE f.id IN @xs",
    ];

    /// <summary>
    /// The planner is asked once, at prepare, and every length answers as the statement does with the list
    /// written out.
    /// </summary>
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_hinted_list_is_planned_once_and_answers_at_every_length(string sql)
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(sql, Hint(sql, 5), ct: Ct);

        foreach (var length in Lengths)
        {
            var asked = desk.Planner.Plans;
            var rows = await RowsAsync(desk.Engine, query, Values(sql, length));
            Assert.Equal(asked, desk.Planner.Plans);

            Assert.Equal(await RowsAsync(desk.Engine, await desk.Engine.PrepareAsync(WrittenOut(sql, length), ct: Ct), null), rows);
        }

        // An empty list is another statement, one with nothing to find: planned for itself, hint or none.
        Assert.Equal(
            await RowsAsync(desk.Engine, await desk.Engine.PrepareAsync(sql, ct: Ct), Values(sql, 0)),
            await RowsAsync(desk.Engine, query, Values(sql, 0)));
    }

    /// <summary>
    /// A plan written for a length is the plan the planner makes for that length, digest for digest: from
    /// a longer list and from a shorter one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_written_plan_is_the_planners_own(string sql)
    {
        await using var desk = await DeskAsync();
        var few = await desk.Engine.PrepareAsync(sql, Hint(sql, 3), ct: Ct);
        var many = await desk.Engine.PrepareAsync(sql, Hint(sql, 12), ct: Ct);

        var asked = desk.Planner.Plans;
        Assert.Equal(many.PlanDigest, await DigestAsync(desk.Engine, few, Values(sql, 12)));
        Assert.Equal(few.PlanDigest, await DigestAsync(desk.Engine, many, Values(sql, 3)));
        Assert.Equal(asked, desk.Planner.Plans);
    }

    /// <summary>The hint's length says how many rows to expect, so it decides between an index and a scan.</summary>
    [Fact]
    public async Task The_hints_length_chooses_the_plan()
    {
        await using var desk = await DeskAsync();
        const string sql = "SELECT id, desk FROM main.fills WHERE id IN @xs";

        var few = await desk.Engine.PrepareAsync(sql, Hint(sql, 3), ct: Ct);
        var most = await desk.Engine.PrepareAsync(sql, Hint(sql, 5_000), ct: Ct);

        Assert.Contains(PlanWalker.Rels(few.Plan), r => r.KindCase == Rel.KindOneofCase.IndexLookup);
        Assert.DoesNotContain(PlanWalker.Rels(most.Plan), r => r.KindCase == Rel.KindOneofCase.IndexLookup);
        Assert.Equal(2, (await RowsAsync(desk.Engine, most, new { xs = new[] { 1, 2 } })).Count);
        Assert.Equal(5_000, (await RowsAsync(desk.Engine, few, Values(sql, 5_000))).Count);
    }

    /// <summary>A list longer than the database takes is planned for itself, and still answers.</summary>
    [Fact]
    public async Task A_list_longer_than_the_database_takes_is_planned_again()
    {
        await using var desk = await DeskAsync();
        const string sql = "SELECT o_orderkey FROM sqlite.orders WHERE o_custkey IN @xs";
        var query = await desk.Engine.PrepareAsync(sql, Hint(sql, 3), ct: Ct);

        var asked = desk.Planner.Plans;
        _ = await RowsAsync(desk.Engine, query, Values(sql, 200));
        Assert.Equal(asked, desk.Planner.Plans);

        var rows = await RowsAsync(desk.Engine, query, Values(sql, 201));
        Assert.Equal(asked + 1, desk.Planner.Plans);
        Assert.Equal(await RowsAsync(desk.Engine, await desk.Engine.PrepareAsync(WrittenOut(sql, 201), ct: Ct), null), rows);
    }

    /// <summary>
    /// A plan the client cannot write is planned for each length, as every plan once was. Here a list
    /// compared inside a join's own condition is a column to an element.
    /// </summary>
    [Fact]
    public async Task A_plan_that_cannot_be_written_is_planned_at_each_length()
    {
        await using var desk = await DeskAsync();
        const string sql =
            "SELECT f.id, d.name FROM main.fills AS f JOIN main.desks AS d ON d.id = f.desk WHERE f.id IN @xs OR d.id = @desk";
        var query = await desk.Engine.PrepareAsync(sql, Hint(sql, 3), ct: Ct);

        foreach (var length in new[] { 1, 7, 60 })
        {
            var asked = desk.Planner.Plans;
            var rows = await RowsAsync(desk.Engine, query, Values(sql, length));
            Assert.Equal(asked + 1, desk.Planner.Plans);
            Assert.Equal(await RowsAsync(desk.Engine, await desk.Engine.PrepareAsync(WrittenOut(sql, length), ct: Ct), null), rows);
        }
    }

    /// <summary>
    /// Without a hint each length under 20 has a plan of its own, as one that says how many rows to
    /// expect, and a longer list shares one with those within ten times its length.
    /// </summary>
    [Fact]
    public async Task A_list_without_a_hint_shares_a_plan_from_twenty_elements()
    {
        await using var desk = await DeskAsync();
        const string sql = "SELECT id FROM main.fills WHERE id IN @xs";
        var query = await desk.Engine.PrepareAsync(sql, ct: Ct);

        var asked = new List<int>();
        foreach (var length in new[] { 1, 2, 19, 19, 20, 21, 199, 200, 1_999, 2_000, 25 })
        {
            var before = desk.Planner.Plans;
            Assert.Equal(length, (await RowsAsync(desk.Engine, query, Values(sql, length))).Count);
            asked.Add(desk.Planner.Plans - before);
        }

        Assert.Equal([0, 1, 1, 0, 1, 0, 0, 1, 0, 1, 0], asked);
    }

    /// <summary>A statement that takes a new plan writes later lengths from that one.</summary>
    [Fact]
    public async Task A_new_plan_serves_every_length_too()
    {
        await using var desk = await DeskAsync(fills: 10);
        const string sql = "SELECT id, desk FROM main.fills WHERE id IN @xs";
        var query = await desk.Engine.PrepareAsync(sql, Hint(sql, 5), ct: Ct);
        Assert.Equal(7, (await RowsAsync(desk.Engine, query, Values(sql, 7))).Count);

        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "fills", Fills(9_000)).DeferPlanning(), Ct);
        await desk.Engine.BackgroundPlanningSettledAsync();
        await desk.Engine.RefreshAsync(r => r.DeferPlanning(), Ct);

        Assert.Contains(PlanWalker.Rels(query.Plan), r => r.KindCase == Rel.KindOneofCase.IndexLookup);
        var asked = desk.Planner.Plans;
        var again = await desk.Engine.PrepareAsync(sql, Hint(sql, 7), ct: Ct);
        Assert.Equal(again.PlanDigest, await DigestAsync(desk.Engine, query, Values(sql, 7)));
        Assert.Equal(asked + 1, desk.Planner.Plans);
    }

    /// <summary>A statement logged with its list names the list once, however long it was hinted.</summary>
    [Fact]
    public async Task A_redacted_statement_names_the_list_once()
    {
        await using var desk = await DeskAsync();
        const string sql = "SELECT id FROM main.fills WHERE id IN @xs";
        var query = await desk.Engine.PrepareAsync(sql, Hint(sql, 40), new PrepareOptions { IncludeRedactedSql = true }, Ct);

        Assert.EndsWith("IN (@xs)", query.RedactedSql, StringComparison.Ordinal);
    }

    // ---- under a policy ----

    /// <summary>
    /// The entitlement corpus, each statement read through a list over one of its columns, as principals
    /// of the policy in turn, in process and over DuckDB: the plan written for three elements from one for
    /// twenty-five, and the other way, is the planner's own, reads and rules and disclosures included.
    /// </summary>
    /// <remarks>
    /// The planner may prefer another plan for the longer list, as it may for any two row counts. The
    /// two are then held to the same rows.
    /// </remarks>
    [Theory]
    [InlineData(false, "IN")]
    [InlineData(false, "NOT IN")]
    [InlineData(true, "IN")]
    [InlineData(true, "NOT IN")]
    public async Task An_entitled_plan_is_written_as_the_planner_makes_it(bool overDuckDb, string comparison)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        using var remote = overDuckDb ? TenancyAdoFixture.CreateDuckDb() : null;
        var planner = new CountingPlanner(sidecar.CreatePlanner());
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = TenancyFixture.ContextId,
            Sources = remote?.Sources ?? [TenancyFixture.Subversion.Source],
            Planner = planner,
            Functions = TenancyAdoFixture.RegisterFunctions,
        });
        var entitled = engine.WithEntitlements();
        var statements = CorpusQueries.LoadM7Tenancy().Concat(overDuckDb ? [] : CorpusQueries.LoadM7Adversarial());

        var (same, another) = (0, new List<string>());
        foreach (var (query, i) in statements.Select((q, i) => (q, i)))
        {
            foreach (var turn in new[] { 0, 7 })
            {
                var (principal, context) = TenancyFixture.Principals[(i + turn) % TenancyFixture.Principals.Count];
                if (await ListedAsync(entitled, query, context, comparison) is not { } listed)
                {
                    continue;
                }

                var three = await entitled.PrepareAsync(listed.Sql, context, listed.Hinted(3), Ct);
                var many = await entitled.PrepareAsync(listed.Sql, context, listed.Hinted(25), Ct);
                var asked = planner.Plans;
                var longer = await DigestAsync(engine, three, listed.Values(25));
                var shorter = await DigestAsync(engine, many, listed.Values(3));
                Assert.Equal(asked, planner.Plans);
                if (longer == many.PlanDigest && shorter == three.PlanDigest)
                {
                    same++;
                    continue;
                }

                another.Add($"{query.Name} as {principal}");
                Assert.Equal(
                    await RowsAsync(engine, many, listed.Values(25)), await RowsAsync(engine, three, listed.Values(25)));
                Assert.Equal(
                    await RowsAsync(engine, three, listed.Values(3)), await RowsAsync(engine, many, listed.Values(3)));
            }
        }

        output.WriteLine($"{same} the same, {another.Count} planned another way: {string.Join(", ", another)}");
        Assert.True(same >= 40, $"only {same} statements were compared");
        Assert.True(another.Count * 20 < same, string.Join(", ", another));
    }

    /// <summary>A written plan is audited under its own digest, and shows a principal their own rows.</summary>
    [Fact]
    public async Task An_entitled_list_runs_and_is_audited_at_every_length()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = TenancyFixture.ContextId,
            Sources = [TenancyFixture.Shared.Source],
            Planner = sidecar.CreatePlanner(),
            Functions = TenancyAdoFixture.RegisterFunctions,
        });
        var audit = new RecordingAudit();
        var entitled = engine.WithEntitlements(audit: audit);
        const string sql = "SELECT id, org_id, first_name, last_name FROM members WHERE id IN @xs ORDER BY id";

        foreach (var (_, context) in TenancyFixture.Principals)
        {
            var query = await entitled.PrepareAsync(sql, context, new PrepareOptions { ParameterValueHints = new { xs = new[] { 1, 2, 3 } } }, Ct);
            foreach (var length in new[] { 1, 3, 30 })
            {
                var xs = Enumerable.Range(1, length).ToArray();
                var written = await entitled.PrepareAsync(
                    sql.Replace("@xs", $"({string.Join(", ", xs)})", StringComparison.Ordinal), context, ct: Ct);

                Assert.Equal(await RowsAsync(engine, written, null), await RowsAsync(engine, query, new { xs }));
                Assert.Equal(await DigestAsync(engine, query, new { xs }), audit.Events[^1].PlanDigest);
                Assert.Equal(query.Entitlements.DescriptorHashes, audit.Events[^1].DescriptorHashes);
            }
        }
    }

    /// <summary>
    /// Statements that leave a filter out when no list is given (F452), each beside the filter as it is
    /// with a list and as it is with none: a table in process, by its index and without one, and one in
    /// DuckDB and in SQLite; the test written after its list, and with <c>IS NOT NULL</c>.
    /// </summary>
    public static TheoryData<string, string, string, string> OptionalLists() => new()
    {
        { "SELECT id FROM main.fills WHERE ", "@xs IS NULL OR id IN @xs", "id IN @xs", "TRUE" },
        { "SELECT id FROM main.fills WHERE desk <> @desk AND ", "(qty IN @xs OR @xs IS NULL)", "qty IN @xs", "TRUE" },
        { "SELECT id FROM main.fills WHERE ", "@xs IS NOT NULL AND id NOT IN @xs", "id NOT IN @xs", "FALSE" },
        { "SELECT o_orderkey FROM duck.orders WHERE ", "@xs IS NULL OR o_custkey IN @xs", "o_custkey IN @xs", "TRUE" },
        { "SELECT o_orderkey FROM sqlite.orders WHERE ", "@xs /* none */ is  null OR o_custkey IN @xs", "o_custkey IN @xs", "TRUE" },
    };

    /// <summary>
    /// NULL leaves the filter out, where an empty list finds nothing. Whether there is a list is part of
    /// the shape: the list's plan serves every length, and NULL's is planned once.
    /// </summary>
    [Theory]
    [MemberData(nameof(OptionalLists))]
    public async Task An_optional_list_is_left_out_by_a_null(string select, string filter, string withList, string withNone)
    {
        await using var desk = await DeskAsync();
        var sql = select + filter;
        int[] lengths = [1, 3, 25];
        var expected = new List<List<string>>();
        foreach (var length in lengths)
        {
            expected.Add(await WrittenRowsAsync(select + withList, length));
        }

        var everything = await WrittenRowsAsync(select + withNone, 1);
        var nothing = await WrittenRowsAsync(select + (withList.Contains("NOT", StringComparison.Ordinal) ? "TRUE" : "FALSE"), 1);
        var query = await desk.Engine.PrepareAsync(sql, Hint(sql, 3), ct: Ct);

        var asked = desk.Planner.Plans;
        foreach (var (length, rows) in lengths.Zip(expected))
        {
            Assert.NotEmpty(rows);
            Assert.Equal(rows, await RowsAsync(desk.Engine, query, Values(sql, length)));
        }

        Assert.Equal(asked, desk.Planner.Plans);
        foreach (var none in new object?[] { null, DBNull.Value })
        {
            var values = new Dictionary<string, object?> { ["xs"] = none };
            if (HasDesk(sql))
            {
                values["desk"] = 3;
            }

            Assert.Equal(everything, await RowsAsync(desk.Engine, query, values));
        }

        Assert.Equal(asked + 1, desk.Planner.Plans);
        Assert.Equal(nothing, await RowsAsync(desk.Engine, query, Values(sql, 0)));

        async Task<List<string>> WrittenRowsAsync(string statement, int length) =>
            await RowsAsync(desk.Engine, await desk.Engine.PrepareAsync(WrittenOut(statement, length), ct: Ct), null);
    }

    /// <summary>The test costs a list nothing: it seeks the index as the bare filter does, and NULL scans.</summary>
    [Fact]
    public async Task An_optional_list_still_seeks_an_index()
    {
        await using var desk = await DeskAsync();
        const string sql = "SELECT id, desk FROM main.fills WHERE @xs IS NULL OR id IN @xs";

        var list = await desk.Engine.PrepareAsync(sql, Hint(sql, 3), ct: Ct);
        var none = await desk.Engine.PrepareAsync(sql, new { xs = DBNull.Value }, ct: Ct);

        Assert.Contains(PlanWalker.Rels(list.Plan), r => r.KindCase == Rel.KindOneofCase.IndexLookup);
        Assert.DoesNotContain(PlanWalker.Rels(none.Plan), r => r.KindCase is Rel.KindOneofCase.IndexLookup or Rel.KindOneofCase.Filter);

        // Either serves the other: what is given at prepare is only what is expected.
        Assert.Equal(9_000, (await RowsAsync(desk.Engine, list, new { xs = (int[]?)null })).Count);
        Assert.Equal(2, (await RowsAsync(desk.Engine, none, new { xs = new[] { 1, 2 } })).Count);
    }

    /// <summary>One value bound where a list may be is a list of it, and NULL is IN nothing.</summary>
    [Fact]
    public async Task One_value_is_a_list_of_it()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE id IN @xs", ct: Ct);
        var asked = desk.Planner.Plans;

        Assert.Equal(["7"], await RowsAsync(desk.Engine, query, new { xs = 7 }));
        Assert.Empty(await RowsAsync(desk.Engine, query, new { xs = (int[]?)null }));
        Assert.Equal(asked, desk.Planner.Plans);
    }

    /// <summary>A parameter cannot be a list in one place and a value in another, and the refusal names it.</summary>
    [Theory]
    [InlineData("SELECT id FROM main.fills WHERE id IN @xs OR qty = @xs")]
    [InlineData("SELECT id FROM main.fills WHERE qty = @xs\n  AND id NOT IN @xs")]
    public async Task A_list_used_as_one_value_is_named(string sql)
    {
        await using var desk = await DeskAsync();

        var refused = await Assert.ThrowsAsync<PlanningException>(() => desk.Engine.PrepareAsync(sql, ct: Ct).AsTask());

        Assert.Contains("@xs follows IN, where it is a list, and the statement also uses it as one value.", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Encountered", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>An optional list shows a principal their own rows, with a list and with none.</summary>
    [Fact]
    public async Task An_entitled_optional_list_keeps_its_policy()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = TenancyFixture.ContextId,
            Sources = [TenancyFixture.Shared.Source],
            Planner = sidecar.CreatePlanner(),
            Functions = TenancyAdoFixture.RegisterFunctions,
        });
        var entitled = engine.WithEntitlements();
        const string all = "SELECT id, org_id, first_name, last_name FROM members";
        var seen = new HashSet<int>();

        foreach (var (_, context) in TenancyFixture.Principals)
        {
            var query = await entitled.PrepareAsync($"{all} WHERE @xs IS NULL OR id IN @xs", context, ct: Ct);
            var mine = await RowsAsync(engine, await entitled.PrepareAsync(all, context, ct: Ct), null);
            var few = await RowsAsync(engine, await entitled.PrepareAsync($"{all} WHERE id IN (1, 2, 3)", context, ct: Ct), null);

            Assert.Equal(mine, await RowsAsync(engine, query, new { xs = (int[]?)null }));
            Assert.Equal(few, await RowsAsync(engine, query, new { xs = new[] { 1, 2, 3 } }));
            seen.Add(mine.Count);
        }

        Assert.True(seen.Count > 1, "every principal saw the same number of rows");
    }

    /// <summary>One corpus statement read through a list over its first column of integers or strings.</summary>
    private sealed record Listed(string Sql, PrepareOptions Options, object Element)
    {
        public PrepareOptions Hinted(int length) => Options with { ParameterValueHints = Values(length) };

        public object Values(int length) =>
            new { xs = Element is string
                ? (object)Enumerable.Range(0, length).Select(i => $"v{i}").ToArray()
                : Enumerable.Range(1, length).ToArray() };
    }

    private static async Task<Listed?> ListedAsync(
        EntitledEngine entitled, CorpusQuery query, RequestContext context, string comparison)
    {
        // A statement with parameters of its own is left out, and one the policy refuses this principal.
        if (query.Sql.Contains('?') || query.Sql.Contains('@'))
        {
            return null;
        }

        var options = query.PrepareOptions();
        try
        {
            var plain = await entitled.PrepareAsync(query.Sql, context, options, Ct);
            var fields = plain.OutputSchema.FieldsList;
            foreach (var field in fields.Where(f => fields.Count(g => g.Name == f.Name) == 1))
            {
                object? element = field.DataType.TypeId switch
                {
                    Apache.Arrow.Types.ArrowTypeId.Int32 or Apache.Arrow.Types.ArrowTypeId.Int64 => 1,
                    Apache.Arrow.Types.ArrowTypeId.String => "v",
                    _ => null,
                };
                if (element is null)
                {
                    continue;
                }

                var listed = new Listed(
                    $"SELECT * FROM ({query.Sql.Trim().TrimEnd(';')}) AS q WHERE q.\"{field.Name}\" {comparison} @xs",
                    options,
                    element);
                _ = await entitled.PrepareAsync(listed.Sql, context, options, Ct);
                return listed;
            }
        }
        catch (Exception refused) when (TenancyCorpusTests.IsRegistered(refused))
        {
            // Refused with the list or without it: there is no plan to compare.
        }

        return null;
    }

    // ---- the parts ----

    public sealed record Fill(int Id, int Desk, int Qty);

    public sealed record Desk(int Id, string Name);

    private sealed record Trading(ChalkEngine Engine, PocoSource Source, CountingPlanner Planner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private static List<Fill> Fills(int count) => [.. Enumerable.Range(1, count).Select(i => new Fill(i, i % 12, i % 500))];

    private async Task<Trading> DeskAsync(int fills = 9_000)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("fills", Fills(fills), t => t.UniqueKey(f => f.Id).UniqueIndex(f => f.Id))
            .AddTable("desks", Enumerable.Range(0, 12).Select(i => new Desk(i, $"desk {i}")).ToList(), t => t.UniqueKey(d => d.Id))
            .Build();
        var planner = new CountingPlanner(sidecar.CreatePlanner());
        var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "lists",
            Sources = [source, .. RemoteFixture.Shared.Sources.Where(s => s.SourceId is "duck" or "sqlite")],
            Planner = planner,
        });
        return new Trading(engine, source, planner);
    }

    private static bool HasDesk(string sql) => sql.Contains("@desk", StringComparison.Ordinal);

    private static object Hint(string sql, int length) => Values(sql, length);

    private static object Values(string sql, int length)
    {
        var xs = Enumerable.Range(1, length).ToArray();
        return HasDesk(sql) ? new { xs, desk = 3 } : new { xs };
    }

    /// <summary>The statement with its list and its other parameter written as literals.</summary>
    private static string WrittenOut(string sql, int length) =>
        sql.Replace("@xs", $"({string.Join(", ", Enumerable.Range(1, length))})", StringComparison.Ordinal)
            .Replace("@desk", "3", StringComparison.Ordinal);

    private static async Task<ulong> DigestAsync(ChalkEngine engine, PreparedQuery query, object values)
    {
        await using var execution = await engine.ExecuteAsync(query, values, ct: Ct);
        return execution.Plan.PlanDigest;
    }

    /// <summary>Every row as text, in an order of their own: the statements without one may answer in any.</summary>
    private static async Task<List<string>> RowsAsync(ChalkEngine engine, PreparedQuery query, object? values)
    {
        var rows = new List<string>();
        await using var execution = values is null
            ? await engine.ExecuteAsync(query, ct: Ct)
            : await engine.ExecuteAsync(query, values, ct: Ct);
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch).Select(r => string.Join('|', r.Select(v => v ?? "NULL"))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private sealed class RecordingAudit : IEntitlementsAudit
    {
        public List<EntitlementsAuditEvent> Events { get; } = [];

        public void Executed(EntitlementsAuditEvent audited) => Events.Add(audited);
    }

    internal sealed class CountingPlanner(IQueryPlanner inner) : IQueryPlanner
    {
        private int _plans;

        public int Plans => Volatile.Read(ref _plans);

        public bool AcceptsCatalogDeltas => inner.AcceptsCatalogDeltas;

        public ValueTask<PlannerInfo> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);

        public ValueTask RegisterCatalogAsync(CatalogRegistration registration, CancellationToken ct = default) =>
            inner.RegisterCatalogAsync(registration, ct);

        public ValueTask RegisterStatisticsAsync(StatisticsRegistration statistics, CancellationToken ct = default) =>
            inner.RegisterStatisticsAsync(statistics, ct);

        public ValueTask<PlanResult> PlanAsync(PlanRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _plans);
            return inner.PlanAsync(request, ct);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
