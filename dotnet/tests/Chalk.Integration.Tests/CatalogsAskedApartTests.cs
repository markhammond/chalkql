using System.Collections.Concurrent;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Disclosure = Chalk.Entitlements.Disclosure;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using StepDirection = Chalk.Entitlements.StepDirection;

namespace Chalk.Integration.Tests;

/// <summary>
/// The rule an engine with a list of catalogs keeps: what a catalog is asked depends on the statement
/// and on that catalog, and on nothing in any other. One catalog is varied at a time, in its rows, its
/// numbers, its keys, its order, its policy, what the caller is to it and what it can be asked to do,
/// and what the others are sent, text and bound values, must stay as it was to the character.
/// <see cref="CatalogSweep"/> says how much of it one run checks.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogsAskedApartTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    /// <summary>One thing changed, and the database it is in.</summary>
    internal sealed record Variation(string Name, string Of, Func<CatalogWorld, CatalogWorld> Change);

    private sealed record Member(int Id, string Company, string? Note, int? Qty, int At);

    private sealed record Team(int Id, string Company, string? Label);

    private sealed record Near(string Name, string? City, string? Code);

    private sealed record Firm(string Name, string? City, string? Code, int Rank);

    private sealed record Visit(int Id, int Member, string? Firm, int? Fee);

    private static Variation Db(string name, Func<WorldDatabase, WorldDatabase> change) =>
        new(name, "db", world => world with { Db = change(world.Db) });

    private static Variation Other(string name, Func<WorldDatabase, WorldDatabase> change) =>
        new(name, "other", world => world with { Other = change(world.Other) });

    private static Variation Tenants(string name, string[] tenants) =>
        new(name, "db", world => world with { Caller = CatalogWorld.CallerOf(tenants, ["Rome", "Bern", "x"]) });

    private static WorldDatabase After(WorldDatabase database, string script) =>
        database with { Script = database.Script + script };

    private static WorldDatabase Unkeyed(WorldDatabase database) =>
        database with { Script = database.Script.Replace(" PRIMARY KEY", string.Empty, StringComparison.Ordinal) };

    /// <summary>Every column may be NULL, and a table has one more, which no statement names.</summary>
    private static WorldDatabase Looser(WorldDatabase database, params string[] tables) =>
        database with
        {
            Script = database.Script.Replace(" NOT NULL", string.Empty, StringComparison.Ordinal)
                + string.Concat(tables.Select(table => $"ALTER TABLE {table} ADD COLUMN more INTEGER;")),
        };

    private static WorldDatabase Policy(WorldDatabase database, string table, TableEntitlementDescriptor? policy) =>
        database.With(table, policy);

    private static TableEntitlementDescriptor Hiding(string admits, params (int Column, Disclosure Then, string Mask)[] columns) => new()
    {
        RowPredicate = admits,
        Columns = [.. columns.Select(c => new ColumnEntitlementDescriptor
        {
            Column = c.Column, Rules = [new() { When = admits, Then = c.Then }], Mask = c.Mask,
        })],
    };

    /// <summary>A source that can read a table and do nothing else.</summary>
    private static WorldDatabase Reading(WorldDatabase database) =>
        database with { Capabilities = new() { QueryLanguage = CatalogWorld.Everything().QueryLanguage, SupportsProject = true } };

    private static ISourceRuntime MembersInMemory(bool indexed) =>
        new PocoSourceBuilder("db", "db").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(
                "members",
                new[] { new Member(1, "acme", "p1", 4, 1), new Member(5, "apex", "p2", 6, 2), new Member(6, "zeta", null, 1, 3) },
                t => (indexed ? t.UniqueKey(m => m.Id).OrderedBy(m => m.Company).Index(m => m.Company) : t.UniqueKey(m => m.Id))
                    .Entitlement(CatalogWorld.Members("company IN (@ctx.tenants)")))
            .AddTable("teams", new[] { new Team(1, "acme", "blue"), new Team(2, "zeta", "red") }, t => t.UniqueKey(m => m.Company).OrderedBy(m => m.Company))
            .AddTable("staff", new[] { new Team(1, "acme", "blue") }, t => t.UniqueKey(m => m.Company).Entitlement(new() { RowPredicate = "company IN (@ctx.tenants)" }))
            .AddTable("near", new[] { new Near("acme", "Rome", "ACME") }, t => t.UniqueKey(m => m.Name).OrderedBy(m => m.Name))
            .Build();

    private static ISourceRuntime FirmsInMemory() =>
        new PocoSourceBuilder("other", "other").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(
                "firms",
                new[] { new Firm("acme", "Rome", "ACME", 1), new Firm("apex", "x", "APEX", 2) },
                t => t.UniqueKey(m => m.Name).UniqueKey(m => m.Rank).OrderedBy(m => m.Name).UniqueIndex(m => m.Name)
                    .Entitlement(CatalogWorld.Firms("city IN (@ctx.cities)")))
            .AddTable("visits", new[] { new Visit(1, 2, "acme", 10), new Visit(2, 3, "apex", 5) }, t => t.UniqueKey(m => m.Id).OrderedBy(m => m.Member).Index(m => m.Member))
            .Build();

    internal static readonly Variation[] Variations =
    [
        // Its rows.
        Db("other rows", d => After(d, "DELETE FROM members; INSERT INTO members VALUES (7,'acme','zz',1,1),(8,'apex',NULL,2,2),(9,'apex','qq',3,3); UPDATE teams SET label = 'red'; UPDATE near SET city = 'y';")),
        Db("no rows", d => After(d, "DELETE FROM members; DELETE FROM teams; DELETE FROM staff; DELETE FROM near;")),
        Db("one row", d => After(d, "DELETE FROM members WHERE id <> 3; DELETE FROM teams WHERE id <> 3; DELETE FROM staff WHERE id <> 4;")),
        Db("many rows", d => After(d, $"INSERT INTO members {CatalogWorld.Many} SELECT i + 100, 'acme', 'k' || i, i, i FROM n; INSERT INTO teams {CatalogWorld.Many} SELECT i + 100, 'c' || i, 'red' FROM n; INSERT INTO staff {CatalogWorld.Many} SELECT i + 100, 'apex', 'red' FROM n;")),
        Other("other rows", d => After(d, "UPDATE firms SET city = 'Bern', rank = rank + 2; UPDATE visits SET firm = 'acme', member = 3, fee = 5;")),
        Other("no rows", d => After(d, "DELETE FROM firms; DELETE FROM visits;")),
        Other("one row", d => After(d, "DELETE FROM firms WHERE name <> 'acme'; DELETE FROM visits WHERE id <> 3;")),
        Other("many rows", d => After(d, $"INSERT INTO visits {CatalogWorld.Many} SELECT i + 5000, 2, 'acme', 1 FROM n; INSERT INTO visits SELECT id + 10000, member, firm, fee FROM visits; INSERT INTO visits SELECT id + 30000, member, firm, fee FROM visits;")),

        // Its numbers.
        Db("no row counts", d => d with { Tables = s => s.DiscoverTables() }),
        Db("vast row counts", d => d with { Tables = s => Each(s, ["members", "teams", "staff", "near"], t => t.RowCount(3_000_000_000)) }),
        Db("tiny row counts", d => d with { Tables = s => Each(s, ["members", "teams", "staff", "near"], t => t.RowCount(1)) }),
        Other("no row counts", d => d with { Tables = s => s.DiscoverTables() }),
        Other("vast row counts", d => d with { Tables = s => Each(s, ["firms", "visits"], t => t.RowCount(3_000_000_000)) }),
        Other("tiny row counts", d => d with { Tables = s => Each(s, ["firms", "visits"], t => t.RowCount(1)) }),

        // Its keys, indexes and order.
        Db("no keys", Unkeyed),
        Db("more keys", d => d with
        {
            Tables = s => s.RowCounts(AdoSourceBuilder.RowCountMode.Exact).DiscoverTables()
                .AddTable("teams", configure: t => t.UniqueKey("company").UniqueKey("label").Index("ti", true, "company"))
                .AddTable("members", configure: t => t.ForeignKey("mt", ["company"], "teams", ["company"]).Index("mi", false, "company", "at")),
        }),
        Other("no keys", Unkeyed),
        Other("more keys", d => d with
        {
            Tables = s => s.RowCounts(AdoSourceBuilder.RowCountMode.Exact).DiscoverTables()
                .AddTable("firms", configure: t => t.Index("fi", true, "name").Index("fr", false, "rank", "city"))
                .AddTable("visits", configure: t => t.UniqueKey("member").ForeignKey("vf", ["firm"], "firms", ["name"]).Index("vi", true, "member")),
        }),
        Db("nothing required", d => Looser(d, "members", "teams", "staff", "near")),
        Other("nothing required", d => Looser(d, "firms", "visits")),
        Db("in memory, in order", d => d with { Instead = () => MembersInMemory(indexed: true) }),
        Other("in memory, in order", d => d with { Instead = FirmsInMemory }),

        // What it can be asked to do.
        Db("reads and nothing else", Reading),
        Other("reads and nothing else", Reading),
        Db("dear to ask", Dear),
        Other("dear to ask", Dear),

        // Its policy.
        Db("no policy", d => Policy(Policy(d, "members", null), "staff", null)),
        Db("held to one value", d => Policy(Policy(d, "members", CatalogWorld.Members("company = 'acme'")), "staff", new() { RowPredicate = "company = 'acme'" })),
        Db("admits no row", d => Policy(Policy(d, "members", CatalogWorld.Members("1 = 0")), "staff", new() { RowPredicate = "1 = 0" })),
        Db("admits no row it can show", d => Policy(Policy(d, "members", CatalogWorld.Members("id < 0 AND id > 0")), "staff", new() { RowPredicate = "company = 'a' AND company = 'b'" })),
        Db("hides the key", d => Policy(Policy(d, "members", Hiding("company IN (@ctx.tenants)", (1, Disclosure.None, ""))), "staff", Hiding("company IN (@ctx.tenants)", (1, Disclosure.None, "")))),
        Db("masks the key", d => Policy(Policy(d, "members", Hiding("company IN (@ctx.tenants)", (1, Disclosure.Masked, "'acme'"))), "staff", Hiding("company IN (@ctx.tenants)", (1, Disclosure.Masked, "'acme'")))),
        Db("masks what it showed", d => Policy(d, "members", Hiding("id > 1", (0, Disclosure.Masked, "7"), (2, Disclosure.Masked, "UPPER(note)")))),
        Db("shows groups of a hundred", d => Policy(d, "members", new()
        {
            RowPredicate = "company IN (@ctx.tenants)",
            Columns = [new() { Column = 3, Rules = [new() { When = "company IN (@ctx.tenants)", Then = Disclosure.AggregateOnly }], AggregateOnlyFunctions = ["SUM", "AVG", "COUNT"], MinGroupSize = 100 }],
        })),
        Db("seen through a parent", d => Policy(d with
        {
            Tables = s => s.RowCounts(AdoSourceBuilder.RowCountMode.Exact).DiscoverTables().AddTable("near", configure: t => t.UniqueKey("name")),
        }, "near", new() { RowPredicate = "name IN (@ctx.tenants)" })
            .With("teams", new() { Through = [new() { Column = 1, ParentTable = "near", ParentColumn = 0 }] })),
        Db("seen along a path", d => Policy(d with
        {
            Tables = s => s.RowCounts(AdoSourceBuilder.RowCountMode.Exact).DiscoverTables()
                .AddTable("teams", configure: t => t.ForeignKey("tn", ["company"], "near", ["name"])),
        }, "teams", new()
        {
            Inherited =
            [
                new()
                {
                    Kind = "near", EndpointPredicate = "city = 'Rome'", EndpointTable = "near",
                    Steps = [new() { Table = "near", FromColumn = 1, ToColumn = 0, Direction = StepDirection.ToParent }],
                },
            ],
        })),
        Other("no policy", d => Policy(d, "firms", null)),
        Other("held to one value", d => Policy(d, "firms", CatalogWorld.Firms("name = 'acme'")).With("visits", new() { RowPredicate = "member = 3" })),
        Other("admits no row", d => Policy(d, "firms", CatalogWorld.Firms("1 = 0")).With("visits", new() { RowPredicate = "1 = 0" })),
        Other("hides the key", d => Policy(d, "firms", Hiding("city IN (@ctx.cities)", (0, Disclosure.None, ""), (3, Disclosure.None, "")))),
        Other("masks the key", d => Policy(d, "firms", Hiding("city IN (@ctx.cities)", (0, Disclosure.Masked, "'acme'"), (3, Disclosure.Masked, "2")))),

        // The caller, as the one policy that names it sees it.
        Tenants("one tenant", ["acme"]),
        Tenants("a tenant of no row", ["nobody"]),
        Tenants("no tenant", []),
        Tenants("tenants too many to write out", ["acme", "apex", .. Enumerable.Range(0, 100).Select(i => $"t{i}")]),
        new("no city", "other", w => w with { Caller = CatalogWorld.CallerOf(["acme", "apex"], []) }),
        new("one city", "other", w => w with { Caller = CatalogWorld.CallerOf(["acme", "apex"], ["Rome"]) }),
        new("cities too many to write out", "other", w => w with { Caller = CatalogWorld.CallerOf(["acme", "apex"], ["Rome", .. Enumerable.Range(0, 100).Select(i => $"c{i}")]) }),
    ];

    private static WorldDatabase Dear(WorldDatabase d) => d with
    {
        Tables = s => s.RowCounts(AdoSourceBuilder.RowCountMode.Exact).DiscoverTables()
            .Costs(new() { RemoteCallCost = 1_000_000, RemoteRowCost = 5_000, LookupSeekCost = 0.001, LookupRowCost = 0.001 }),
    };

    /// <summary>The variations that caught the most, or that another way of running a statement may change.</summary>
    private static readonly Variation[] Telling = Named(
        "no rows", "vast row counts", "tiny row counts", "no keys", "in memory, in order", "held to one value",
        "admits no row", "hides the key", "masks the key", "one tenant", "tenants too many to write out", "one city");

    /// <summary>Those of them that every run tries.</summary>
    private static readonly Variation[] Tried = CatalogSweep.Whole
        ? Telling
        : Named("vast row counts", "in memory, in order", "held to one value", "masks the key", "tenants too many to write out");

    private static Variation[] Named(params string[] names) => [.. Variations.Where(v => names.Contains(v.Name))];

    private static AdoSourceBuilder Each(AdoSourceBuilder source, string[] tables, Action<AdoTableBuilder> configure)
    {
        foreach (var table in tables)
        {
            source = source.AddTable(table, configure: configure);
        }

        return source;
    }

    /// <summary>What a variation changed that it may not: a statement, and what another database was then asked.</summary>
    internal sealed record Told(string Variation, string Database, string Sql, string Before, string After)
    {
        public override string ToString() => $"{Sql}\n  '{Variation}' changed what {Database} is asked\n    from {Before}\n    to   {After}";
    }

    private async Task<(List<Told> Told, List<string> Asked, int Compared, IReadOnlyList<string> Refused)> CompareAsync(
        CatalogWorld world, IReadOnlyList<Variation> variations, IReadOnlyList<CatalogStatement> statements, int nth = 1)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var told = new ConcurrentBag<Told>();
        var asked = new ConcurrentBag<string>();
        var compared = 0;
        var refused = new ConcurrentBag<string>();
        var before = new Dictionary<string, WorldAnswer>();
        await using (var running = await world.StartAsync(sidecar.CreatePlanner()))
        {
            foreach (var statement in statements)
            {
                before[statement.Sql] = await running.AskAsync(statement.Sql, statement.Parameters);
                Assert.True(before[statement.Sql].Refused is null, $"{statement.Sql}\n  {before[statement.Sql].Refused}");
            }
        }

        await Parallel.ForEachAsync(
            variations.Select((variation, at) => (variation, at)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestContext.Current.CancellationToken },
            async (one, _) =>
            {
                // Each variation starts at another statement, so between them they ask every one.
                var variation = one.variation;
                await using var running = await variation.Change(world).StartAsync(sidecar.CreatePlanner());
                foreach (var statement in CatalogSweep.Some(statements, nth, one.at))
                {
                    var answer = await running.AskAsync(statement.Sql, statement.Parameters);
                    if (answer.Refused is not null)
                    {
                        refused.Add($"{variation.Name} of {variation.Of}: {answer.Refused.Message}\n    {statement.Sql}");
                        foreach (var (database, queries) in answer.Asked.Where(a => a.Value.Length > 0))
                        {
                            asked.Add($"{statement.Sql}\n  '{variation.Name}' of {variation.Of} refuses it, and {database} was asked {queries}\n  {answer.Refused}");
                        }

                        continue;
                    }

                    foreach (var (database, queries) in answer.Asked.Where(a => world.CatalogOf(a.Key) != world.CatalogOf(variation.Of)))
                    {
                        Interlocked.Increment(ref compared);
                        if (queries != before[statement.Sql].Asked[database])
                        {
                            told.Add(new(variation.Name, database, statement.Sql, before[statement.Sql].Asked[database], queries));
                        }
                    }
                }
            });
        return ([.. told], [.. asked], compared, [.. refused.Order()]);
    }

    private async Task IsKeptAsync(
        CatalogWorld world, IReadOnlyList<Variation> variations, IReadOnlyList<CatalogStatement> statements, int nth = 1)
    {
        var (told, asked, compared, refused) = await CompareAsync(world, variations, statements, nth);

        TestContext.Current.TestOutputHelper?.WriteLine($"{compared} compared, {refused.Count} refused\n" + string.Join('\n', refused));
        Assert.True(told.Count == 0, $"{told.Count} of {compared}\n" + string.Join('\n', told.Take(20)));
        Assert.True(asked.Count == 0, $"{asked.Count} of {refused.Count}\n" + string.Join('\n', asked.Take(20)));
    }

    [Fact]
    public Task No_catalog_is_asked_otherwise_because_of_another() =>
        IsKeptAsync(new CatalogWorld(), Variations, CatalogStatements.All, nth: 16);

    /// <summary>
    /// The same of a statement prepared before the caller is known, of each way to join, of a catalog
    /// with two databases, of the reference executor and of a result that leaves out what is hidden.
    /// </summary>
    [Theory]
    [InlineData("caller at run", 0)]
    [InlineData("look-ups", 1)]
    [InlineData("broadcasts", 2)]
    [InlineData("adaptive, caller at run", 3)]
    [InlineData("two databases in one", 4)]
    [InlineData("reference", 5)]
    [InlineData("hidden columns left out", 6)]
    public Task However_a_statement_is_run_the_rule_holds(string way, int from)
    {
        var world = way switch
        {
            "caller at run" => new CatalogWorld { AtRun = true },
            "look-ups" => new CatalogWorld { Way = JoinStrategy.Lookup },
            "broadcasts" => new CatalogWorld { Way = JoinStrategy.Broadcast },
            "adaptive, caller at run" => new CatalogWorld { Way = JoinStrategy.Adaptive, AtRun = true },
            "two databases in one" => new CatalogWorld { Together = true, Way = JoinStrategy.Lookup },
            "reference" => new CatalogWorld { Reference = true },
            _ => new CatalogWorld
            {
                Options = new() { Redaction = new() { StarExpansion = StarExpansion.Omit }, IncludeDisclosureColumns = true },
            },
        };
        return IsKeptAsync(world, Tried, CatalogSweep.Some(CatalogStatements.Telling, 10, from));
    }

    [Fact]
    public Task The_rule_holds_over_PostgreSQL()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        return IsKeptAsync(
            new CatalogWorld { Postgres = postgres.Fixture },
            Tried,
            CatalogSweep.Some(CatalogStatements.Telling, 10));
    }

    /// <summary>
    /// A statement prepared before another catalog's table grows from three rows to thousands, run after
    /// it does, and prepared again for what the table then is.
    /// </summary>
    [Fact]
    public async Task A_catalog_that_grows_changes_nothing_another_is_asked()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = MembersInMemory(indexed: false);
        var world = new CatalogWorld();
        await using var running = await (world with { Db = world.Db with { Instead = () => source } }).StartAsync(sidecar.CreatePlanner());
        var held = new List<(CatalogStatement Statement, EntitledQuery Prepared, string Asked)>();
        foreach (var statement in CatalogSweep.Some(CatalogStatements.Telling, 8))
        {
            var answer = await running.AskAsync(statement.Sql, statement.Parameters);
            Assert.True(answer.Refused is null, $"{statement.Sql}\n  {answer.Refused}");
            held.Add((statement, answer.Prepared!, answer.Asked["other"]));
        }

        await running.Engine.RefreshAsync(
            plan => plan.Replace(source, "members", [.. Enumerable.Range(0, 5000).Select(i => new Member(i, "acme", "n", i, i))]),
            TestContext.Current.CancellationToken);
        foreach (var (statement, prepared, asked) in held)
        {
            foreach (var answer in new[]
            {
                await running.AskAsync(prepared, statement.Parameters),
                await running.AskAsync(statement.Sql, statement.Parameters),
            })
            {
                Assert.True(answer.Refused is null, $"{statement.Sql}\n  {answer.Refused}");
                Assert.Equal(asked, answer.Asked["other"]);
            }
        }
    }

    /// <summary>
    /// The statement is planned again as a whole, so one catalog's growth is when another gets a new query,
    /// and never what that is. Here <c>east</c>, which has two databases, gains two rows of the three it had:
    /// too few to plan again for, and enough for its own numbers to give another query, which sends no list
    /// of keys from one of them to the other. When <c>west</c> then grows sixteenfold, <c>east</c> is asked
    /// what it is asked where <c>west</c> never grew.
    /// </summary>
    [Theory]
    [InlineData("prepared again")]
    [InlineData("planned again in its place")]
    public async Task A_statement_planned_again_for_one_catalog_asks_another_what_its_own_numbers_give(string how)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        const string Sql = "SELECT n.city, l.label, f.city FROM own.links l JOIN db.near n ON n.name = l.company JOIN other.firms f ON f.name = l.company";
        const string Two = "INSERT INTO links VALUES ('zeta','q'),('eta','r')";
        string[] rows = ["Bern|y|Bern", "Rome|red|Rome"];
        var world = new CatalogWorld
        {
            Together = true,
            OfTheStatement = new() { BroadcastMaxRows = 4, Pairs = [new() { Preferred = JoinStrategy.Broadcast }] },
        };
        await using var running = await world.StartAsync(sidecar.CreatePlanner());
        await using var expected = await (world with { Own = After(world.Own, Two) }).StartAsync(sidecar.CreatePlanner());
        var first = await running.AskAsync(Sql);
        var alone = await expected.AskAsync(Sql);
        Assert.Equal(rows, first.Rows);
        Assert.Equal(rows, alone.Rows);
        Assert.Contains("WHERE \"name\" IN (VALUES", first.Asked["db"]);
        Assert.DoesNotContain("WHERE", alone.Asked["db"]);

        var prepared = first.Prepared!;
        await GrowsAsync("own", Two);
        Assert.False(prepared.Query.IsStale);
        await PlannedAsync();
        Assert.Contains("WHERE \"name\" IN (VALUES", (await running.AskAsync(prepared)).Asked["db"]);

        await GrowsAsync("other", $"INSERT INTO firms {CatalogWorld.Many.Replace("4000", "60000", StringComparison.Ordinal)} SELECT 'g' || i, 'x', 'G' || i, i FROM n");
        Assert.True(prepared.Query.IsStale);
        await PlannedAsync();
        var again = how == "prepared again" ? await running.AskAsync(Sql) : await running.AskAsync(prepared);

        Assert.Equal(rows, again.Rows);
        Assert.Equal(alone.Asked["db"], again.Asked["db"]);
        Assert.Equal(alone.Asked["own"], again.Asked["own"]);
        Assert.Equal(first.Asked["other"], again.Asked["other"]);

        async Task GrowsAsync(string database, string script)
        {
            await running.ChangeAsync(database, script);
            await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source(database)), TestContext.Current.CancellationToken);
        }

        Task PlannedAsync() =>
            how == "prepared again" ? Task.CompletedTask : running.Engine.PlanAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The same databases in one catalog, as an engine is made today: the comparison above fails.</summary>
    [Fact]
    public async Task In_one_catalog_the_same_comparison_catches_what_crosses()
    {
        var (told, _, compared, refused) = await CompareAsync(
            new CatalogWorld { Apart = false }, Variations, CatalogStatements.All, nth: 12);

        var by = told.GroupBy(t => t.Sql).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(t => t.Variation).Distinct().Order()));
        TestContext.Current.TestOutputHelper?.WriteLine($"{told.Count} of {compared} told, over {by.Count} statements; {refused.Count} refused\n" + string.Join('\n', refused));
        foreach (var statement in CatalogStatements.All)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{(by.TryGetValue(statement.Sql, out var names) ? names : "-- nothing --")}\n    {statement.Sql}");
        }

        var silent = CatalogStatements.All.Select(s => s.Sql).Where(sql => !by.ContainsKey(sql)).ToHashSet();
        Assert.Superset(CatalogStatements.NeverCrossing, silent);
        if (CatalogSweep.Whole)
        {
            Assert.Subset(CatalogStatements.NeverCrossing, silent);
        }
        else
        {
            // Not every variation that would tell is tried on every statement.
            Assert.True(by.Count > CatalogStatements.All.Length / 2, $"only {by.Count}");
        }
    }
}
