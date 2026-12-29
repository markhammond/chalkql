using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A window function that reads no column, such as <c>COUNT(*) OVER ()</c>, where nothing else in the statement reads one
/// either. It counts rows that have no columns left, wherever the table is.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class WindowWithoutColumnsTests(SharedSidecar sidecar, SharedPostgres postgres) : DealTables(
    sidecar,
    postgres,
    [.. Enumerable.Range(1, 6).Select(i => Deal.Of(i, new DateTime(2026, 1, i), i % 2))])
{
    private static readonly (string Sql, string Answer)[] Statements =
    [
        ("SELECT COUNT(*) OVER () FROM deals", "6 6 6 6 6 6"),
        ("SELECT COUNT(*) OVER () FROM deals WHERE id = 4", "1"),
        ("SELECT COUNT(*) OVER () FROM deals WHERE id > 4", "2 2"),
        ("SELECT COUNT(*) OVER () FROM deals WHERE id > 40", ""),
        ("SELECT COUNT(*) OVER () AS n, id FROM deals WHERE id = 4", "1|4"),
        ("SELECT 'x', COUNT(*) OVER () FROM deals WHERE id > 4", "x|2 x|2"),
        ("SELECT ROW_NUMBER() OVER () FROM deals WHERE id > 3", "1 2 3"),
        ("SELECT ROW_NUMBER() OVER () FROM deals", "1 2 3 4 5 6"),
        ("SELECT NTILE(2) OVER () FROM deals WHERE id > 2", "1 1 2 2"),
        ("SELECT COUNT(*) OVER (), ROW_NUMBER() OVER () FROM deals WHERE months = 1", "3|1 3|2 3|3"),
        ("SELECT DISTINCT COUNT(*) OVER () FROM deals WHERE id > 2", "4"),
        ("SELECT COUNT(*) OVER () FROM deals WHERE id > 2 LIMIT 2", "4 4"),
        ("SELECT n FROM (SELECT ROW_NUMBER() OVER () AS n FROM deals WHERE id > 2) AS q WHERE n < 3", "1 2"),
        ("SELECT COUNT(*) FROM (SELECT ROW_NUMBER() OVER () AS n FROM deals WHERE id > 2) AS q", "4"),
        ("SELECT COUNT(*) OVER () FROM deals a JOIN deals b ON a.id = b.months WHERE a.id = 1", "3 3 3"),
        ("SELECT COUNT(*) OVER () FROM deals GROUP BY months", "2 2"),
        ("SELECT COUNT(*) OVER () FROM deals WHERE id = 1 UNION ALL SELECT COUNT(*) OVER () FROM deals WHERE id > 4", "1 2 2"),
        ("SELECT id FROM deals WHERE id = (SELECT MAX(n) FROM (SELECT ROW_NUMBER() OVER () AS n FROM deals WHERE id > 4) AS q)", "2"),
        ("SELECT COUNT(*) OVER () FROM (VALUES (1), (2)) AS v (a) WHERE a > 0", "2 2"),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task It_answers_wherever_the_table_is(string place)
    {
        await using var engine = await EngineAsync(place);
        List<(string, string)> answers = [];
        foreach (var (sql, _) in Statements)
        {
            answers.Add((sql, string.Join(' ', (await RowsAsync(engine, sql)).Order(StringComparer.Ordinal))));
        }

        Assert.Equal(Statements, answers);
    }

    /// <summary>What a policy hides is not counted.</summary>
    [Fact]
    public async Task It_counts_the_rows_the_caller_sees()
    {
        var source = new PocoSourceBuilder("db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(
                "notes",
                Enumerable.Range(1, 6).Select(i => new Note(i, i % 3)).ToArray(),
                t => t.Entitlement(new TableEntitlementDescriptor { RowPredicate = "org_id = @ctx.org" }))
            .Build();
        await using var engine = await EngineAsync("vectorised", source);
        var caller = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["org"] = 1 } };

        var prepared = await engine.WithEntitlements().PrepareAsync(
            "SELECT COUNT(*) OVER () FROM notes", caller, ct: TestContext.Current.CancellationToken);

        Assert.Equal(["2", "2"], await RowsAsync(engine, prepared.Query, []));
    }

    private sealed record Note(int Id, int OrgId);
}
