using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// The plans of an optional filter over one value, <c>@id IS NULL OR id = @id</c> (F492). A run with a
/// value has the plan of the filter written alone, so an index serves it, and a run with NULL the plan of
/// the statement without it. Each is planned the first time it is wanted; the statement's own plan, which
/// tests the value as it runs, serves wherever one of those would not do.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OptionalValuePlansTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A statement with <c>{0}</c> for its filter, the filter, the same with a value of 7, and with NULL:
    /// a table in process, one in DuckDB and one in SQLite; the test after the filter, and
    /// <c>IS NOT NULL</c>; beside another filter, in a join, and in <c>HAVING</c>; and by number.
    /// </summary>
    public static TheoryData<string, string, string, string> Statements() => new()
    {
        { "SELECT id FROM main.fills WHERE {0}", "@x IS NULL OR id = @x", "id = @x", "TRUE" },
        { "SELECT id FROM main.fills WHERE {0}", "$1 IS NULL OR id = $1", "id = $1", "TRUE" },
        { "SELECT id FROM main.fills WHERE id < 90 AND ({0})", "desk = @x OR @x is null", "desk = @x", "TRUE" },
        { "SELECT id FROM main.fills WHERE {0}", "@x IS NOT NULL AND desk <> @x", "desk <> @x", "FALSE" },
        { "SELECT f.id FROM main.fills f JOIN main.desks d ON f.desk = d.id WHERE {0}", "@x IS NULL OR d.id = @x", "d.id = @x", "TRUE" },
        { "SELECT desk, COUNT(*) FROM main.fills GROUP BY desk HAVING {0}", "@x IS NULL OR desk = @x", "desk = @x", "TRUE" },
        { "SELECT id FROM main.fills WHERE {0}", "NOT (@x IS NOT NULL) OR qty BETWEEN @x AND 9", "qty BETWEEN @x AND 9", "TRUE" },
        { "SELECT o_orderkey FROM duck.orders WHERE {0}", "@x IS NULL OR o_custkey = @x", "o_custkey = @x", "TRUE" },
        { "SELECT o_orderkey FROM sqlite.orders WHERE {0}", "(@x IS NULL OR o_custkey = @x)", "o_custkey = @x", "TRUE" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_run_has_the_plan_of_the_filter_alone_or_of_none(string select, string filter, string alone, string none)
    {
        await using var desk = await DeskAsync();
        var engine = desk.Engine;
        var query = await engine.PrepareAsync(Written(select, filter), ct: Ct);
        var withValue = await engine.PrepareAsync(Written(select, alone), ct: Ct);
        var without = await engine.PrepareAsync(Written(select, none), ct: Ct);
        var asked = desk.Planner.Plans;

        foreach (var x in new object?[] { 7, null, 8, DBNull.Value, 7 })
        {
            var (rows, plan) = await RunAsync(engine, query, [x]);
            var (expected, same) = x is null or DBNull
                ? await RunAsync(engine, without, [])
                : await RunAsync(engine, withValue, [x]);

            Assert.Equal(expected, rows);
            Assert.Equal(Shape(same), Shape(plan));
        }

        // One for a value, whatever it is, and one for NULL.
        Assert.Equal(asked + 2, desk.Planner.Plans);
    }

    /// <summary>The filter alone seeks the index over its column, which the test beside it kept from it.</summary>
    [Fact]
    public async Task A_value_seeks_an_index()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id, desk FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);

        Assert.DoesNotContain(PlanWalker.Rels(query.Plan), r => r.KindCase == Rel.KindOneofCase.IndexLookup);
        var (one, seek) = await RunAsync(desk.Engine, query, [7]);
        var (all, scan) = await RunAsync(desk.Engine, query, [null]);

        Assert.Equal(["7|7"], one);
        Assert.Contains(PlanWalker.Rels(seek), r => r.KindCase == Rel.KindOneofCase.IndexLookup);
        Assert.Equal(2_000, all.Count);
        Assert.DoesNotContain(PlanWalker.Rels(scan), r => r.KindCase is Rel.KindOneofCase.IndexLookup or Rel.KindOneofCase.Filter);
    }

    /// <summary>A database is sent the filter alone, or no filter.</summary>
    [Theory]
    [InlineData("duck")]
    [InlineData("sqlite")]
    public async Task A_database_is_sent_the_filter_alone_or_none(string source)
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(
            $"SELECT o_orderkey FROM {source}.orders WHERE @x IS NULL OR o_custkey = @x", ct: Ct);

        Assert.Contains("IS NULL OR", Sent(query.Plan), StringComparison.Ordinal);
        var value = Sent((await RunAsync(desk.Engine, query, [7])).Plan);
        Assert.Contains("WHERE", value, StringComparison.Ordinal);
        Assert.DoesNotContain("NULL", value, StringComparison.Ordinal);
        Assert.DoesNotContain("WHERE", Sent((await RunAsync(desk.Engine, query, [null])).Plan), StringComparison.Ordinal);
    }

    /// <summary>
    /// Every filter is optional apart from the others. A statement keeps a bounded number of these plans:
    /// past it the statement's own plan serves, with the same rows.
    /// </summary>
    [Fact]
    public async Task Many_optional_filters_keep_a_bounded_number_of_plans()
    {
        await using var desk = await DeskAsync();
        string[] filters = ["id > @a", "desk = @b", "qty < @c", "id < @d", "desk <> @e", "qty > @f"];
        int?[] values = [100, 3, 400, 1_500, 5, 20];
        var query = await desk.Engine.PrepareAsync(
            "SELECT id FROM main.fills WHERE "
            + string.Join(" AND ", filters.Select(f => $"({f[^2..]} IS NULL OR {f})")), ct: Ct);
        var asked = desk.Planner.Plans;

        for (var round = 0; round < 2; round++)
        {
            for (var given = 0; given < 1 << filters.Length; given++)
            {
                object?[] some = [.. values.Select((v, i) => (given >> i & 1) == 1 ? (object?)v : null)];
                var expected = Fills()
                    .Where(f => (some[0] is null || f.Id > 100) && (some[1] is null || f.Desk == 3) && (some[2] is null || f.Qty < 400)
                        && (some[3] is null || f.Id < 1_500) && (some[4] is null || f.Desk != 5) && (some[5] is null || f.Qty > 20))
                    .Select(f => f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Order(StringComparer.Ordinal);

                Assert.Equal(expected, (await RunAsync(desk.Engine, query, some)).Rows);
            }

            Assert.Equal(asked + PreparedQuery.PlanState.MostAnswered, desk.Planner.Plans);
        }
    }

    /// <summary>
    /// What a run returns has one table model, whichever plan it runs: a column that is the parameter
    /// itself may hold NULL in all of them.
    /// </summary>
    [Fact]
    public async Task The_columns_are_the_same_in_every_plan()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(
            "SELECT id, CASE WHEN desk > 1 THEN desk ELSE @x END AS picked FROM main.fills "
            + "WHERE id < 4 AND (@x IS NULL OR id = @x)", ct: Ct);

        foreach (var (x, expected) in new (object?, string[])[]
        {
            (1, ["1|1"]),
            (null, ["1|NULL", "2|2", "3|3"]),
        })
        {
            await using var execution = await desk.Engine.ExecuteAsync(query, [x], ct: Ct);
            Assert.Equal(Model(query.OutputSchema), Model(execution.Schema));
            Assert.Equal(expected, await RowsAsync(execution));
        }

        static IEnumerable<(string, Apache.Arrow.Types.ArrowTypeId, bool)> Model(Apache.Arrow.Schema schema) =>
            schema.FieldsList.Select(f => (f.Name, f.DataType.TypeId, f.IsNullable));
    }

    private readonly record struct DeskId(int? Value);

    /// <summary>
    /// A converter may make NULL of a value that is not, so a value it takes runs the statement's own plan,
    /// where the test is of what the converter made.
    /// </summary>
    [Fact]
    public async Task A_value_a_converter_takes_is_tested_after_it()
    {
        await using var desk = await DeskAsync(BindingConverter.From<DeskId>(d => d.Value));
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        var asked = desk.Planner.Plans;

        Assert.Equal(["7"], (await RunAsync(desk.Engine, query, [new DeskId(7)])).Rows);
        Assert.Equal(2_000, (await RunAsync(desk.Engine, query, [new DeskId(null)])).Rows.Count);
        Assert.Equal(asked, desk.Planner.Plans);

        Assert.Equal(2_000, await OnceAsync(desk.Engine, new { x = new DeskId(null) }));
        Assert.Equal(1, await OnceAsync(desk.Engine, new { x = new DeskId(7) }));
    }

    /// <summary>A statement run once is planned once, for the value it is run with.</summary>
    [Fact]
    public async Task A_statement_run_once_is_planned_once()
    {
        await using var desk = await DeskAsync();

        foreach (var (x, rows) in new (int?, int)[] { (7, 1), (null, 2_000) })
        {
            var asked = desk.Planner.Plans;
            Assert.Equal(rows, await OnceAsync(desk.Engine, new { x }));
            Assert.Equal(rows, await OnceAsync(desk.Engine, new Dictionary<string, object?> { ["@x"] = x }));
            Assert.Equal(rows, await OnceAsync(desk.Engine, new object?[] { x }));
            Assert.Equal(asked + 3, desk.Planner.Plans);
        }

        // What does not fit the statement is refused as it was.
        await Assert.ThrowsAsync<ArgumentException>(() => OnceAsync(desk.Engine, new { y = 7 }));
        await Assert.ThrowsAsync<ParameterBindingException>(() => OnceAsync(desk.Engine, new { x = new[] { 7, 8 } }));
        await Assert.ThrowsAsync<ParameterBindingException>(() => OnceAsync(desk.Engine, new { x = "seven" }));
    }

    /// <summary>
    /// What is hinted at prepare is only what is expected: a hint of NULL is no hint for the plan of a
    /// value, nor a value's for the plan of NULL, and either serves the other.
    /// </summary>
    [Fact]
    public async Task A_hint_reaches_only_the_plan_it_is_about()
    {
        await using var desk = await DeskAsync();
        const string sql = "SELECT id FROM main.fills WHERE @x IS NULL OR id = @x";

        foreach (var (hint, about) in new (object, object?)[] { (DBNull.Value, null), (7, 7) })
        {
            var query = await desk.Engine.PrepareAsync(sql, new { x = hint }, ct: Ct);
            foreach (var x in new object?[] { 7, null })
            {
                Assert.Equal(x is null ? 2_000 : 1, (await RunAsync(desk.Engine, query, [x])).Rows.Count);
                Assert.Equal(Equals(x, about) ? 1 : 0, desk.Planner.Last!.ParameterHints.Count);
            }
        }
    }

    /// <summary>
    /// A prepared statement runs without its planner, on the plan it was prepared with, and does not wait
    /// for the planner again at each run.
    /// </summary>
    [Fact]
    public async Task A_prepared_statement_runs_while_the_planner_is_away()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        var asked = desk.Planner.Plans;
        desk.Planner.Away = true;

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(["7"], (await RunAsync(desk.Engine, query, [7])).Rows);
            Assert.Equal(2_000, (await RunAsync(desk.Engine, query, [null])).Rows.Count);
        }

        Assert.Equal(asked + 1, desk.Planner.Plans);
    }

    /// <summary>
    /// A table that has grown has the statement planned again, and where its own plan stays, the others
    /// are made again on the new numbers by the runs that want them.
    /// </summary>
    [Fact]
    public async Task The_plans_are_made_again_when_the_rows_have_moved()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR desk = @x", ct: Ct);
        await BothAsync(2_000);
        var asked = desk.Planner.Plans;
        await BothAsync(2_000);
        Assert.Equal(asked, desk.Planner.Plans);

        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "fills", Fills(12_000)).DeferPlanning(), Ct);
        Assert.False(await desk.Engine.PlanAsync(Ct));

        asked = desk.Planner.Plans;
        await BothAsync(12_000);
        await BothAsync(12_000);
        Assert.Equal(asked + 2, desk.Planner.Plans);

        async Task BothAsync(int fills)
        {
            Assert.Equal(Fills(fills).Count(f => f.Desk == 3), (await RunAsync(desk.Engine, query, [3])).Rows.Count);
            Assert.Equal(fills, (await RunAsync(desk.Engine, query, [null])).Rows.Count);
        }
    }

    /// <summary>
    /// A principal is shown their own rows whether a filter is on or left out, and a table they read only
    /// through the filter stays under its policy in every plan.
    /// </summary>
    [Theory]
    [InlineData("SELECT id, org_id, first_name, last_name FROM members", "id = @x", "id = 1")]
    [InlineData(
        "SELECT id, org_id, first_name, last_name FROM members",
        "id IN (SELECT member_id FROM orders WHERE id = @x)",
        "id IN (SELECT member_id FROM orders WHERE id = 1)")]
    public async Task An_entitled_optional_filter_keeps_its_policy(string all, string filter, string written)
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
        var seen = new HashSet<int>();

        foreach (var (_, context) in TenancyFixture.Principals)
        {
            PreparedQuery query = await entitled.PrepareAsync($"{all} WHERE @x IS NULL OR {filter}", context, ct: Ct);
            PreparedQuery mine = await entitled.PrepareAsync(all, context, ct: Ct);
            PreparedQuery one = await entitled.PrepareAsync($"{all} WHERE {written}", context, ct: Ct);

            var rows = (await RunAsync(engine, query, [null])).Rows;
            Assert.Equal((await RunAsync(engine, mine, [])).Rows, rows);
            Assert.Equal((await RunAsync(engine, one, [])).Rows, (await RunAsync(engine, query, [1])).Rows);
            seen.Add(rows.Count);
        }

        Assert.True(seen.Count > 1, "every principal saw the same number of rows");
    }

    // ---- the parts ----

    public sealed record Fill(int Id, int Desk, int Qty);

    public sealed record Desk(int Id, string Name);

    private sealed record Trading(ChalkEngine Engine, PocoSource Source, WatchedPlanner Planner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private static List<Fill> Fills(int count = 2_000) => [.. Enumerable.Range(1, count).Select(i => new Fill(i, i % 12, i % 500))];

    private async Task<Trading> DeskAsync(params BindingConverter[] converters)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("fills", Fills(), t => t.UniqueKey(f => f.Id).UniqueIndex(f => f.Id))
            .AddTable("desks", Enumerable.Range(0, 12).Select(i => new Desk(i, $"desk {i}")).ToList(), t => t.UniqueKey(d => d.Id))
            .Build();
        var planner = new WatchedPlanner(sidecar.CreatePlanner());
        var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "optional-values",
            Sources = [source, .. RemoteFixture.Shared.Sources.Where(s => s.SourceId is "duck" or "sqlite")],
            Planner = planner,
            BindingConverters = converters,
        });
        return new Trading(engine, source, planner);
    }

    private static string Written(string select, string filter) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, select, filter);

    private static string Sent(Plan plan) =>
        Assert.Single(PlanWalker.Rels(plan), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;

    /// <summary>What a plan does, by its operators and what it sends, apart from which parameters it numbers.</summary>
    private static List<string> Shape(Plan plan) =>
        [.. PlanWalker.Rels(plan).Select(r => r.KindCase == Rel.KindOneofCase.RemoteQuery ? r.RemoteQuery.QueryText : r.KindCase.ToString())];

    private static async Task<(List<string> Rows, Plan Plan)> RunAsync(ChalkEngine engine, PreparedQuery query, object?[] values)
    {
        await using var execution = await engine.ExecuteAsync(query, values, ct: Ct);
        return (await RowsAsync(execution), execution.Plan);
    }

    /// <summary>Every row as text, in an order of their own.</summary>
    private static async Task<List<string>> RowsAsync(QueryExecution execution)
    {
        var rows = new List<string>();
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

    /// <summary>How many fills one call that prepares and runs returns.</summary>
    private static async Task<int> OnceAsync(ChalkEngine engine, object parameters)
    {
        const string sql = "SELECT id FROM main.fills WHERE @x IS NULL OR id = @x";
        var batches = parameters switch
        {
            IReadOnlyList<object?> ordinals => engine.QueryAsync(sql, ordinals, ct: Ct),
            IReadOnlyDictionary<string, object?> named => engine.QueryAsync(sql, named, ct: Ct),
            _ => engine.QueryAsync(sql, parameters, ct: Ct),
        };
        var rows = 0;
        await foreach (var batch in batches)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        return rows;
    }

    /// <summary>Counts what the planner is asked, keeps the last of it, and can be away.</summary>
    private sealed class WatchedPlanner(IQueryPlanner inner) : IQueryPlanner
    {
        private int _plans;

        public int Plans => Volatile.Read(ref _plans);

        public PlanRequest? Last { get; private set; }

        public bool Away { get; set; }

        public bool AcceptsCatalogDeltas => inner.AcceptsCatalogDeltas;

        public ValueTask<PlannerInfo> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);

        public ValueTask RegisterCatalogAsync(CatalogRegistration registration, CancellationToken ct = default) =>
            inner.RegisterCatalogAsync(registration, ct);

        public ValueTask RegisterStatisticsAsync(StatisticsRegistration statistics, CancellationToken ct = default) =>
            inner.RegisterStatisticsAsync(statistics, ct);

        public ValueTask<PlanResult> PlanAsync(PlanRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _plans);
            Last = request;
            return Away ? throw new PlannerUnavailableException("nowhere", "it is away") : inner.PlanAsync(request, ct);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
