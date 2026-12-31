using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Execution.Maintenance;
using Chalk.Incremental;
using Chalk.Sources;
using Chalk.Sources.Poco;
using static Chalk.Integration.Tests.CatalogViews;
using JoinStrategy = Chalk.Catalog.JoinStrategy;

namespace Chalk.Integration.Tests;

/// <summary>
/// A view kept up to date over two or three catalogs, each a database: at every step it has the rows its
/// statement gives, and asks each catalog what a view that is computed again asks it, and no more. What a
/// catalog is asked for the view depends on the statement and on refreshes, and on nothing in another.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class MaintainedCatalogViewTests(SharedSidecar sidecar)
{
    /// <summary>Each gives a number that tells its rows apart, and two short values.</summary>
    private static readonly string[] Statements =
    [
        "SELECT m.id AS k, m.note AS v, f.city AS w FROM db.members m JOIN other.firms f ON f.name = m.company",
        "SELECT m.id AS k, f.city AS v, f.code AS w FROM db.members m LEFT JOIN other.firms f ON f.name = m.company AND f.rank < 3",
        "SELECT t.id AS k, t.label AS v, f.city AS w FROM other.firms f RIGHT JOIN db.teams t ON f.name = t.company AND f.rank <> 2",
        "SELECT v.id AS k, v.firm AS v, v.fee AS w FROM other.visits v WHERE EXISTS (SELECT 1 FROM db.staff s WHERE s.company = v.firm)",
        "SELECT f.rank * 10 + CHAR_LENGTH(f.name) AS k, f.name AS v, f.code AS w FROM other.firms f WHERE f.rank < 9 AND NOT EXISTS (SELECT 1 FROM db.staff s WHERE s.company = f.name)",
        "SELECT t.id AS k, t.company AS v, 0 AS w FROM db.teams t WHERE t.company NOT IN (SELECT v.firm FROM other.visits v WHERE v.firm IS NOT NULL AND v.fee > 60)",
        "SELECT v.member AS k, COUNT(*) AS v, SUM(v.fee) AS w FROM other.visits v JOIN db.teams t ON t.company = v.firm GROUP BY v.member",
        "SELECT t.id AS k, COUNT(v.id) AS v, MAX(v.fee) AS w FROM db.teams t LEFT JOIN other.visits v ON v.firm = t.company GROUP BY t.id",
        "SELECT m.id AS k, m.company AS v, 0 AS w FROM db.members m UNION ALL SELECT v.id + 100, v.firm, v.fee FROM other.visits v",
        "SELECT m.id AS k, v.fee AS v, l.label AS w FROM db.members m JOIN own.links l ON l.company = m.company JOIN other.visits v ON v.member = m.id",
        "SELECT t.id AS k, (SELECT COUNT(*) FROM other.visits v WHERE v.firm = t.company) AS v, (SELECT MAX(f.city) FROM other.firms f WHERE f.name = t.company) AS w FROM db.teams t",
        "SELECT s.id AS k, ROW_NUMBER() OVER (PARTITION BY f.city ORDER BY s.id) AS v, f.city AS w FROM db.staff s JOIN other.firms f ON f.name = s.company",
        "SELECT v.id AS k, v.firm AS v, v.fee AS w FROM other.visits v WHERE v.firm IN (SELECT company FROM db.teams) ORDER BY v.fee DESC, v.id LIMIT 3",
        "WITH t AS (SELECT id, company, label FROM db.teams) SELECT a.id * 100 + b.id AS k, b.label AS v, f.city AS w FROM t a JOIN t b ON a.id <= b.id JOIN other.firms f ON f.name = b.company",
        "SELECT t.id AS k, t.label AS v, (SELECT MIN(fee) FROM other.visits) AS w FROM db.teams t WHERE t.id < (SELECT COUNT(*) FROM other.firms)",

        // The closest visit to a member of the firm, under each comparison: a visit's number is its key.
        $"SELECT m.id AS k, v.id AS v, v.fee AS w FROM {Members} ASOF JOIN other.visits v MATCH_CONDITION v.id <= m.at ON v.firm = m.company",
        $"SELECT m.id AS k, v.id AS v, v.fee AS w FROM {Members} LEFT ASOF JOIN other.visits v MATCH_CONDITION v.id < m.at ON v.firm = m.company",
        $"SELECT m.id AS k, v.id AS v, v.fee AS w FROM {Members} LEFT ASOF JOIN other.visits v MATCH_CONDITION v.id >= m.at ON v.firm = m.company",
        $"SELECT m.id AS k, v.id AS v, v.fee AS w FROM {Members} ASOF JOIN other.visits v MATCH_CONDITION v.id > m.at ON v.firm = m.company",

        // Under the right side's own policy: rows the caller never sees, and a column shown by its first letter.
        "SELECT v.id AS k, s.id AS v, s.label AS w FROM other.visits v LEFT ASOF JOIN db.staff s MATCH_CONDITION s.id <= v.id ON s.company = v.firm",
        "SELECT v.id AS k, m.id AS v, m.note AS w FROM other.visits v ASOF JOIN db.members m MATCH_CONDITION m.id < v.id ON m.company = v.firm",

        // To groups, to a join, to one key's rows alone, by a wider number than the key is, and twice over.
        "SELECT t.id AS k, g.member AS v, g.fee AS w FROM db.teams t LEFT ASOF JOIN (SELECT firm, member, SUM(fee) AS fee FROM other.visits GROUP BY firm, member) g MATCH_CONDITION g.member <= t.id ON g.firm = t.company",
        $"SELECT m.id AS k, j.id AS v, j.city AS w FROM {Members} LEFT ASOF JOIN (SELECT v.id, v.firm, f.city FROM other.visits v JOIN other.firms f ON f.name = v.firm) j MATCH_CONDITION j.id <= m.at ON j.firm = m.company",
        "SELECT v.id AS k, s.id AS v, s.label AS w FROM other.visits v LEFT ASOF JOIN db.staff s MATCH_CONDITION s.id <= v.member ON s.company = 'acme'",
        "SELECT s.id AS k, v.id AS v, v.fee AS w FROM (SELECT id, company, CAST(id AS BIGINT) * 3 AS at FROM db.staff) s LEFT ASOF JOIN other.visits v MATCH_CONDITION v.id <= s.at ON v.firm = s.company",
        "SELECT t.id AS k, v.fee AS v, m.id AS w FROM db.teams t LEFT ASOF JOIN other.visits v MATCH_CONDITION v.id >= t.id ON v.firm = t.company LEFT ASOF JOIN db.members m MATCH_CONDITION m.id <= t.id ON m.company = t.company",
    ];

    /// <summary>The members, each with a number further along the visits' than its own.</summary>
    private const string Members = "(SELECT id, company, id * 3 AS at FROM db.members) m";

    /// <summary>Statements of which one catalog's part decides that nothing of another's is needed.</summary>
    private static readonly string[] Settled =
    [
        "SELECT f.rank AS k, f.name AS v, 0 AS w FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL",
        "SELECT f.rank AS k, f.name AS v, 0 AS w FROM other.firms f WHERE f.rank IN (SELECT t.id FROM db.teams t WHERE t.company IS NULL)",
        "SELECT m.id AS k, m.note AS v, f.city AS w FROM db.members m JOIN other.firms f ON f.name = m.company WHERE m.company IS NULL",
        "SELECT f.rank * 10 + CHAR_LENGTH(f.name) AS k, f.name AS v, 0 AS w FROM other.firms f WHERE f.rank < 3 AND NOT EXISTS (SELECT 1 FROM db.staff s WHERE s.company IS NULL)",
    ];

    public static TheoryData<PushdownLevel, int> Each
    {
        get
        {
            var data = new TheoryData<PushdownLevel, int>();
            for (var at = 0; at < Statements.Length; at++)
            {
                data.Add(PushdownLevel.Full, at);
                data.Add(PushdownLevel.None, at);
            }

            return data;
        }
    }

    /// <summary>The three databases with few rows, a statement of which joins them here.</summary>
    private static CatalogWorld World(PushdownLevel pushdown)
    {
        var world = new CatalogWorld
        {
            Pushdown = pushdown,
            OfTheStatement = new()
            {
                LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                Pairs = [new() { Allowed = [JoinStrategy.Local], Preferred = JoinStrategy.Local }],
            },
        };
        return world with { Db = Few(world.Db), Other = Few(world.Other) };

        static WorldDatabase Few(WorldDatabase database) =>
            database with { Script = database.Script.Replace("i < 4000", "i < 12", StringComparison.Ordinal) };
    }

    /// <summary>
    /// Thirty steps, each a change to one of the databases, or to more of them, that a refresh names now or
    /// later. After each the view has the rows of one that is computed again, and the statement's own once
    /// every change has been named, and has asked each database what the other view asked it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Each))]
    public async Task Whatever_changes_the_view_has_its_statements_rows(PushdownLevel pushdown, int statement)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await World(pushdown).StartAsync(sidecar.CreatePlanner());
        var prepared = await running.PrepareAsync(Statements[statement]);
        await using var kept = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
        await using var computed = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Recompute), Ct);
        Assert.Equal((await running.AskAsync(prepared)).Rows.Order(StringComparer.Ordinal), Held(kept).Order(StringComparer.Ordinal));

        var random = new Random(statement);
        var unnamed = new HashSet<string>();
        var moved = 0;
        for (var step = 0; step < 30; step++)
        {
            var before = Held(kept);
            for (var changes = random.Next(1, 4); changes > 0; changes--)
            {
                var (database, script) = Change(random);
                await running.ChangeAsync(database, script);
                unnamed.Add(database);
            }

            var named = unnamed.Where(_ => random.Next(3) > 0).ToArray();
            await running.Engine.RefreshAsync(
                r =>
                {
                    r.Version(step + 100);
                    foreach (var database in named)
                    {
                        r.Refresh(RefreshTarget.Source(database));
                    }
                },
                Ct);
            unnamed.ExceptWith(named);

            running.Asked();
            await kept.UpdateAsync(Ct);
            var asked = running.Asked();
            await computed.UpdateAsync(Ct);
            Assert.Equal(running.Asked().Select(Sorted), asked.Select(Sorted));
            Assert.All(asked.Where(a => a.Value.Length > 0), a => Assert.Contains(a.Key, named));

            var held = Held(kept);
            Assert.Equal(Held(computed), held);
            if (unnamed.Count == 0)
            {
                Assert.Equal((await running.AskAsync(prepared)).Rows.Order(StringComparer.Ordinal), held.Order(StringComparer.Ordinal));
            }

            moved += held.SequenceEqual(before) ? 0 : 1;
        }

        // The steps are of use only where they move the rows.
        Assert.InRange(moved, 3, 30);

        // Two reads of one database may be made in either order.
        static string Sorted(KeyValuePair<string, string> asked) =>
            asked.Key + ":" + string.Join('\n', asked.Value.Split('\n').Order(StringComparer.Ordinal));
    }

    private static (string Database, string Script) Change(Random random)
    {
        string[] names = ["'acme'", "'apex'", "'rival'", "'f1'"];
        string[] cities = ["'Rome'", "'Bern'", "'x'", "'Oslo'", "NULL"];
        var name = names[random.Next(names.Length)];
        var id = random.Next(1, 7);
        return random.Next(9) switch
        {
            0 => ("db", $"UPDATE members SET company = {name}, note = 'n{random.Next(9)}' WHERE id = {id}"),
            1 => ("db", $"INSERT OR REPLACE INTO members VALUES ({id}, {name}, 'z{id}', {id}, {id})"),
            2 => ("db", $"DELETE FROM members WHERE id = {id}; DELETE FROM staff WHERE id = {id}"),
            3 => ("db", $"INSERT OR REPLACE INTO teams VALUES ({id}, {name}, 'l{random.Next(9)}'); INSERT OR REPLACE INTO staff VALUES ({id}, {name}, 's')"),
            4 => ("db", $"DELETE FROM teams WHERE id = {id}"),
            5 => ("other", $"UPDATE firms SET city = {cities[random.Next(cities.Length)]}, code = 'c{random.Next(9)}' WHERE name = {name}"),
            6 => ("other", $"INSERT OR REPLACE INTO visits VALUES ({random.Next(1, 20)}, {id}, {name}, {random.Next(9) * 10})"),
            7 => ("other", $"DELETE FROM visits WHERE member = {id}"),
            _ => ("own", $"UPDATE links SET label = 'k{random.Next(9)}' WHERE company = {name}"),
        };
    }

    /// <summary>
    /// The view is made, updated after refreshes of one catalog and the other, and moved to a new plan, over
    /// databases that differ in one catalog alone. What every other catalog is asked, at each of those, is
    /// the same to the character.
    /// </summary>
    [Fact]
    public async Task No_catalog_is_asked_otherwise_because_of_another()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var world = World(PushdownLevel.Full);
        var compared = 0;
        var before = new Dictionary<string, List<IReadOnlyDictionary<string, string>>>();
        await using (var running = await world.StartAsync(sidecar.CreatePlanner()))
        {
            foreach (var sql in Statements.Concat(Settled))
            {
                (before[sql], var refused) = await LivedAsync(running, sql);
                Assert.True(refused is null, $"{sql}\n  {refused}");
            }
        }

        await Parallel.ForEachAsync(
            CatalogsAskedApartTests.Variations.Select((variation, at) => (variation, at)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = Ct },
            async (one, _) =>
            {
                await using var running = await one.variation.Change(world).StartAsync(sidecar.CreatePlanner());
                foreach (var sql in CatalogSweep.Some(Statements, 5, one.at).Concat(Settled))
                {
                    // One that is refused, or whose rows are no longer told apart, is compared as far as it got.
                    foreach (var ((then, now), step) in before[sql].Zip((await LivedAsync(running, sql)).Asked).Select((pair, step) => (pair, step)))
                    {
                        foreach (var (database, queries) in then.Where(a => world.CatalogOf(a.Key) != world.CatalogOf(one.variation.Of)))
                        {
                            Assert.True(
                                queries == now[database],
                                $"{sql}\n  '{one.variation.Name}' changed what {database} is asked at step {step}\n    from {queries}\n    to   {now[database]}");
                            Interlocked.Increment(ref compared);
                        }
                    }
                }
            });
        Assert.InRange(compared, 500, int.MaxValue);
    }

    /// <summary>What each database is asked at each step of a view's life, to its end or to the step that fails.</summary>
    private static async Task<(List<IReadOnlyDictionary<string, string>> Asked, Exception? Refused)> LivedAsync(RunningWorld running, string sql)
    {
        var asked = new List<IReadOnlyDictionary<string, string>>();
        running.Asked();
        StandingView<int, Pair>? view = null;
        try
        {
            var prepared = await running.PrepareAsync(sql);
            view = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
            asked.Add(running.Asked());
            foreach (var named in new string[][] { ["db"], ["other"], [], ["db", "other", "own"] })
            {
                await running.Engine.RefreshAsync(
                    r =>
                    {
                        r.Version(running.Engine.Version + 1);
                        foreach (var database in named)
                        {
                            r.Refresh(RefreshTarget.Source(database));
                        }
                    },
                    Ct);
                running.Asked();
                await view.UpdateAsync(Ct);
                asked.Add(running.Asked());
            }

            await running.Engine.PlanAsync(Ct);
            await view.UpdateAsync(Ct);
            asked.Add(running.Asked());
        }
        catch (ChalkException refused)
        {
            return (asked, refused);
        }
        finally
        {
            if (view is not null)
            {
                await view.DisposeAsync();
            }
        }

        return (asked, null);
    }

    /// <summary>
    /// A statement whose rows are settled before any catalog is read still asks each, however the view is
    /// kept: that it had no need to would say what the statement came to.
    /// </summary>
    [Theory]
    [InlineData("SELECT m.id AS k, m.note AS v, f.city AS w FROM db.members m JOIN other.firms f ON f.name = m.company WHERE 1 = 0")]
    [InlineData("SELECT m.id AS k, m.note AS v, f.city AS w FROM db.members m JOIN other.firms f ON f.name = m.company ORDER BY m.id LIMIT 0")]
    [InlineData("SELECT m.id AS k, m.note AS v, 0 AS w FROM db.members m LEFT JOIN other.firms f ON f.name = m.company")]
    [InlineData("SELECT m.id AS k, m.note AS v, 0 AS w FROM db.members m WHERE m.id < 0 AND EXISTS (SELECT 1 FROM other.firms f)")]
    [InlineData("SELECT m.id AS k, m.note AS v, 0 AS w FROM db.members m LEFT ASOF JOIN other.visits v MATCH_CONDITION v.id <= m.id ON v.firm = m.company")]
    public async Task What_a_view_needs_none_of_is_asked_as_when_it_is_computed(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await World(PushdownLevel.Full).StartAsync(sidecar.CreatePlanner());
        var prepared = await running.PrepareAsync(sql);
        var asked = new List<IReadOnlyDictionary<string, string>>();
        foreach (var maintenance in new[] { ViewMaintenance.Recompute, ViewMaintenance.Incremental })
        {
            running.Asked();
            await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(maintenance), Ct);
            asked.Add(running.Asked());
        }

        Assert.Equal(asked[0], asked[1]);
    }

    private sealed record Item(int Id, int Of, string Name);

    /// <summary>
    /// The same over two catalogs whose tables are in the process, and say themselves what changed: rows
    /// appended, taken out and put in others' place, in one catalog or in both at once.
    /// </summary>
    [Theory]
    [InlineData("SELECT a.id AS k, a.name AS v, b.name AS w FROM a.items a JOIN b.items b ON b.id = a.of")]
    [InlineData("SELECT a.id AS k, a.name AS v, b.name AS w FROM a.items a LEFT JOIN b.items b ON b.id = a.of AND b.of > 2")]
    [InlineData("SELECT b.id AS k, COUNT(a.id) AS v, MIN(a.name) AS w FROM b.items b LEFT JOIN a.items a ON a.of = b.id GROUP BY b.id")]
    [InlineData("SELECT a.id AS k, a.name AS v, 0 AS w FROM a.items a WHERE a.of NOT IN (SELECT b.of FROM b.items b) UNION ALL SELECT b.id + 100, b.name, 1 FROM b.items b")]
    [InlineData("SELECT a.id AS k, a.name AS v, a.of AS w FROM a.items a WHERE EXISTS (SELECT 1 FROM b.items b WHERE b.of = a.id) ORDER BY a.of, a.id LIMIT 3")]
    [InlineData("SELECT a.id AS k, b.id AS v, b.name AS w FROM a.items a LEFT ASOF JOIN b.items b MATCH_CONDITION b.id <= a.of ON TRUE")]
    [InlineData("SELECT a.id AS k, b.id AS v, b.name AS w FROM a.items a ASOF JOIN b.items b MATCH_CONDITION b.id > a.id ON b.of = a.of")]
    public async Task Tables_in_the_process_are_followed_in_each_catalog(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var random = new Random(7);
        var rows = new Dictionary<string, List<Item>> { ["a"] = Some(), ["b"] = Some() };
        var sources = rows.ToDictionary(r => r.Key, r => InMemory(r.Key, r.Value));
        await using var engine = await ChalkEngine.CreateAsync(
            new() { Catalogs = [new("east", [sources["a"]]), new("west", [sources["b"]])], Planner = sidecar.CreatePlanner() }, Ct);
        await using var kept = await engine.MaterializeAsync(sql, Options(ViewMaintenance.Incremental), Ct);
        var moved = 0;
        for (var step = 0; step < 40; step++)
        {
            var before = Held(kept);
            string[] changed = random.Next(3) switch { 0 => ["a"], 1 => ["b"], _ => ["a", "b"] };
            await engine.RefreshAsync(
                r =>
                {
                    foreach (var name in changed)
                    {
                        var held = rows[name];
                        if (random.Next(2) == 0)
                        {
                            var added = One(held.Max(i => i.Id) + 1);
                            held.Add(added);
                            r.Append(sources[name], "items", [added]);
                            continue;
                        }

                        held.RemoveAt(random.Next(held.Count));
                        var at = random.Next(held.Count);
                        held[at] = One(held[at].Id);
                        r.Replace(sources[name], "items", [.. held]);
                    }
                },
                Ct);
            await kept.UpdateAsync(Ct);
            await using var fresh = await engine.MaterializeAsync(sql, Options(ViewMaintenance.Recompute), Ct);
            Assert.Equal(Held(fresh), Held(kept));
            moved += Held(kept).SequenceEqual(before) ? 0 : 1;
        }

        Assert.InRange(moved, 10, 40);

        Item One(int id) => new(id, random.Next(1, 12), $"n{random.Next(99)}");

        List<Item> Some() => [.. Enumerable.Range(1, 10).Select(One)];
    }

    /// <summary>
    /// Within a catalog, a view finds the rows of a table under a policy that match a change by seeking
    /// them in the table's index. Across two it does not: the one would be sought for the other's values.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task No_catalogs_index_is_sought_for_anothers_rows(bool apart, int sought)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        PocoSource[] sources =
        [
            InMemory("a", [new(1, 1, "x"), new(2, 2, "y")], new() { RowPredicate = "of < 9" }),
            InMemory("b", [new(1, 1, "p")], new() { RowPredicate = "of < 9" }),
        ];
        await using var engine = await ChalkEngine.CreateAsync(
            new()
            {
                Catalogs = apart ? [new("east", [sources[0]]), new("west", [sources[1]])] : [new("all", sources)],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
        var prepared = await engine.WithEntitlements().PrepareAsync(
            "SELECT a.id AS k, a.name AS v, b.name AS w FROM a.items a JOIN b.items b ON b.of = a.id", CatalogWorld.CallerOf(["acme"], ["Rome"]), ct: Ct);

        await using (var maintained = await prepared.Query.MaintainAsync([], -1, [0], Ct))
        {
            Assert.Equal(sought, maintained.States.OfType<JoinSeekState>().Count());
        }

        await using var view = await engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
        Assert.Equal(["1|x|p"], Held(view));
        await engine.RefreshAsync(r => r.Append(sources[1], "items", [new Item(2, 2, "q")]), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(["1|x|p", "2|y|q"], Held(view));
    }

    private static PocoSource InMemory(string id, IReadOnlyList<Item> rows, TableEntitlementDescriptor? policy = null) =>
        new PocoSourceBuilder(id, id).NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(
                "items",
                [.. rows],
                t =>
                {
                    t.UniqueKey(i => i.Id).Index(i => i.Id).Index(i => i.Of);
                    if (policy is not null)
                    {
                        t.Entitlement(policy);
                    }
                })
            .Build();

    /// <summary>What can't be kept up to date is refused by name when the view is made, as over one catalog.</summary>
    [Theory]
    [InlineData(
        "SELECT m.id AS k, v.fee AS v, 0 AS w FROM db.members m ASOF JOIN other.visits v MATCH_CONDITION v.fee <= m.id ON v.firm = m.company",
        ViewPlanSwap.AtNextUpdate,
        "Declare a unique key within 'firm' and 'fee' on the table it reads")]
    [InlineData(
        "SELECT m.id AS k, f.city AS v, 0 AS w FROM db.members m FULL JOIN other.firms f ON f.name = m.company WHERE m.id IS NOT NULL OR f.rank < 0",
        ViewPlanSwap.AtNextUpdate,
        "a FULL join is not maintained")]
    [InlineData(
        "SELECT m.id AS k, f.city AS v, 0 AS w FROM db.members m JOIN other.firms f ON f.name = m.company",
        ViewPlanSwap.LowJitter,
        "Leave PlanSwap at AtNextUpdate")]
    public async Task What_cannot_be_kept_is_refused_by_name(string sql, ViewPlanSwap swap, string because)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await World(PushdownLevel.Full).StartAsync(sidecar.CreatePlanner());
        var prepared = await running.PrepareAsync(sql);
        running.Asked();

        var refused = await Assert.ThrowsAsync<StandingViewException>(
            async () => await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental, swap), Ct));

        Assert.Equal(ChalkErrorCodes.UnsupportedInView, refused.Code);
        Assert.Contains(because, refused.Message);
        Assert.All(running.Asked(), asked => Assert.Empty(asked.Value));
    }
}
