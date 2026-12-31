using Chalk.Catalog;
using Chalk.Client;
using Chalk.Incremental;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using static Chalk.Integration.Tests.CatalogViews;
using JoinStrategy = Chalk.Catalog.JoinStrategy;

namespace Chalk.Integration.Tests;

/// <summary>
/// A standing view over two catalogs is a composite of both, computed again or kept up to date: it keeps
/// what it read of each, and asks a catalog again only once a refresh has named one of that catalog's
/// tables.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogViewTests(SharedSidecar sidecar)
{
    /// <summary><c>note</c> is shown whole to acme and by its first letter to the rest, in <c>east</c>; <c>code</c> by its first letter, in <c>west</c>.</summary>
    private const string Masked =
        "SELECT m.id AS k, m.note AS v, f.code AS w FROM db.members m JOIN other.firms f ON f.name = m.company";

    /// <summary>Over a table of 4,003 rows in <c>east</c> and one of 400 in <c>west</c>.</summary>
    private const string Large =
        "SELECT v.id AS k, n.city AS v, v.fee AS w FROM db.near n JOIN other.visits v ON v.firm = n.name WHERE v.id < 4";

    public static TheoryData<bool, PushdownLevel, ViewMaintenance> Ways => new()
    {
        { false, PushdownLevel.Full, ViewMaintenance.Recompute },
        { false, PushdownLevel.None, ViewMaintenance.Recompute },
        { true, PushdownLevel.None, ViewMaintenance.Recompute },
        { false, PushdownLevel.Full, ViewMaintenance.Incremental },
        { false, PushdownLevel.None, ViewMaintenance.Incremental },
    };

    private Task<RunningWorld> StartAsync(bool reference, PushdownLevel pushdown)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var world = new CatalogWorld
        {
            Reference = reference,
            Pushdown = pushdown,
            OfTheStatement = new()
            {
                LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                Pairs = [new() { Allowed = [JoinStrategy.Local], Preferred = JoinStrategy.Local }],
            },
        };
        return (world with
        {
            Other = world.Other with
            {
                Script = world.Other.Script.Replace("i < 4000", "i < 400", StringComparison.Ordinal)
                    + "UPDATE firms SET code = 'ZED' WHERE name = 'apex';",
            },
        }).StartAsync(sidecar.CreatePlanner());
    }

    /// <summary>The view gives the statement's rows, each column under its own catalog's policy, and again from what it kept.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_view_gives_its_statements_rows_under_both_policies(bool reference, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        await using var running = await StartAsync(reference, pushdown);
        string[] rows = ["2|m2|A", "3|A|Z", "4|n4|A"];
        var prepared = await running.PrepareAsync(Masked);
        Assert.Equal(rows, (await running.AskAsync(prepared)).Rows);

        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(maintenance), Ct);
        Assert.Equal(rows, Held(view));

        running.Asked();
        await running.Engine.RefreshAsync(r => r.Version(5), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(rows, Held(view));
        Assert.All(running.Asked(), asked => Assert.Empty(asked.Value));

        // Read again one at a time, and each still under its own.
        await running.ChangeAsync("db", "UPDATE members SET note = 'q' || note");
        Assert.Equal(["db"], await RefreshedAsync(running, view, "db"));
        Assert.Equal(["2|qm2|A", "3|q|Z", "4|qn4|A"], Held(view));
        await running.ChangeAsync("other", "UPDATE firms SET code = 'Q' || code WHERE name = 'acme'");
        Assert.Equal(["other"], await RefreshedAsync(running, view, "other"));
        Assert.Equal(["2|qm2|Q", "3|q|Z", "4|qn4|Q"], Held(view));
    }

    /// <summary>
    /// One catalog's table shrinks a hundredfold and the other's grows as much, and each refresh asks the
    /// one it names. Then the statement is planned again for what both have become, joins the two the other
    /// way round, and still each refresh asks one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_refresh_of_one_catalog_never_asks_the_other(bool reference, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        await using var running = await StartAsync(reference, pushdown);
        var prepared = await running.PrepareAsync(Large);
        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(maintenance), Ct);
        Assert.Equal(["1|Rome|10", "2|Rome|20", "3|Bern|30"], Held(view));
        running.Asked();
        var planned = prepared.Plan.PlanDigest;

        await running.ChangeAsync("db", "DELETE FROM near WHERE name LIKE 'f%' AND CAST(SUBSTR(name, 2) AS INTEGER) > 37; UPDATE near SET city = 'Pisa' WHERE name = 'acme'");
        Assert.Equal(["db"], await RefreshedAsync(running, view, "db"));
        Assert.Equal(["1|Pisa|10", "2|Pisa|20", "3|Bern|30"], Held(view));

        await running.ChangeAsync("other", $"INSERT INTO visits {CatalogWorld.Many.Replace("4000", "39600", StringComparison.Ordinal)} SELECT i + 400, i, 'acme', i FROM n; UPDATE visits SET fee = 11 WHERE id = 1");
        Assert.Equal(["other"], await RefreshedAsync(running, view, "other"));
        Assert.Equal(["1|Pisa|11", "2|Pisa|20", "3|Bern|30"], Held(view));

        // The view may have had it planned again already, behind an update.
        await running.Engine.PlanAsync(Ct);
        await view.UpdateAsync(Ct);
        Assert.False(prepared.Query.IsStale);
        Assert.NotEqual(planned, prepared.Plan.PlanDigest);
        Assert.All(running.Asked(), asked => Assert.Empty(asked.Value));

        await running.ChangeAsync("db", "UPDATE near SET city = 'Lodi' WHERE name = 'apex'");
        Assert.Equal(["db"], await RefreshedAsync(running, view, "db"));
        Assert.Equal(["1|Pisa|11", "2|Pisa|20", "3|Lodi|30"], Held(view));
        await running.ChangeAsync("other", "UPDATE visits SET fee = 33 WHERE id = 3");
        Assert.Equal(["other"], await RefreshedAsync(running, view, "other"));
        Assert.Equal(["1|Pisa|11", "2|Pisa|20", "3|Lodi|33"], Held(view));
        Assert.Equal((await running.AskAsync(prepared)).Rows, Held(view));
    }

    /// <summary>
    /// An update that reads one catalog and then can't reach the other leaves the view with the rows it had
    /// of both, never the new rows of one beside the old of the other. The next that reaches it has both.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task An_update_that_fails_after_one_catalog_keeps_the_rows_of_both(bool reference, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        await using var running = await StartAsync(reference, pushdown);
        var prepared = await running.PrepareAsync(Large);
        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(maintenance), Ct);
        string[] before = ["1|Rome|10", "2|Rome|20", "3|Bern|30"];
        Assert.Equal(before, Held(view));
        await running.ChangeAsync("db", "UPDATE near SET city = 'Pisa' WHERE name = 'acme'");
        await running.ChangeAsync("other", "UPDATE visits SET fee = 11 WHERE id = 1");
        await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source("db")).Refresh(RefreshTarget.Source("other")), Ct);

        running.Unreach("other");
        running.Asked();
        await Assert.ThrowsAnyAsync<Exception>(() => view.UpdateAsync(Ct).AsTask());
        Assert.NotEmpty(running.Asked()["db"]);
        Assert.Equal(before, Held(view));
        await Assert.ThrowsAnyAsync<Exception>(() => view.UpdateAsync(Ct).AsTask());
        Assert.Equal(before, Held(view));

        running.Reach("other");
        await view.UpdateAsync(Ct);
        Assert.Equal(["1|Pisa|11", "2|Pisa|20", "3|Bern|30"], Held(view));
        Assert.Equal((await running.AskAsync(prepared)).Rows, Held(view));
    }

    private sealed record Row(int Id, string Name);

    /// <summary>
    /// The same over two catalogs in the process, whose tables say what changed in them: a view kept up to
    /// date reads neither whole again. What is joined to what changed is found among the rows it keeps.
    /// </summary>
    [Theory]
    [InlineData(ViewMaintenance.Recompute)]
    [InlineData(ViewMaintenance.Incremental)]
    public async Task A_view_over_two_catalogs_in_the_process_follows_both(ViewMaintenance maintenance)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (east, west) = (Source("a"), Source("b"));
        await using var engine = await ChalkEngine.CreateAsync(
            new() { Catalogs = [new("east", [east]), new("west", [west])], Planner = sidecar.CreatePlanner() }, Ct);
        await using var view = await engine.MaterializeAsync(
            "SELECT a.id AS k, a.name AS v, b.name AS w FROM a.rows a JOIN b.rows b ON a.id = b.id", Options(maintenance), Ct);
        Assert.Equal(["1|x|x", "2|y|y"], Held(view));

        await engine.RefreshAsync(r => r.Replace(east, "rows", [new Row(2, "z"), new Row(3, "q")]), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(["2|z|y"], Held(view));
        await engine.RefreshAsync(r => r.Append(west, "rows", [new Row(3, "w")]), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(["2|z|y", "3|q|w"], Held(view));
        await engine.RefreshAsync(r => r.Replace(east, "rows", [new Row(3, "p")]).Replace(west, "rows", [new Row(3, "t"), new Row(1, "s")]), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(["3|p|t"], Held(view));

        static PocoSource Source(string id) =>
            new PocoSourceBuilder(id, id).NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("rows", new[] { new Row(1, "x"), new Row(2, "y") }, t => t.UniqueKey(r => r.Id)).Build();
    }

    /// <summary>
    /// A refresh that names a catalog which then can't be reached is that catalog's affair. The update that
    /// fails for it, and the one after it that computes the view from nothing where it is kept up to date,
    /// use what the view has of the other.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_catalog_that_fails_has_no_other_asked(bool reference, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        await using var running = await StartAsync(reference, pushdown);
        var prepared = await running.PrepareAsync(Large);
        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(maintenance), Ct);
        await running.ChangeAsync("other", "UPDATE visits SET fee = 11 WHERE id = 1");
        await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source("other")), Ct);
        running.Unreach("other");
        running.Asked();

        await Assert.ThrowsAnyAsync<Exception>(() => view.UpdateAsync(Ct).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => view.UpdateAsync(Ct).AsTask());
        Assert.Empty(running.Asked()["db"]);
        Assert.Equal(["1|Rome|10", "2|Rome|20", "3|Bern|30"], Held(view));

        running.Reach("other");
        await view.UpdateAsync(Ct);
        Assert.Equal(["1|Rome|11", "2|Rome|20", "3|Bern|30"], Held(view));
        var asked = running.Asked();
        Assert.Empty(asked["db"]);
        Assert.NotEmpty(asked["other"]);
    }

    /// <summary>
    /// An update whose rows the host's own code can't take leaves the view where it was, with what it read
    /// let go of. The next compares its rows with those the view's plan was last given, whichever they were.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task An_update_the_host_fails_leaves_the_next_one_right(bool reference, PushdownLevel pushdown, ViewMaintenance maintenance)
    {
        await using var running = await StartAsync(reference, pushdown);
        var prepared = await running.PrepareAsync(Large);
        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(maintenance), Ct);
        string[] before = ["1|Rome|10", "2|Rome|20", "3|Bern|30"];
        for (var round = 0; round < 3; round++)
        {
            await running.ChangeAsync("db", "UPDATE near SET city = 'far too long' WHERE name = 'acme'; UPDATE near SET city = 'Lodi' WHERE name = 'apex'");
            await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source("db")), Ct);
            await Assert.ThrowsAnyAsync<Exception>(() => view.UpdateAsync(Ct).AsTask());
            Assert.Equal(before, Held(view));

            await running.ChangeAsync("db", $"UPDATE near SET city = 'R{round}' WHERE name = 'acme'; UPDATE near SET city = 'B{round}' WHERE name = 'apex'");
            Assert.Equal(["db"], await RefreshedAsync(running, view, "db"));
            before = [$"1|R{round}|10", $"2|R{round}|20", $"3|B{round}|30"];
            Assert.Equal(before, Held(view));
        }
    }

    /// <summary>Has the engine read <paramref name="database"/> again and the view follow, and gives the databases that were asked.</summary>
    private static async Task<IEnumerable<string>> RefreshedAsync(RunningWorld running, StandingView<int, Pair> view, string database)
    {
        // A refresh counts a database's rows itself, which is no part of what the view asks.
        await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source(database)), Ct);
        running.Asked();
        await view.UpdateAsync(Ct);
        return running.Asked().Where(asked => asked.Value.Length > 0).Select(asked => asked.Key);
    }
}
