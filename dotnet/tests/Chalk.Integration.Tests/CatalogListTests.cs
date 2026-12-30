using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using AssociationDescriptor = Chalk.Catalog.AssociationDescriptor;
using Disclosure = Chalk.Entitlements.Disclosure;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using StepDirection = Chalk.Entitlements.StepDirection;

namespace Chalk.Integration.Tests;

/// <summary>
/// An engine with a list of catalogs answers a statement as one catalog of the same sources does: the
/// same rows in either executor, the same labels, and the same refusals, with nothing asked for a
/// statement that is refused. What it is asked is <see cref="CatalogsAskedApartTests"/>'s.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogListTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<RunningWorld> StartAsync(CatalogWorld world)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return world.StartAsync(sidecar.CreatePlanner());
    }

    private static async Task GivesItsRowsAsync(RunningWorld running, bool everyCatalogIsAsked)
    {
        var unasked = new List<string>();
        foreach (var statement in CatalogStatements.All)
        {
            var answer = await running.AskAsync(statement.Sql, statement.Parameters);

            Assert.True(answer.Refused is null, $"{statement.Sql}\n  {answer.Refused}");
            Assert.True(
                statement.Rows.SequenceEqual(answer.Rows),
                $"{statement.Sql}\n  gave {string.Join(" ; ", answer.Rows)}\n  not  {string.Join(" ; ", statement.Rows)}");

            // Whatever the others gave: only the statement's own words, or what a database says of itself,
            // can leave it unasked.
            unasked.AddRange(
                from database in answer.Asked
                where everyCatalogIsAsked && database.Value.Length == 0
                    && statement.Sql.Contains(database.Key + ".", StringComparison.Ordinal)
                    && !CatalogStatements.Contradicting.Contains(statement.Sql)
                    && !(database.Key == "db" && CatalogStatements.Settled.Contains(statement.Sql))
                select $"{statement.Sql}\n  didn't ask {database.Key}");
        }

        Assert.True(unasked.Count == 0, string.Join('\n', unasked));
    }

    [Theory]
    [InlineData(true, false, JoinStrategy.Unspecified, false)]
    [InlineData(true, true, JoinStrategy.Unspecified, false)]
    [InlineData(false, false, JoinStrategy.Unspecified, false)]
    [InlineData(false, true, JoinStrategy.Unspecified, false)]
    [InlineData(true, false, JoinStrategy.Unspecified, true)]
    [InlineData(true, true, JoinStrategy.Unspecified, true)]
    [InlineData(true, false, JoinStrategy.Lookup, false)]
    [InlineData(true, false, JoinStrategy.Broadcast, false)]
    [InlineData(true, false, JoinStrategy.Adaptive, true)]
    public async Task Every_statement_gives_the_rows_it_gives_in_one_catalog(bool apart, bool reference, JoinStrategy way, bool atRun)
    {
        await using var running = await StartAsync(new CatalogWorld { Apart = apart, Reference = reference, Way = way, AtRun = atRun });

        await GivesItsRowsAsync(running, everyCatalogIsAsked: apart);
    }

    /// <summary>
    /// A list of one catalog is the engine it is without a list: each statement has the same plan, to the
    /// last number in it, asks the same and gives the same, whichever way its joins are made.
    /// </summary>
    [Theory]
    [InlineData(false, JoinStrategy.Unspecified, false)]
    [InlineData(true, JoinStrategy.Unspecified, false)]
    [InlineData(false, JoinStrategy.Lookup, false)]
    [InlineData(false, JoinStrategy.Local, true)]
    public async Task One_catalog_in_a_list_is_planned_as_sources_alone_are(bool reference, JoinStrategy way, bool atRun)
    {
        var world = new CatalogWorld { Apart = false, Reference = reference, Way = way, AtRun = atRun };
        await using var sources = await StartAsync(world);
        await using var list = await StartAsync(world with { Named = true });
        Assert.All(sources.Engine.Catalog.Schemas, schema => Assert.Equal(string.Empty, schema.Catalog));
        Assert.All(list.Engine.Catalog.Schemas, schema => Assert.Equal("all", schema.Catalog));

        foreach (var statement in CatalogStatements.All)
        {
            var expected = await sources.AskAsync(statement.Sql, statement.Parameters);
            var found = await list.AskAsync(statement.Sql, statement.Parameters);

            Assert.True(expected.Prepared is not null && found.Prepared is not null, $"{statement.Sql}\n{expected.Refused}\n{found.Refused}");
            Assert.Equal(expected.Prepared.Plan.ToString(), found.Prepared.Plan.ToString());
            Assert.Equal(expected.Asked, found.Asked);
            Assert.Equal(statement.Rows, found.Rows);
        }

        foreach (var sql in CatalogStatements.Refused)
        {
            Assert.Equal((await sources.AskAsync(sql)).Refused?.Message, (await list.AskAsync(sql)).Refused?.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_statement_gives_the_same_rows_over_PostgreSQL(bool apart)
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        await using var running = await StartAsync(new CatalogWorld { Apart = apart, Postgres = postgres.Fixture });

        await GivesItsRowsAsync(running, everyCatalogIsAsked: apart);
    }

    /// <summary>Nothing a policy refuses is let through by the cut, and no database hears of it.</summary>
    [Fact]
    public async Task What_a_policy_refuses_in_one_catalog_it_refuses_across_two()
    {
        await using var one = await StartAsync(new CatalogWorld { Apart = false });
        await using var two = await StartAsync(new CatalogWorld());
        foreach (var sql in CatalogStatements.Refused)
        {
            var expected = await one.AskAsync(sql);
            var answer = await two.AskAsync(sql);

            var refused = Assert.IsType<EntitlementException>(answer.Refused);
            Assert.Equal(expected.Refused?.Message, refused.Message);
            Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));
        }
    }

    /// <summary>
    /// One catalog answers this, as it knows the condition never holds and the hidden column is never read.
    /// Across two, no table's own facts shorten the statement, so it is refused as it is over a column that
    /// may be NULL.
    /// </summary>
    [Fact]
    public async Task What_a_column_never_being_NULL_lets_through_in_one_catalog_is_refused_across_two()
    {
        const string Sql = "SELECT CASE WHEN m.company IS NULL THEN m.qty ELSE 0 END AS q, f.city FROM db.members m JOIN other.firms f ON f.rank = m.id";
        await using var one = await StartAsync(new CatalogWorld { Apart = false });
        await using var loose = await StartAsync(new CatalogWorld { Apart = false }.Loosened());
        await using var two = await StartAsync(new CatalogWorld());

        Assert.Null((await one.AskAsync(Sql)).Refused);
        var expected = Assert.IsType<EntitlementException>((await loose.AskAsync(Sql)).Refused);
        var answer = await two.AskAsync(Sql);
        Assert.Equal(expected.Message, Assert.IsType<EntitlementException>(answer.Refused).Message);
        Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));
    }

    /// <summary>With a column beside each that says what a row discloses, that says the same too.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_statement_discloses_what_it_does_in_one_catalog(bool inColumns)
    {
        var world = inColumns ? new CatalogWorld { Options = new() { IncludeDisclosureColumns = true } } : new CatalogWorld();
        await using var one = await StartAsync(world with { Apart = false });
        await using var loose = await StartAsync((world with { Apart = false }).Loosened());
        await using var two = await StartAsync(world);
        foreach (var statement in CatalogStatements.All)
        {
            var settled = CatalogStatements.Settled.Contains(statement.Sql);
            var inOne = await (settled ? loose : one).AskAsync(statement.Sql, statement.Parameters);
            var apart = await two.AskAsync(statement.Sql, statement.Parameters);
            Assert.True(inOne.Rows.SequenceEqual(apart.Rows), $"{statement.Sql}\n  gave {string.Join(" ; ", apart.Rows)}\n  not  {string.Join(" ; ", inOne.Rows)}");
            var expected = inOne.Prepared!;
            var answer = apart.Prepared!;

            Assert.Equal(Labels(expected), Labels(answer));
            Assert.Equal(Tables(expected, settled), Tables(answer, settled));
            Assert.Equal(expected.Entitlements.DescriptorHashes.Order(), answer.Entitlements.DescriptorHashes.Order());
            Assert.Equal(Types(expected), Types(answer));
        }

        static string[] Labels(EntitledQuery query) =>
            [query.Plan.OutputType.Fields.Count.ToString(), .. query.Columns.Select(c => $"{c.Name} {c.Disclosure}")];

        // Whether it is the policy that a condition contradicts, or the column itself, is the loosened world's own.
        static string[] Tables(EntitledQuery query, bool settled) =>
            [.. query.Entitlements.Tables.Select(t => $"{t.Schema}.{t.Table} {t.Visibility} {!settled && t.Contradiction}").Distinct().Order()];

        static string[] Types(EntitledQuery query) =>
            [.. query.Plan.OutputType.Fields.Select(f => $"{f.Name} {f.Type.Kind}")];
    }

    /// <summary>How many rows a join here may read is judged when the statement is prepared, before anyone is asked.</summary>
    [Fact]
    public async Task A_join_too_large_to_make_here_is_refused_before_anyone_is_asked()
    {
        await using var two = await StartAsync(new CatalogWorld { LocalJoinMaxRows = 500 });

        var refused = await two.AskAsync("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company");
        Assert.Contains("a local cross-source join over", refused.Refused?.Message);
        Assert.All(refused.Asked, asked => Assert.Empty(asked.Value));

        var small = await two.AskAsync("SELECT m.id, l.label FROM db.members m JOIN own.links l ON l.company = m.company");
        Assert.Equal(["2|red", "3|y", "4|red"], small.Rows);
    }

    [Fact]
    public async Task A_table_may_be_named_with_its_catalog()
    {
        await using var two = await StartAsync(new CatalogWorld());

        Assert.Equal(["2|Rome", "4|Rome"], (await two.AskAsync(
            "SELECT m.id, firms.city FROM east.db.members m JOIN west.other.firms ON firms.name = m.company WHERE firms.city = 'Rome'")).Rows);
        Assert.Contains("'db' not found within 'west'", (await two.AskAsync("SELECT id FROM west.db.members")).Refused?.Message);
    }

    /// <summary>
    /// Two policies that name their caller's values alike, and a caller that is not the same to both.
    /// Given for one catalog, a value is never read by the other's policy.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Each_catalogs_policy_reads_the_callers_values_given_for_it(bool atRun, bool reference)
    {
        var world = new CatalogWorld { AtRun = atRun, Reference = reference };
        world = world with
        {
            Db = world.Db.With("members", CatalogWorld.Members("company IN (@ctx.seen) OR id = @ctx.own")).With("staff", null),
            Other = world.Other.With("firms", CatalogWorld.Firms("name IN (@ctx.seen) OR rank = @ctx.own")),
            Caller = RequestContext.ForCatalogs(new Dictionary<string, RequestContext>
            {
                ["east"] = Seeing(1, "acme"),
                ["west"] = Seeing(2, "rival"),
            }),
        };
        await using var two = await StartAsync(world);

        Assert.Equal(["1", "2", "4"], (await two.AskAsync("SELECT id FROM db.members")).Rows);
        Assert.Equal(["apex", "f2", "rival"], (await two.AskAsync("SELECT name FROM other.firms")).Rows);
        Assert.Equal(["1|rival", "2|NULL", "4|NULL"], (await two.AskAsync(
            "SELECT m.id, f.name FROM db.members m LEFT JOIN other.firms f ON f.name = m.company")).Rows);

        // Values given for a catalog the engine doesn't have are nobody's, so its own policy has none.
        await using var mistaken = await StartAsync(world with
        {
            Caller = RequestContext.ForCatalogs(new Dictionary<string, RequestContext>
            {
                ["esat"] = Seeing(1, "acme"),
                ["west"] = Seeing(2, "rival"),
            }),
        });
        var answer = await mistaken.AskAsync("SELECT m.id, f.name FROM db.members m LEFT JOIN other.firms f ON f.name = m.company");
        Assert.Contains("seen", Assert.IsAssignableFrom<ChalkException>(answer.Refused).Message, StringComparison.Ordinal);
        Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));

        static RequestContext Seeing(int own, string seen) => new()
        {
            Scalars = new Dictionary<string, object?> { ["own"] = own },
            Lists = new Dictionary<string, ContextRelation> { ["seen"] = ContextRelation.Of("seen", seen) },
        };
    }

    private sealed record Place(string Name, string City, string Code, int Rank);

    /// <summary>
    /// A table of this process is read by an index of its own where one serves, forwards or backwards and
    /// under its policy, whether the others are in its catalog or not.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_table_of_this_process_is_read_by_a_descending_index(bool apart, bool reference)
    {
        var world = new CatalogWorld { Apart = apart, Reference = reference };
        await using var running = await StartAsync(world with { Other = world.Other with { Instead = Places } });

        (string Sql, string[] Rows)[] statements =
        [
            ("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company", ["2|Rome", "3|Bern", "4|Rome"]),
            ("SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.rank = s.id - 1 AND f.rank BETWEEN 1 AND 3", ["2|Rome", "3|Bern"]),
            ("SELECT s.id, x.rank FROM db.staff s CROSS JOIN (SELECT rank FROM other.firms WHERE rank < 5 ORDER BY rank DESC FETCH FIRST 1 ROW ONLY) x", ["2|4", "3|4", "4|4"]),
            ("SELECT s.id, (SELECT MIN(f.rank) FROM other.firms f WHERE f.rank > 2) FROM db.staff s", ["2|4", "3|4", "4|4"]),
            ("SELECT s.id, f.rank FROM db.staff s ASOF JOIN other.firms f MATCH_CONDITION s.id > f.rank ON f.name = s.company", ["2|1", "3|1", "4|2"]),
        ];
        var read = 0;
        foreach (var (sql, rows) in statements)
        {
            var answer = await running.AskAsync(sql);
            Assert.True(answer.Refused is null, $"{sql}\n{answer.Refused}");
            Assert.Equal(rows, answer.Rows);
            read += PlanWalker.Has(answer.Prepared!.Query.Plan, Rel.KindOneofCase.IndexLookup) ? 1 : 0;
        }

        // The reference executor is given plans that read every table whole.
        Assert.True(reference || read > 1, $"only {read} read the index");

        static ISourceRuntime Places() =>
            new PocoSourceBuilder("other", "other").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable(
                    "firms",
                    (Place[])
                    [
                        new("rival", "Oslo", "RIVAL", 3), new("apex", "Bern", "APEX", 2), new("acme", "Rome", "ACME", 1),
                        .. Enumerable.Range(1, 5_000).Select(i => new Place($"f{i}", "x", $"F{i}", i + 3)),
                    ],
                    t => t.UniqueKey(p => p.Name)
                        .Index("by_rank", IndexKind.Ordered, unique: false, [SortDirection.DescNullsFirst], p => p.Rank)
                        .Entitlement(CatalogWorld.Firms("city IN (@ctx.cities)")))
                .Build();
    }

    /// <summary>What isn't planned apart is refused by its name, and nobody is asked anything.</summary>
    [Theory]
    [InlineData("SELECT s.id, u.x FROM db.staff s JOIN other.firms f ON f.name = s.company CROSS JOIN UNNEST(ARRAY[1, 2]) AS u(x)", "Uncollect in a statement over more than one catalog")]
    [InlineData("SELECT s.id, r.rank FROM db.staff s JOIN TABLE(other.ranked(1)) r ON r.name = s.company", "a native query's arguments in a statement over more than one catalog")]
    public async Task A_shape_that_is_not_planned_apart_is_refused_by_name(string sql, string what)
    {
        var world = new CatalogWorld();
        var tables = world.Other.Tables;
        await using var two = await StartAsync(world with
        {
            Other = world.Other with
            {
                Tables = source => tables(source).AddNativeQuery(
                    "ranked", "SELECT name, rank FROM firms WHERE rank = @at", configure: q => q.Parameter("at", ChalkType.Int32()).Public()),
            },
        });

        var answer = await two.AskAsync(sql);

        Assert.Contains(what, Assert.IsType<PlanningException>(answer.Refused).Message);
        Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));
    }

    /// <summary>One catalog's list settled ahead of the other's, on a statement prepared without either.</summary>
    [Fact]
    public async Task A_statement_narrowed_by_one_catalogs_values_asks_the_other_what_it_did()
    {
        const string Sql = "SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company";
        var world = new CatalogWorld { AtRun = true };
        await using var running = await StartAsync(world);
        var open = await running.AskAsync(Sql);
        Assert.Equal(["2|Rome", "3|Bern", "4|Rome"], open.Rows);

        var narrowed = await open.Prepared!.NarrowAsync(
            new RequestContext { Lists = new Dictionary<string, ContextRelation> { ["tenants"] = world.Caller.Lists["tenants"] } }, Ct);
        var answer = await running.AskAsync(narrowed);

        Assert.Equal(open.Rows, answer.Rows);
        Assert.Equal(open.Asked["other"], answer.Asked["other"]);
        Assert.NotEqual(open.Asked["db"], answer.Asked["db"]);
    }

    /// <summary>A table that changed since the statement was prepared stops it, whichever catalog the table is in.</summary>
    [Theory]
    [InlineData("db", "staff", false)]
    [InlineData("other", "firms", false)]
    [InlineData("db", "staff", true)]
    [InlineData("other", "firms", true)]
    public async Task A_statement_is_stale_once_a_table_of_any_catalog_changes_shape(string database, string table, bool reference)
    {
        const string Sql = "SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company";
        string[] rows = ["2|Rome", "3|Rome", "4|Bern"];
        await using var running = await StartAsync(new CatalogWorld { Reference = reference });
        var before = await running.AskAsync(Sql);
        Assert.Equal(rows, before.Rows);
        Assert.False(before.Prepared!.Query.IsStale);

        await running.ChangeAsync(database, $"ALTER TABLE {table} ADD COLUMN more INTEGER");
        await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source(database)), Ct);

        Assert.True(before.Prepared.Query.IsStale);
        var stopped = await running.AskAsync(before.Prepared);
        Assert.IsType<StalePlanException>(stopped.Refused);
        Assert.All(stopped.Asked, asked => Assert.Empty(asked.Value));
        Assert.Equal(rows, (await running.AskAsync(Sql)).Rows);
    }

    /// <summary>
    /// A row whose policy raises, here for dividing by zero, is not shown, and the host is told of it with
    /// the table it is in, as in one catalog.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task What_a_policy_could_not_decide_is_told(bool apart, bool reference)
    {
        var world = new CatalogWorld { Apart = apart, Reference = reference, Pushdown = PushdownLevel.None };
        world = world with { Db = world.Db.With("staff", new() { RowPredicate = "10 / (id - 3) <> 0 AND company IN (@ctx.tenants)" }) };
        await using var running = await StartAsync(world);
        var undecided = new Undecided();
        var prepared = await running.Engine.WithEntitlements(new(), indeterminate: undecided).PrepareAsync(
            "SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company", world.Caller, new() { Pushdown = PushdownLevel.None }, Ct);

        Assert.Equal(["2|Rome", "4|Bern"], (await running.AskAsync(prepared)).Rows);
        var told = Assert.Single(undecided.Told);
        Assert.Contains("staff", told.Tables);
    }

    private sealed class Undecided : IIndeterminateDecisions
    {
        public List<IndeterminateDecision> Told { get; } = [];

        public void Resolved(IndeterminateDecision decision) => Told.Add(decision);
    }

    /// <summary>
    /// A plan is checked before it is run: one that asks a catalog in another's part, or outside any,
    /// is not.
    /// </summary>
    [Theory]
    [InlineData("as another's", "the part of the catalog 'west' reads the source 'db' of 'east'")]
    [InlineData("as no one's", "a source of 'east' is read outside its catalog's part")]
    [InlineData("in another's", "the part of the catalog 'west' reads the rows of the shared plan 1")]
    public async Task A_plan_that_mixes_catalogs_is_not_run(string how, string what)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await new CatalogWorld().StartAsync(new MixingPlanner(sidecar.CreatePlanner(), plan =>
        {
            var (east, west) = (plan.Shared.First(s => s.Catalog == "east"), plan.Shared.First(s => s.Catalog == "west"));
            switch (how)
            {
                case "as another's":
                    east.Catalog = "west";
                    break;
                case "as no one's":
                    east.Catalog = string.Empty;
                    break;
                default:
                    west.Rel = new() { SharedRef = new() { Id = east.Id }, RowType = east.Rel.RowType };
                    break;
            }
        }));

        var answer = await running.AskAsync("SELECT name FROM db.near UNION ALL SELECT name FROM other.firms");

        Assert.Contains(what, answer.Refused?.ToString());
        Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));
    }

    private sealed class MixingPlanner(IQueryPlanner inner, Action<Chalk.Ir.Plan> mix) : IQueryPlanner
    {
        public bool AcceptsCatalogDeltas => inner.AcceptsCatalogDeltas;

        public ValueTask<PlannerInfo> GetInfoAsync(CancellationToken ct = default) => inner.GetInfoAsync(ct);

        public ValueTask RegisterCatalogAsync(CatalogRegistration registration, CancellationToken ct = default) =>
            inner.RegisterCatalogAsync(registration, ct);

        public ValueTask RegisterStatisticsAsync(StatisticsRegistration statistics, CancellationToken ct = default) =>
            inner.RegisterStatisticsAsync(statistics, ct);

        public async ValueTask<PlanResult> PlanAsync(PlanRequest request, CancellationToken ct = default)
        {
            var result = await inner.PlanAsync(request, ct);
            mix(result.Plan);
            result.Plan.PlanDigest = Chalk.Ir.PlanDigest.Compute(result.Plan);
            return result;
        }

        public ValueTask<RedactedSql> RedactSqlAsync(RedactSqlRequest request, CancellationToken ct = default) =>
            inner.RedactSqlAsync(request, ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // ------------------------------------------------------------------ what an engine is refused

    private static Task<ChalkEngine> CreateAsync(ChalkEngineOptions options) => ChalkEngine.CreateAsync(options, Ct).AsTask();

    private sealed record Row(int Id, string Name);

    private static readonly Row[] Rows = [new(1, "a"), new(2, "b")];

    private static PocoSource Source(string id, Action<PocoTableBuilder<Row>>? configure = null) =>
        new PocoSourceBuilder(id, id).NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(id + "1", Rows, t =>
            {
                t.UniqueKey(r => r.Id);
                configure?.Invoke(t);
            }).Build();

    private ChalkEngineOptions Options(params ChalkCatalog[] catalogs) => Tied([], catalogs);

    private ChalkEngineOptions Tied(AssociationDescriptor[] associations, params ChalkCatalog[] catalogs)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return new()
        {
            ContextId = "catalog-list", Catalogs = catalogs, Associations = associations, Planner = sidecar.CreatePlanner(),
        };
    }

    [Fact]
    public async Task Two_catalogs_of_one_name_a_source_in_two_and_two_sources_of_one_name_are_refused()
    {
        var shared = Source("a");

        Assert.Contains("two catalogs are named 'East'", (await Assert.ThrowsAsync<ArgumentException>(
            () => CreateAsync(Options(new("east", [shared]), new("East", [Source("b")]))))).Message);
        Assert.Contains("the source 'a' is in the catalog 'east' and again in 'west'", (await Assert.ThrowsAsync<ArgumentException>(
            () => CreateAsync(Options(new("east", [shared]), new("west", [shared]))))).Message);
        Assert.Contains(
            "give one of them another where it is built, as the first argument of its builder: new PocoSourceBuilder(\"west_a\")",
            (await Assert.ThrowsAsync<ArgumentException>(
                () => CreateAsync(Options(new("east", [shared]), new("west", [Source("a")]))))).Message,
            StringComparison.OrdinalIgnoreCase);
        var unnamed = await Assert.ThrowsAsync<CatalogValidationException>(() => CreateAsync(Options(
            new("east", [Table(new("crm"), "clients")]), new("west", [Table(new("shop"), "orders")]))));
        Assert.Contains("schema name 'main' is used twice", unnamed.Message);
        Assert.Contains("by the source 'crm' of the catalog 'east' and the source 'shop' of 'west'", unnamed.Message);
        Assert.Contains("new PocoSourceBuilder(\"shop\", schemaName: \"west_main\")", unnamed.Message);

        // Named as it says, the engine is made, and each table can be told from the other.
        await using var named = await CreateAsync(Options(
            new("east", [Table(new("crm"), "clients")]), new("west", [Table(new("shop", schemaName: "west_main"), "orders")])));
        Assert.Equal(["clients", "orders"], (await named.PrepareAsync(
            "SELECT c.name, o.id FROM main.clients c JOIN west_main.orders o ON o.id = c.id", ct: Ct)).TablesRead.Select(t => t.Table).Order());

        Assert.Contains("has no source", (await Assert.ThrowsAsync<ArgumentException>(
            () => CreateAsync(Options(new("east", [shared]), new("west", []))))).Message);
        Assert.Contains("given both", (await Assert.ThrowsAsync<ArgumentException>(
            () => CreateAsync(new() { Sources = [shared], Catalogs = [new("east", [Source("b")])], Planner = sidecar.CreatePlanner() }))).Message);
        Assert.Contains("'b' names a catalog and a source of 'b'", (await Assert.ThrowsAsync<CatalogValidationException>(
            () => CreateAsync(Options(new("a1", [shared]), new("b", [Source("b")]))))).Message);

        static PocoSource Table(PocoSourceBuilder source, string name) =>
            source.NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable(name, Rows, t => t.UniqueKey(r => r.Id)).Build();
    }

    /// <summary>What one catalog declares may not name another's table: its query would carry what that table holds.</summary>
    [Fact]
    public async Task A_policy_a_path_and_a_key_that_reach_into_another_catalog_are_refused()
    {
        var parent = Source("b", t => t.Entitlement(new() { RowPredicate = "id = 1" }));
        var through = Source("a", t => t.Entitlement(new() { Through = [new() { Column = 0, ParentSchema = "b", ParentTable = "b1", ParentColumn = 0 }] }));
        AssociationDescriptor[] tie =
            [new() { Name = "ab", FromSchema = "a", FromTable = "a1", FromColumn = "id", ToSchema = "b", ToTable = "b1", ToColumn = "id" }];
        var path = Source("a", t => t.Entitlement(new()
        {
            Inherited =
            [
                new()
                {
                    Kind = "k", EndpointPredicate = "name = 'a'", EndpointSchema = "b", EndpointTable = "b1",
                    Steps = [new() { Schema = "b", Table = "b1", FromColumn = 0, ToColumn = 0, Direction = StepDirection.ToParent }],
                },
            ],
        }));

        foreach (var (options, what) in new[]
        {
            (Options(new("east", [through]), new("west", [parent])), "the policy of 'a.a1', whose rows are seen through 'b.b1',"),
            (Tied(tie, new("east", [Source("a")]), new("west", [parent])), "the association from 'a.a1' to 'b.b1'"),
            (Options(new("east", [path]), new("west", [parent])), "the policy of 'a.a1', whose rows are seen along a path to 'b.b1',"),
        })
        {
            var refused = await Assert.ThrowsAsync<CatalogValidationException>(() => CreateAsync(options));
            Assert.Contains($"{what} reaches from the catalog 'east' into 'west'", refused.Message);
        }

        // In one catalog each is what a host may write.
        await using var one = await CreateAsync(Options(new ChalkCatalog("east", [through, parent])));
    }

    /// <summary>
    /// A policy given while the engine runs is held to the same: one that reaches into another catalog is
    /// refused and leaves what there was, and one that doesn't changes what its own catalog is asked.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_policy_given_while_the_engine_runs_stays_in_its_catalog(bool reference)
    {
        const string Sql = "SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company";
        await using var running = await StartAsync(new CatalogWorld { Reference = reference });
        var before = await running.AskAsync(Sql);
        Assert.Equal(["2|Rome", "3|Rome", "4|Bern"], before.Rows);
        var staff = RefreshTarget.Table("db", "staff");

        var refused = await Assert.ThrowsAsync<CatalogValidationException>(async () => await running.Engine.RefreshAsync(
            r => r.Entitle(staff, new() { Through = [new() { Column = 1, ParentSchema = "other", ParentTable = "firms", ParentColumn = 0 }] }), Ct));
        Assert.Contains("the policy of 'db.staff', whose rows are seen through 'other.firms', reaches from the catalog 'east' into 'west'", refused.Message);
        var still = await running.AskAsync(Sql);
        Assert.Equal(before.Rows, still.Rows);
        Assert.Equal(before.Asked, still.Asked);

        await running.Engine.RefreshAsync(r => r.Entitle(staff, new() { RowPredicate = "company IN (@ctx.tenants) AND id > 2" }), Ct);
        var after = await running.AskAsync(Sql);
        Assert.Equal(["3|Rome", "4|Bern"], after.Rows);
        Assert.Equal(before.Asked["other"], after.Asked["other"]);

        // The reference executor reads the table whole and applies the policy here.
        Assert.Equal(reference, before.Asked["db"] == after.Asked["db"]);
    }
}
