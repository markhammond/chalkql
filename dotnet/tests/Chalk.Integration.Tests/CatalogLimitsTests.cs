using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using SourcePairRule = Chalk.Catalog.SourcePairRule;

namespace Chalk.Integration.Tests;

/// <summary>
/// The two limits an engine has, over a statement that reads several catalogs: how many rows a join made
/// here may fetch, judged when the statement is prepared and so before any executor has it, and how much
/// memory one execution may hold.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogLimitsTests(SharedSidecar sidecar)
{
    /// <summary>Three rows of each of two databases, neither with a policy or a condition, so that all are fetched.</summary>
    private const string ThreeOfEach = "SELECT t.id, l.label FROM db.teams t JOIN own.links l ON l.company = t.company";

    private static readonly string[] Joined = ["1|x", "2|red", "3|y"];

    private sealed record Place(string Name, string City, int Rank);

    private Task<RunningWorld> StartAsync(CatalogWorld world)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return world.StartAsync(sidecar.CreatePlanner());
    }

    private static CrossSourceJoinPolicy Most(long rows) => new() { LocalJoinMaxRows = rows };

    /// <summary>The same join with its databases in one catalog, where nothing but a join made here is allowed.</summary>
    private static CrossSourceJoinPolicy Here(long rows) => new()
    {
        LocalJoinMaxRows = rows,
        Pairs = [new SourcePairRule { Allowed = [JoinStrategy.Local], Preferred = JoinStrategy.Local }],
    };

    private static void IsRefused(WorldAnswer answer, long fetched, long most)
    {
        var refused = Assert.IsType<PlanningException>(answer.Refused);
        Assert.Equal(ChalkErrorCodes.CrossSourceJoinRefused, refused.Code);
        Assert.Contains($"a local cross-source join over {fetched} fetched rows of one source", refused.Message);
        Assert.Contains($"local_join_max_rows is {most} for each source", refused.Message);
        Assert.Null(answer.Prepared);
        Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));
    }

    /// <summary>
    /// Each database's rows are counted by themselves, in catalogs of their own as in one, and nobody is
    /// asked when one has too many.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_join_that_would_fetch_too_much_is_refused_when_prepared(bool apart)
    {
        var world = new CatalogWorld { Apart = apart };
        await using var enough = await StartAsync(world with { OfTheStatement = Here(3) });
        await using var few = await StartAsync(world with { OfTheStatement = Here(2) });

        Assert.Equal(Joined, (await enough.AskAsync(ThreeOfEach)).Rows);
        IsRefused(await few.AskAsync(ThreeOfEach), fetched: 3, most: 2);
    }

    /// <summary>What a statement says is what holds for it, whether that is more than the engine allows or less.</summary>
    [Fact]
    public async Task A_statements_own_limit_replaces_the_engines()
    {
        var world = new CatalogWorld();
        await using var engines = await StartAsync(world with { LocalJoinMaxRows = 2 });
        await using var raised = await StartAsync(world with { LocalJoinMaxRows = 2, OfTheStatement = Most(3) });
        await using var lowered = await StartAsync(world with { LocalJoinMaxRows = 1_000, OfTheStatement = Most(1) });

        IsRefused(await engines.AskAsync(ThreeOfEach), fetched: 3, most: 2);
        Assert.Equal(Joined, (await raised.AskAsync(ThreeOfEach)).Rows);
        IsRefused(await lowered.AskAsync(ThreeOfEach), fetched: 3, most: 1);
    }

    /// <summary>A database read twice is counted for both, and the refusal names the one with too many.</summary>
    [Fact]
    public async Task A_database_a_join_reads_twice_is_counted_for_both_reads()
    {
        const string Sql =
            "SELECT t.id FROM db.teams t JOIN (SELECT company FROM own.links UNION ALL SELECT company FROM db.staff) x "
            + "ON x.company = t.company";
        var world = new CatalogWorld { Way = JoinStrategy.Local };
        world = world with { Db = world.Db.With("staff", null) };
        await using var enough = await StartAsync(world with { LocalJoinMaxRows = 7 });
        await using var few = await StartAsync(world with { LocalJoinMaxRows = 6 });

        Assert.Equal(["1", "1", "2", "2", "2", "3", "3"], (await enough.AskAsync(Sql)).Rows);
        var answer = await few.AskAsync(Sql);
        IsRefused(answer, fetched: 7, most: 6);
        Assert.Contains("about 7 rows from 'db'", answer.Refused!.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A table of this process costs nothing to fetch, so only the database's three rows are counted
    /// beside its five thousand.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_source_of_this_process_holds_is_not_counted(bool apart)
    {
        const string Sql = "SELECT f.rank, l.label FROM own.links l JOIN other.firms f ON f.name = l.company";
        var world = new CatalogWorld { Apart = apart };
        world = world with { Other = world.Other with { Instead = Places } };
        await using var enough = await StartAsync(world with { OfTheStatement = Here(3) });
        await using var few = await StartAsync(world with { OfTheStatement = Here(2) });

        Assert.Equal(["1|red", "2|y"], (await enough.AskAsync(Sql)).Rows);
        IsRefused(await few.AskAsync(Sql), fetched: 3, most: 2);

        static ISourceRuntime Places() =>
            new PocoSourceBuilder("other", "other").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable(
                    "firms",
                    (Place[])[new("acme", "Rome", 1), new("apex", "Bern", 2), .. Enumerable.Range(3, 4_998).Select(i => new Place($"f{i}", "x", i))],
                    t => t.UniqueKey(p => p.Name))
                .Build();
    }

    /// <summary>
    /// Each part is held whole, and what is held counts against what an execution may hold. In one catalog
    /// the same rows go by a batch at a time and fit. The catalog after the one that is too much is not asked.
    /// </summary>
    [Fact]
    public async Task The_rows_a_catalog_gave_count_against_the_memory_an_execution_may_hold()
    {
        const string Sql = "SELECT COUNT(*) FROM (SELECT i FROM own.numbers UNION ALL SELECT rank FROM other.firms) x";
        var world = new CatalogWorld();
        world = world with
        {
            Pushdown = PushdownLevel.None,
            Own = world.Own with
            {
                Script = "CREATE TABLE numbers(i INTEGER NOT NULL);"
                    + $"INSERT INTO numbers {CatalogWorld.Many.Replace("4000", "100000", StringComparison.Ordinal)} SELECT i FROM n;",
            },
        };
        await using var one = await StartAsync(world with { Apart = false, MaxBytes = 500_000 });
        await using var few = await StartAsync(world with { MaxBytes = 500_000 });
        await using var enough = await StartAsync(world with { MaxBytes = 5_000_000 });

        Assert.Equal(["104002"], (await one.AskAsync(Sql)).Rows);
        Assert.Equal(["104002"], (await enough.AskAsync(Sql)).Rows);
        var answer = await few.AskAsync(Sql);
        Assert.IsType<ArenaBudgetExceededException>(answer.Refused);
        Assert.NotEmpty(answer.Asked["own"]);
        Assert.Empty(answer.Asked["other"]);
    }

    /// <summary>
    /// A caller may stop the search for a plan and take the best so far. That settles how the catalogs' rows
    /// are joined here: what each is asked was settled before, and in full.
    /// </summary>
    [Fact]
    public async Task A_search_that_is_stopped_asks_each_catalog_what_a_whole_one_does()
    {
        var world = new CatalogWorld();
        await using var whole = await StartAsync(world);
        await using var stopped = await StartAsync(world with { Planning = new() { StopToken = new CancellationToken(canceled: true) } });
        var early = 0;
        foreach (var statement in CatalogSweep.Some(CatalogStatements.Telling, 4))
        {
            var expected = await whole.AskAsync(statement.Sql, statement.Parameters);
            var answer = await stopped.AskAsync(statement.Sql, statement.Parameters);
            Assert.True(answer.Refused is null, $"{statement.Sql}\n  {answer.Refused}");
            Assert.Equal(statement.Rows, answer.Rows);
            Assert.Equal(expected.Asked, answer.Asked);
            early += answer.Prepared!.Query.PlanningState.TerminationReason == PlanningTerminationReason.StoppedByHost ? 1 : 0;
        }

        Assert.True(early > 5, $"only {early} were stopped");
    }

    /// <summary>
    /// A rule for a source of each of two catalogs that asks for keys to be sent, or rows to be shipped,
    /// could only be ignored, so it is refused, wherever it is given.
    /// </summary>
    [Theory]
    [InlineData(JoinStrategy.Lookup, true)]
    [InlineData(JoinStrategy.Broadcast, true)]
    [InlineData(JoinStrategy.Adaptive, false)]
    [InlineData(JoinStrategy.Lookup, false)]
    public async Task A_rule_that_would_send_one_catalogs_rows_to_another_is_refused(JoinStrategy way, bool only)
    {
        var rule = new CrossSourceJoinPolicy
        {
            Pairs =
            [
                new SourcePairRule
                {
                    LeftSource = "db", RightSource = "other", Allowed = only ? [way] : [], Preferred = only ? JoinStrategy.Unspecified : way,
                },
            ],
        };
        const string Why = "pair rule 'db' -> 'other' names a source of the catalog 'east' and one of 'west'";

        var made = await Assert.ThrowsAsync<CatalogValidationException>(() => StartAsync(new CatalogWorld { OfTheEngine = rule }));
        Assert.Equal(ChalkErrorCodes.InvalidJoinPolicy, made.Code);
        Assert.Contains(Why, made.Message, StringComparison.Ordinal);

        await using var world = await StartAsync(new CatalogWorld { OfTheStatement = rule });
        var answer = await world.AskAsync(ThreeOfEach);
        var refused = Assert.IsAssignableFrom<ChalkException>(answer.Refused);
        Assert.Equal(ChalkErrorCodes.InvalidJoinPolicy, refused.Code);
        Assert.Contains(Why, refused.Message, StringComparison.Ordinal);

        await using var one = await StartAsync(new CatalogWorld { Apart = false, OfTheEngine = rule, OfTheStatement = rule });
        Assert.Equal(Joined, (await one.AskAsync(ThreeOfEach)).Rows);
    }

    /// <summary>One that names a source of each and allows a join made here says what happens anyway.</summary>
    [Fact]
    public async Task A_rule_that_keeps_their_join_here_is_not()
    {
        var rule = new CrossSourceJoinPolicy
        {
            Pairs =
            [
                new SourcePairRule { LeftSource = "db", RightSource = "own", Allowed = [JoinStrategy.Local] },
                new SourcePairRule { RightSource = "own", Preferred = JoinStrategy.Lookup },
            ],
        };
        await using var world = await StartAsync(new CatalogWorld { OfTheEngine = rule, OfTheStatement = rule });

        Assert.Equal(Joined, (await world.AskAsync(ThreeOfEach)).Rows);
    }
}
