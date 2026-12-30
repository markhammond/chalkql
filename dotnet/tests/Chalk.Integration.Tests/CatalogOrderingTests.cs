using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// Whether a statement over several catalogs is totally ordered. What one catalog's own rows leave open is
/// as open as it is where all the sources are in one catalog, and is said the same way.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogOrderingTests(SharedSidecar sidecar)
{
    private sealed record Team(int Id, string Company);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<RunningWorld> StartAsync(CatalogWorld world)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return world.StartAsync(sidecar.CreatePlanner());
    }

    /// <summary>Each leaves something open inside what <c>east</c> alone is asked for, and orders what comes of it.</summary>
    public static TheoryData<string, string> Open => new()
    {
        {
            "SELECT t.id, f.rank FROM (SELECT id, company FROM db.teams FETCH FIRST 2 ROWS ONLY) t "
            + "JOIN other.firms f ON f.name = t.company ORDER BY t.id",
            TotalOrderingReasons.UnorderedRowLimit
        },
        {
            "SELECT t.id, f.rank FROM (SELECT id, company FROM db.staff ORDER BY company FETCH FIRST 2 ROWS ONLY) t "
            + "JOIN other.firms f ON f.name = t.company ORDER BY t.id",
            TotalOrderingReasons.TiedRowLimit
        },
        {
            "SELECT t.id, t.n, f.rank FROM (SELECT id, company, ROW_NUMBER() OVER (PARTITION BY company ORDER BY label) AS n "
            + "FROM db.teams) t JOIN other.firms f ON f.name = t.company ORDER BY t.id",
            TotalOrderingReasons.TiedWindow
        },
        {
            "SELECT t.company, t.labels, f.rank FROM (SELECT company, LISTAGG(label, ',') AS labels FROM db.staff GROUP BY company) t "
            + "JOIN other.firms f ON f.name = t.company ORDER BY t.company",
            TotalOrderingReasons.UnorderedAggregate
        },
    };

    [Theory]
    [MemberData(nameof(Open))]
    public async Task What_one_catalogs_rows_leave_open_is_reported_as_it_is_in_one_catalog(string sql, string kind)
    {
        var world = new CatalogWorld { TotalOrdering = TotalOrderingPolicy.Report };
        await using var one = await StartAsync(world with { Apart = false });
        await using var apart = await StartAsync(world);

        var expected = (await one.PrepareAsync(sql)).Query.TotalOrdering!;
        var found = (await apart.PrepareAsync(sql)).Query.TotalOrdering!;

        Assert.Equal(kind, Assert.Single(expected.Reasons).Kind);
        Assert.False(found.Rows);
        Assert.Equal(expected.Rows, found.Rows);
        Assert.Equal(expected.IsTotal, found.IsTotal);
        Assert.Equal(expected.Reasons.Select(Text), found.Reasons.Select(Text));

        static string Text(TotalOrderingReason reason) =>
            $"{reason.Kind} at {reason.Operator} over {string.Join(", ", reason.Columns)}";
    }

    [Theory]
    [MemberData(nameof(Open))]
    public async Task It_is_refused_where_total_ordering_is_required_and_nobody_is_asked(string sql, string kind)
    {
        await using var apart = await StartAsync(new CatalogWorld { TotalOrdering = TotalOrderingPolicy.Require });

        var answer = await apart.AskAsync(sql);

        var refused = Assert.IsAssignableFrom<ChalkException>(answer.Refused);
        Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, refused.Code);
        Assert.Contains(kind, refused.Message, StringComparison.Ordinal);
        Assert.All(answer.Asked, asked => Assert.Empty(asked.Value));
    }

    /// <summary>Through ADO.NET the level is the data source's, and its command is refused the same.</summary>
    [Fact]
    public async Task A_command_over_several_catalogs_is_refused_too()
    {
        await using var world = await StartAsync(new CatalogWorld());
        await using var source = world.Engine.WithEntitlements().AsDataSource(new ChalkDataSourceOptions
        {
            Prepare = new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require },
        });
        await using var connection = source.OpenConnection();
        connection.Context = new CatalogWorld().Caller;
        await using var command = new ChalkCommand(
            "SELECT l.label, f.fee FROM (SELECT company, label FROM own.links FETCH FIRST 2 ROWS ONLY) l "
            + "JOIN other.visits f ON f.firm = l.company ORDER BY f.id",
            connection);

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => command.PrepareAsync(Ct));

        Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, refused.Code);
    }

    /// <summary>
    /// The unique keys of each catalog's rows are known to the rest of the statement, so an order they
    /// decide is total.
    /// </summary>
    [Fact]
    public async Task An_order_that_each_catalogs_keys_decide_is_total()
    {
        await using var apart = await StartAsync(new CatalogWorld { TotalOrdering = TotalOrderingPolicy.Require });

        var answer = await apart.AskAsync(
            "SELECT t.id, f.rank FROM db.teams t JOIN other.firms f ON f.name = t.company ORDER BY t.id FETCH FIRST 1 ROW ONLY");

        Assert.Null(answer.Refused);
        Assert.Equal(["2|1"], answer.Rows);
        Assert.True(answer.Prepared!.Query.TotalOrdering!.IsTotal);
    }

    /// <summary>
    /// A table that declares its order decides an open first row by it, as if the statement had said so,
    /// whichever catalog it is in.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_declared_order_settles_an_open_row_limit_in_its_own_catalog(bool apart)
    {
        var world = new CatalogWorld { Apart = apart, TotalOrdering = TotalOrderingPolicy.Require };
        await using var running = await StartAsync(world with { Db = world.Db with { Instead = Teams } });

        var answer = await running.AskAsync(
            "SELECT t.id, f.rank FROM (SELECT id, company FROM db.teams WHERE id > 1 FETCH FIRST 1 ROW ONLY) t "
            + "JOIN other.firms f ON f.name = t.company ORDER BY t.id");

        Assert.Null(answer.Refused);
        Assert.Equal(["2|1"], answer.Rows);
        Assert.Contains(
            PlanWalker.Rels(answer.Prepared!.Query.Plan), rel => rel.TopN is not null || rel.Fetch is { Order.Count: > 0 });

        static ISourceRuntime Teams() =>
            new PocoSourceBuilder("db", "db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("teams", (Team[])[new(1, "rival"), new(2, "acme"), new(3, "apex")], t => t.UniqueKey(p => p.Id).OrderedBy(p => p.Id))
                .Build();
    }
}
