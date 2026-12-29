using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Extensions.Logging;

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
    /// past it the statement's own plan serves, with the same rows, and only one new plan takes another's
    /// place until some time has passed.
    /// </summary>
    [Fact]
    public async Task Many_optional_filters_keep_a_bounded_number_of_plans()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(Six.Sql, ct: Ct);
        var asked = desk.Planner.Plans;

        for (var round = 0; round < 2; round++)
        {
            for (var given = 0; given < Six.Combinations; given++)
            {
                Assert.Equal(Six.Rows(given), (await RunAsync(desk.Engine, query, Six.Values(given))).Rows);
            }

            Assert.Equal(asked + PrepareOptions.DefaultPlanCacheSize + 1, desk.Planner.Plans);
        }

        // A minute on, one more: how long it has waited gives no more of them.
        desk.Clock.Advance(TimeSpan.FromMinutes(1));
        for (var given = 0; given < Six.Combinations; given++)
        {
            Assert.Equal(Six.Rows(given), (await RunAsync(desk.Engine, query, Six.Values(given))).Rows);
        }

        Assert.Equal(asked + PrepareOptions.DefaultPlanCacheSize + 2, desk.Planner.Plans);
    }

    /// <summary>
    /// The host says how many of these plans a statement keeps, and it keeps as many after its rows have
    /// moved. The rows are right whatever the number, and with none, no run asks the planner for a plan.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(Six.Combinations - 1)]
    [InlineData(Six.Combinations)]
    [InlineData(int.MaxValue)]
    public async Task The_host_says_how_many_plans_are_kept(int size)
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(Six.Sql, new PrepareOptions { PlanCacheSize = size }, Ct);

        // One more than are kept, since the first to come after them takes a place at once.
        var made = size is 0 ? 0 : Math.Min(size, Six.Combinations - 1) + 1;
        Assert.Equal(made, await AskedAsync());
        Assert.Equal(0, await AskedAsync());
        if (size is 0)
        {
            Assert.Same(query.Plan, (await RunAsync(desk.Engine, query, Six.Values(3))).Plan);
        }

        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "fills", Fills(12_000)).DeferPlanning(), Ct);
        await desk.Engine.PlanAsync(Ct);
        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "fills", Fills()).DeferPlanning(), Ct);
        await desk.Engine.PlanAsync(Ct);
        Assert.Equal(made, await AskedAsync());

        async Task<int> AskedAsync()
        {
            var asked = desk.Planner.Plans;
            for (var given = 0; given < Six.Combinations; given++)
            {
                Assert.Equal(Six.Rows(given), (await RunAsync(desk.Engine, query, Six.Values(given))).Rows);
            }

            return desk.Planner.Plans - asked;
        }
    }

    /// <summary>A data source's statements keep as many plans as the options it prepares them with say.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 3)]
    [InlineData(PrepareOptions.DefaultPlanCacheSize, 8)]
    public async Task A_data_source_says_how_many_plans_its_statements_keep(int size, int made)
    {
        await using var desk = await DeskAsync();
        await using var source = desk.Engine.AsDataSource(
            new ChalkDataSourceOptions { Prepare = new PrepareOptions { PlanCacheSize = size } });
        await using var connection = await source.OpenConnectionAsync(Ct);
        var asked = desk.Planner.Plans;

        for (var round = 0; round < 2; round++)
        {
            for (var given = 0; given < 8; given++)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = Six.Sql;
                foreach (var (value, name) in Six.Values(given).Zip("abcdef"))
                {
                    command.Parameters.Add(new ChalkParameter { ParameterName = $"@{name}", Value = value ?? DBNull.Value });
                }

                var rows = 0;
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    rows++;
                }

                Assert.Equal(Six.Rows(given).Count, rows);
            }

            // The statement itself, and what its runs asked for.
            Assert.Equal(1 + made, desk.Planner.Plans - asked);
        }
    }

    /// <summary>A negative size is refused before the planner is asked for anything.</summary>
    [Fact]
    public async Task A_negative_number_of_plans_is_refused()
    {
        await using var desk = await DeskAsync();
        var asked = desk.Planner.Plans;
        var options = new PrepareOptions { PlanCacheSize = -1 };

        var refused = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await desk.Engine.PrepareAsync(Six.Sql, options, Ct));
        Assert.Contains(nameof(PrepareOptions.PlanCacheSize), refused.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => desk.Engine.AsDataSource(new ChalkDataSourceOptions { Prepare = options }));
        Assert.Equal(asked, desk.Planner.Plans);
    }

    /// <summary>
    /// A shape that comes after every place is taken takes the place of one that is no longer run, and
    /// never of one that is.
    /// </summary>
    [Fact]
    public async Task A_new_plan_takes_the_place_of_one_out_of_use()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(Six.Sql, ct: Ct);
        int[] first = [.. Enumerable.Range(0, PrepareOptions.DefaultPlanCacheSize)];
        Assert.Equal(PrepareOptions.DefaultPlanCacheSize, await AskedAsync(first));

        // All but the sixth are run again, so its place is the one to give up, though five are older.
        int[] others = [.. first.Where(given => given != 5)];
        Assert.Equal(0, await AskedAsync(others));
        Assert.Equal(1, await AskedAsync(40));
        Assert.Equal(0, await AskedAsync([40, .. others]));

        // The sixth is answered by the statement's own plan until another place may be given up.
        Assert.Equal(0, await AskedAsync(5));
        desk.Clock.Advance(AnsweredPlans.Between - TimeSpan.FromTicks(1));
        Assert.Equal(0, await AskedAsync(5));
        desk.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(1, await AskedAsync(5));
        Assert.Equal(0, await AskedAsync(5));

        // How many plans these shapes had made, run one after another.
        async Task<int> AskedAsync(params int[] shapes)
        {
            var asked = desk.Planner.Plans;
            foreach (var given in shapes)
            {
                Assert.Equal(Six.Rows(given), (await RunAsync(desk.Engine, query, Six.Values(given))).Rows);
            }

            return desk.Planner.Plans - asked;
        }
    }

    /// <summary>Runs that need the same new plan together wait for one planning of it, and share the plan.</summary>
    [Fact]
    public async Task Runs_at_once_share_one_planning()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        var asked = desk.Planner.Plans;
        var planner = desk.Planner.Hold(int.MaxValue);

        var runs = Enumerable.Range(1, 24).Select(id => Task.Run(() => RunAsync(desk.Engine, query, [id]), Ct)).ToList();
        var none = Task.Run(() => RunAsync(desk.Engine, query, [null]), Ct);
        await desk.Planner.AskedAsync(asked + 2);
        Assert.DoesNotContain(runs, r => r.IsCompleted);
        planner.SetResult();

        Assert.Equal(Enumerable.Range(1, 24).Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (await Task.WhenAll(runs)).Select(r => Assert.Single(r.Rows)));
        Assert.Equal(2_000, (await none).Rows.Count);
        Assert.Equal(asked + 2, desk.Planner.Plans);
        Assert.Single((await Task.WhenAll(runs)).Select(r => r.Plan).Distinct(ReferenceEqualityComparer.Instance));
    }

    /// <summary>
    /// A run that is cancelled stops waiting at once, even the one that asked first. The plan is made all
    /// the same, for the runs still waiting and those to come.
    /// </summary>
    [Fact]
    public async Task A_cancelled_run_leaves_the_plan_to_the_others()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        var asked = desk.Planner.Plans;
        var planner = desk.Planner.Hold(int.MaxValue);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var first = desk.Engine.ExecuteAsync(query, new object?[] { 7 }, ct: stop.Token).AsTask();
        await desk.Planner.AskedAsync(asked + 1);
        var second = RunAsync(desk.Engine, query, [8]);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        planner.SetResult();

        Assert.Equal(["8"], (await second).Rows);
        Assert.Equal(["7"], (await RunAsync(desk.Engine, query, [7])).Rows);
        Assert.Equal(asked + 1, desk.Planner.Plans);
    }

    /// <summary>
    /// When the planning they wait for fails, each run has the statement's own plan. The planner is asked
    /// again once it has been left alone for a while.
    /// </summary>
    [Fact]
    public async Task Runs_that_wait_for_a_planner_that_goes_away_run_without_it()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        var asked = desk.Planner.Plans;
        var planner = desk.Planner.Hold(int.MaxValue);
        var runs = Enumerable.Range(1, 8).Select(id => Task.Run(() => RunAsync(desk.Engine, query, [id]), Ct)).ToList();
        await desk.Planner.AskedAsync(asked + 1);
        desk.Planner.Away = true;
        planner.SetResult();

        Assert.All(await Task.WhenAll(runs), r => Assert.Single(r.Rows));
        Assert.Equal(asked + 1, desk.Planner.Plans);

        desk.Planner.Away = false;
        Assert.Equal(["7"], (await RunAsync(desk.Engine, query, [7])).Rows);
        Assert.Equal(asked + 1, desk.Planner.Plans);
        desk.Clock.Advance(AnsweredPlans.Away);
        Assert.Equal(["7"], (await RunAsync(desk.Engine, query, [7])).Rows);
        Assert.Equal(["8"], (await RunAsync(desk.Engine, query, [8])).Rows);
        Assert.Equal(asked + 2, desk.Planner.Plans);
    }

    /// <summary>
    /// F523: a run that comes just as the planning fails does not ask again. The planner's failure is
    /// logged by the run that waited for it, so a run started there comes as early as one can.
    /// </summary>
    [Fact]
    public async Task A_run_that_comes_as_the_planning_fails_asks_for_no_plan()
    {
        var logged = new OnceLogged("the planner made none for these values");
        await using var desk = await DeskAsync(logged);
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        var asked = desk.Planner.Plans;
        Task<(List<string> Rows, Plan Plan)>? late = null;
        logged.Then = () => (late = Task.Run(() => RunAsync(desk.Engine, query, [8]), Ct)).Wait(Ct);
        desk.Planner.Away = true;

        Assert.Equal(["7"], (await RunAsync(desk.Engine, query, [7])).Rows);
        Assert.Equal(["8"], (await late!).Rows);
        Assert.Equal(asked + 1, desk.Planner.Plans);
    }

    /// <summary>F523: nor does a run that had its place before, and only then asks.</summary>
    [Fact]
    public async Task A_run_that_had_its_place_as_the_planner_went_away_asks_for_no_plan()
    {
        var clock = new HandClock();
        var plans = new AnsweredPlans(clock, 2);
        var asked = 0;
        Task<(PreparedQuery.ShapePlan, bool)> Ask()
        {
            asked++;
            throw new PlannerUnavailableException("nowhere", "it is away");
        }

        var place = plans.PlaceOf("a")!;
        plans.HoldOff();
        Assert.Null(await plans.MakeAsync("a", place, Ask, Ct));
        Assert.Equal((0, 0), (asked, plans.Count));
        Assert.Null(plans.PlaceOf("a"));

        clock.Advance(AnsweredPlans.Away);
        await Assert.ThrowsAsync<PlannerUnavailableException>(() => plans.MakeAsync("a", plans.PlaceOf("a")!, Ask, Ct));
        Assert.Equal((1, 0), (asked, plans.Count));
    }

    /// <summary>
    /// A plan asked for before a table grew, and made after, serves the run that waits for it and no
    /// later one: it was made for the rows there were.
    /// </summary>
    [Fact]
    public async Task A_plan_made_while_the_rows_moved_is_not_kept()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR desk = @x", ct: Ct);
        var asked = desk.Planner.Plans;
        var planner = desk.Planner.Hold(1);
        var waiting = RunAsync(desk.Engine, query, [3]);
        await desk.Planner.AskedAsync(asked + 1);

        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "fills", Fills(12_000)).DeferPlanning(), Ct);
        Assert.False(await desk.Engine.PlanAsync(Ct));
        planner.SetResult();
        await waiting;

        asked = desk.Planner.Plans;
        Assert.Equal(1_000, (await RunAsync(desk.Engine, query, [3])).Rows.Count);
        Assert.Equal(1_000, (await RunAsync(desk.Engine, query, [4])).Rows.Count);
        Assert.Equal(asked + 1, desk.Planner.Plans);
    }

    /// <summary>
    /// A list hinted at prepare has one plan for every length, with an optional filter beside it one for
    /// NULL and one for a value. All its lengths go when its place is given up.
    /// </summary>
    [Fact]
    public async Task A_list_s_lengths_share_the_plan_of_a_value()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(
            Six.Sql + " AND desk IN @desks", new { desks = new[] { 1, 2, 3, 4 } }, ct: Ct);
        Assert.Equal(1, await AskedAsync(0, 1, 2, 3, 6, 9));
        Assert.Equal(1, await AskedAsync(1, 1, 2, 3, 6, 9));

        for (var given = 2; given < PrepareOptions.DefaultPlanCacheSize; given++)
        {
            Assert.Equal(1, await AskedAsync(given, 2));
        }

        Assert.Equal(0, await AskedAsync(0, 4));
        Assert.Equal(1, await AskedAsync(40, 2));
        Assert.Equal(0, await AskedAsync(0, 1, 2, 5));
        desk.Clock.Advance(AnsweredPlans.Between);
        Assert.Equal(1, await AskedAsync(2, 2));
        Assert.Equal(0, await AskedAsync(2, 3));

        async Task<int> AskedAsync(int given, params int[] lengths)
        {
            var asked = desk.Planner.Plans;
            foreach (var length in lengths)
            {
                var desks = Enumerable.Range(1, length).ToArray();
                var run = await RunAsync(desk.Engine, query, [.. Six.Values(given), desks]);
                Assert.Equal(Six.Rows(given, desks), run.Rows);
            }

            return desk.Planner.Plans - asked;
        }
    }

    /// <summary>
    /// Runs of many shapes from many threads, while places are given up under them: the rows are right,
    /// and no more plans are kept than may be.
    /// </summary>
    [Fact]
    public async Task Plans_are_kept_and_given_up_under_many_threads()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(Six.Sql, ct: Ct);
        var rows = Enumerable.Range(0, Six.Combinations).Select(Six.Rows).ToArray();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(seed => Task.Run(async () =>
        {
            var random = new Random(seed);
            for (var run = 0; run < 150; run++)
            {
                var given = random.Next(Six.Combinations);
                Assert.Equal(rows[given], (await RunAsync(desk.Engine, query, Six.Values(given))).Rows);
                desk.Clock.Advance(AnsweredPlans.Between / 4);
            }
        }, Ct)));

        var plans = Assert.IsType<PreparedQuery.PlanState>(query.Plans).Answered;
        Assert.Equal(PrepareOptions.DefaultPlanCacheSize, plans.Count);
        Assert.Equal(PrepareOptions.DefaultPlanCacheSize, Enumerable.Range(0, Six.Combinations).Count(given => plans.Find(Six.Key(given)) is not null));
    }

    /// <summary>
    /// F552: a shape that loses its place while its plan is made, and has a new one before the plan is
    /// there, keeps that plan. With one place, a run with NULL takes the first, and a later run with a
    /// value takes it back.
    /// </summary>
    [Fact]
    public async Task A_plan_is_kept_in_the_place_its_shape_has_when_it_is_made()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(
            "SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", new PrepareOptions { PlanCacheSize = 1 }, Ct);
        var asked = desk.Planner.Plans;

        var (first, second, planner) = await TakenBackAsync(desk, query, [7], [null], [8]);
        planner.SetResult();
        Assert.Equal(["7"], (await first).Rows);
        Assert.Equal(["8"], (await second).Rows);
        Assert.Equal(["9"], (await RunAsync(desk.Engine, query, [9])).Rows);
        Assert.Equal(asked + 2, desk.Planner.Plans);
    }

    /// <summary>F552: and so do a list's other lengths, which are written from that plan.</summary>
    [Fact]
    public async Task A_list_s_lengths_are_written_from_a_plan_kept_in_another_place()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(
            "SELECT id FROM main.fills WHERE (@x IS NULL OR id < @x) AND desk IN @desks", new { desks = new[] { 1, 2, 3, 4 } },
            new PrepareOptions { PlanCacheSize = 1 }, Ct);
        var asked = desk.Planner.Plans;

        var (first, second, planner) = await TakenBackAsync(
            desk, query, [15, new[] { 1, 2 }], [null, new[] { 1, 2 }], [15, new[] { 1, 2, 3 }]);
        planner.SetResult();
        Assert.Equal(["1", "13", "14", "2"], (await first).Rows);
        Assert.Equal(["1", "13", "14", "2", "3"], (await second).Rows);
        Assert.Equal(["1", "13"], (await RunAsync(desk.Engine, query, [15, new[] { 1 }])).Rows);
        Assert.Equal(["1", "13", "14", "2"], (await RunAsync(desk.Engine, query, [15, new[] { 1, 2 }])).Rows);
        Assert.Equal(asked + 2, desk.Planner.Plans);
    }

    /// <summary>F552: where no plan could be made, the new place is given up as the first would be.</summary>
    [Fact]
    public async Task A_plan_that_fails_leaves_no_place_behind()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync(
            "SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", new PrepareOptions { PlanCacheSize = 1 }, Ct);

        var (first, second, planner) = await TakenBackAsync(desk, query, [7], [null], [8]);
        desk.Planner.Away = true;
        planner.SetResult();
        Assert.Equal(["7"], (await first).Rows);
        Assert.Equal(["8"], (await second).Rows);
        Assert.Equal(0, Assert.IsType<PreparedQuery.PlanState>(query.Plans).Answered.Count);
    }

    /// <summary>
    /// A run whose plan the planner keeps waiting, a run of another shape that takes its place, and a run
    /// of the first shape that takes the place back and waits for the same plan.
    /// </summary>
    private static async Task<(Task<(List<string> Rows, Plan Plan)> First, Task<(List<string> Rows, Plan Plan)> Second, TaskCompletionSource Planner)>
        TakenBackAsync(Trading desk, PreparedQuery query, object?[] first, object?[] other, object?[] again)
    {
        var plans = Assert.IsType<PreparedQuery.PlanState>(query.Plans).Answered;
        var asked = desk.Planner.Plans;
        var planner = desk.Planner.Hold(1);
        var waiting = Task.Run(() => RunAsync(desk.Engine, query, first), Ct);
        await desk.Planner.AskedAsync(asked + 1);
        var place = plans.Places.Single();

        await RunAsync(desk.Engine, query, other);
        Assert.NotEqual(place.Key, plans.Places.Single().Key);
        desk.Clock.Advance(AnsweredPlans.Between);

        var later = Task.Run(() => RunAsync(desk.Engine, query, again), Ct);
        while (plans.Places.SingleOrDefault()?.Key != place.Key)
        {
            await Task.Delay(5, Ct);
        }

        Assert.NotSame(place, plans.Places.Single());
        Assert.False(waiting.IsCompleted || later.IsCompleted);
        return (waiting, later, planner);
    }

    /// <summary>
    /// F552: many threads over few places, with a planner that answers sooner or later: when the last run
    /// is done, every place taken has its plan. Short rounds, since only how one ends can be told.
    /// </summary>
    [Fact]
    public async Task No_place_is_left_without_its_plan()
    {
        await using var desk = await DeskAsync();
        var query = await desk.Engine.PrepareAsync("SELECT id FROM main.fills WHERE @x IS NULL OR id = @x", ct: Ct);
        await RunAsync(desk.Engine, query, [7]);
        var made = Assert.IsType<PreparedQuery.PlanState>(query.Plans).Answered;
        var plan = made.Find(made.Places.Single().Key)!;

        var empty = 0;
        for (var round = 0; round < 4_000; round++)
        {
            var clock = new HandClock();
            var plans = new AnsweredPlans(clock, 2);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(seed => Task.Run(async () =>
            {
                var random = new Random(seed + (8 * round));
                for (var run = 0; run < 4; run++)
                {
                    var key = random.Next(4).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (plans.Find(key) is null && plans.PlaceOf(key) is { } place)
                    {
                        Assert.Same(plan, await plans.MakeAsync(key, place, () => MakeAsync(random.Next(8)), Ct));
                    }

                    clock.Advance(AnsweredPlans.Between);
                }
            }, Ct)));
            empty += plans.Places.Count(place => plans.Find(place.Key) is null);
        }

        Assert.Equal(0, empty);

        async Task<(PreparedQuery.ShapePlan, bool)> MakeAsync(int yields)
        {
            for (var yielded = 0; yielded < yields; yielded++)
            {
                await Task.Yield();
            }

            return (plan, false);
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

    /// <summary>A statement of six optional filters, so of 64 shapes: bit n of one is whether filter n is given.</summary>
    private static class Six
    {
        public const int Combinations = 1 << 6;

        private static readonly string[] Filters = ["id > @a", "desk = @b", "qty < @c", "id < @d", "desk <> @e", "qty > @f"];
        private static readonly int[] Given = [100, 3, 400, 1_500, 5, 20];

        public static readonly string Sql =
            "SELECT id FROM main.fills WHERE " + string.Join(" AND ", Filters.Select(f => $"({f[^2..]} IS NULL OR {f})"));

        public static object?[] Values(int given) => [.. Given.Select((v, i) => (given >> i & 1) == 1 ? (object?)v : null)];

        public static string Key(int given) =>
            string.Join(',', Given.Select((_, i) => (given >> i & 1) == 1 ? PlaceholderSlot.SomeValue : PlaceholderSlot.NoValue));

        public static List<string> Rows(int given) => Rows(given, null);

        public static List<string> Rows(int given, int[]? desks)
        {
            var v = Values(given);
            return
            [
                .. Fills()
                    .Where(f => (v[0] is null || f.Id > 100) && (v[1] is null || f.Desk == 3) && (v[2] is null || f.Qty < 400)
                        && (v[3] is null || f.Id < 1_500) && (v[4] is null || f.Desk != 5) && (v[5] is null || f.Qty > 20)
                        && (desks is null || desks.Contains(f.Desk)))
                    .Select(f => f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Order(StringComparer.Ordinal),
            ];
        }
    }

    /// <summary>Times the engine's upkeep by hand. What a statement reads as now is still the real time.</summary>
    private sealed class HandClock : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed record Trading(ChalkEngine Engine, PocoSource Source, WatchedPlanner Planner, HandClock Clock) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private static List<Fill> Fills(int count = 2_000) => [.. Enumerable.Range(1, count).Select(i => new Fill(i, i % 12, i % 500))];

    private Task<Trading> DeskAsync(params BindingConverter[] converters) => DeskAsync(null, converters);

    private async Task<Trading> DeskAsync(ILoggerFactory? log, params BindingConverter[] converters)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("fills", Fills(), t => t.UniqueKey(f => f.Id).UniqueIndex(f => f.Id))
            .AddTable("desks", Enumerable.Range(0, 12).Select(i => new Desk(i, $"desk {i}")).ToList(), t => t.UniqueKey(d => d.Id))
            .Build();
        var planner = new WatchedPlanner(sidecar.CreatePlanner());
        var clock = new HandClock();
        var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "optional-values",
            Execution = new ExecutionOptions { TimeProvider = clock },
            Sources = [source, .. RemoteFixture.Shared.Sources.Where(s => s.SourceId is "duck" or "sqlite")],
            Planner = planner,
            BindingConverters = converters,
            LoggerFactory = log,
        });
        return new Trading(engine, source, planner, clock);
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

    /// <summary>Does <see cref="Then"/> the first time a message with <paramref name="text"/> is logged.</summary>
    private sealed class OnceLogged(string text) : ILoggerFactory, ILogger
    {
        private Action? _then;

        public Action? Then { set => _then = value; }

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains(text, StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _then, null)?.Invoke();
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Counts what the planner is asked, keeps the last of it, and can be away, or slow to answer.</summary>
    private sealed class WatchedPlanner(IQueryPlanner inner) : IQueryPlanner
    {
        private int _plans;

        public int Plans => Volatile.Read(ref _plans);

        public PlanRequest? Last { get; private set; }

        public bool Away { get; set; }

        private TaskCompletionSource? _held;
        private int _toHold;

        /// <summary>Keeps the next <paramref name="plans"/> asked for waiting until the source returned is set.</summary>
        public TaskCompletionSource Hold(int plans)
        {
            _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _toHold, plans);
            return _held;
        }

        /// <summary>Waits until the planner has been asked for this many plans.</summary>
        public async Task AskedAsync(int plans)
        {
            while (Plans < plans)
            {
                await Task.Delay(5, Ct);
            }
        }

        public bool AcceptsCatalogDeltas => inner.AcceptsCatalogDeltas;

        public ValueTask<PlannerInfo> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);

        public ValueTask RegisterCatalogAsync(CatalogRegistration registration, CancellationToken ct = default) =>
            inner.RegisterCatalogAsync(registration, ct);

        public ValueTask RegisterStatisticsAsync(StatisticsRegistration statistics, CancellationToken ct = default) =>
            inner.RegisterStatisticsAsync(statistics, ct);

        public async ValueTask<PlanResult> PlanAsync(PlanRequest request, CancellationToken ct = default)
        {
            var held = Interlocked.Decrement(ref _toHold) >= 0 ? _held : null;
            Last = request;
            Interlocked.Increment(ref _plans);
            if (held is not null)
            {
                await held.Task.WaitAsync(ct);
            }

            return Away ? throw new PlannerUnavailableException("nowhere", "it is away") : await inner.PlanAsync(request, ct);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
