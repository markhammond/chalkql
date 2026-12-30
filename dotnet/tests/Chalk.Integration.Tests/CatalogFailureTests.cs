using Chalk.Sources;

namespace Chalk.Integration.Tests;

/// <summary>
/// A statement over several catalogs reads them one after another, in the order it names them, and ends
/// at the first that fails: the ones after it are not asked. What each of them was asked by then is what
/// it is asked when nothing fails.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogFailureTests(SharedSidecar sidecar)
{
    private const string Sql =
        "SELECT s.id, f.city, l.label FROM db.staff s JOIN other.firms f ON f.name = s.company JOIN own.links l ON l.company = f.name";

    private static readonly string[] Rows = ["2|Rome|red", "3|Rome|red", "4|Bern|y"];

    /// <summary>The databases in the order the statement names them, each in a catalog of its own.</summary>
    private static readonly (string Database, string Broken)[] InOrder =
    [
        ("db", "DROP TABLE staff"), ("other", "DROP TABLE firms"), ("own", "DROP TABLE links"),
    ];

    private Task<RunningWorld> StartAsync(CatalogWorld world)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return world.StartAsync(sidecar.CreatePlanner());
    }

    public static TheoryData<int, bool, bool> Failures
    {
        get
        {
            var data = new TheoryData<int, bool, bool>();
            foreach (var failing in Enumerable.Range(0, InOrder.Length))
            {
                foreach (var reference in new[] { false, true })
                {
                    data.Add(failing, reference, false);
                    data.Add(failing, reference, true);
                }
            }

            return data;
        }
    }

    /// <summary>A database that cannot be reached, or that refuses its query.</summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task No_catalog_after_the_one_that_fails_is_asked(int failing, bool reference, bool reached)
    {
        await using var running = await StartAsync(new CatalogWorld { Reference = reference });
        var whole = await running.AskAsync(Sql);
        Assert.Equal(Rows, whole.Rows);
        Assert.All(whole.Asked, asked => Assert.NotEmpty(asked.Value));

        var (database, broken) = InOrder[failing];
        if (reached)
        {
            await running.ChangeAsync(database, broken);
        }
        else
        {
            running.Unreach(database);
        }

        foreach (var answer in new[] { await running.AskAsync(whole.Prepared!), await running.AskAsync(Sql) })
        {
            Assert.Equal(database, Assert.IsAssignableFrom<SourceExecutionException>(answer.Refused).SourceId);
            Assert.Empty(answer.Rows);
            Assert.All(InOrder[..failing], before => Assert.Equal(whole.Asked[before.Database], answer.Asked[before.Database]));

            // Its own query, and after a policy's condition the whole table read in its place, as in one catalog.
            Assert.StartsWith(reached ? whole.Asked[database] : string.Empty, answer.Asked[database]);
            Assert.Equal(reached, answer.Asked[database].Length > 0);
            Assert.All(InOrder[(failing + 1)..], after => Assert.Empty(answer.Asked[after.Database]));
        }
    }

    /// <summary>The order is the statement's: named the other way round, they are asked the other way round.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_catalogs_are_asked_in_the_order_the_statement_names_them(bool reference)
    {
        await using var running = await StartAsync(new CatalogWorld { Reference = reference });
        running.Unreach("other");

        var forth = await running.AskAsync("SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company");
        var back = await running.AskAsync("SELECT s.id, f.city FROM other.firms f JOIN db.staff s ON f.name = s.company");

        Assert.NotEmpty(forth.Asked["db"]);
        Assert.Empty(back.Asked["db"]);
        Assert.All(new[] { forth, back }, answer => Assert.Equal("other", Assert.IsAssignableFrom<SourceExecutionException>(answer.Refused).SourceId));
    }
}
