using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An in-process table with an index that reads a column from the largest value down. A statement answered
/// through the index gives the rows it gives without one, on both engines (F569, F570, F571).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DescendingIndexTests(SharedSidecar sidecar)
{
    /// <summary>Forty companies of ten members, so that reading one through an index costs less than reading them all.</summary>
    private static readonly Member[] Members =
    [
        .. Enumerable.Range(0, 400).Select(i => new Member(i, $"c{i % 40:00}", i % 7 == 0 ? null : $"t{i % 40:00}", 1000 - (i * 3 % 400))),
    ];

    private static readonly Dictionary<string, Action<PocoTableBuilder<Member>>> Indexes = new(StringComparer.Ordinal)
    {
        ["company down"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.DescNullsFirst], x => x.Company),
        ["company down, NULLs last"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.DescNullsLast], x => x.Company),
        ["company down, clustered"] = t => t.ClusteredIndex(null, unique: false, [SortDirection.DescNullsFirst], x => x.Company),
        ["company up, at down"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.AscNullsLast, SortDirection.DescNullsFirst], x => x.Company, x => x.At),
        ["company down, at down"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.DescNullsFirst, SortDirection.DescNullsFirst], x => x.Company, x => x.At),
        ["company up with NULLs first, at up"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.AscNullsFirst, SortDirection.AscNullsLast], x => x.Company, x => x.At),
        ["at up, company down"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.AscNullsLast, SortDirection.DescNullsFirst], x => x.At, x => x.Company),
        ["team down"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.DescNullsFirst], x => x.Team),
        ["team down, at up"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.DescNullsFirst, SortDirection.AscNullsLast], x => x.Team, x => x.At),
        ["company down, team down"] = t => t.Index(null, IndexKind.Ordered, unique: false, [SortDirection.DescNullsFirst, SortDirection.DescNullsFirst], x => x.Company, x => x.Team),
    };

    /// <summary>A condition, and the parameter it is given.</summary>
    private static readonly (string Condition, object? Value)[] Conditions =
    [
        ("company LIKE 'c0%'", null),
        ("company LIKE 'c0%' AND at > 900", null),
        ("company LIKE ?", "c1%"),
        ("company LIKE ?", "c%3"),
        ("company LIKE ?", "%3"),
        ("company LIKE 'c0%' ESCAPE '!'", null),
        ("STARTS_WITH(company, 'c3')", null),
        ("STARTS_WITH(company, CAST(? AS VARCHAR))", "c3"),
        ("team LIKE 't0%'", null),
        ("team LIKE ?", "%"),
        ("at = 994 AND company LIKE 'c0%'", null),
        ("company = 'c07'", null),
        ("company > 'c36'", null),
        ("company >= 'c36'", null),
        ("company < 'c03'", null),
        ("company <= ?", "c03"),
        ("company BETWEEN 'c03' AND 'c04'", null),
        ("company = 'c07' AND at > 800", null),
        ("company = 'c07' AND at <= 800", null),
        ("company IN ('c07', 'c08') AND at BETWEEN 700 AND 900", null),
        ("team < 't03'", null),
        ("team = 't03' AND at >= 800", null),
        ("(company, at) < ('c02', 800)", null),
        ("(company, at) > ('c37', 800)", null),
        ("(company, team) < ('c02', 't01')", null),
        ("(company, team) > ('c37', 't37')", null),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Kinds => [.. Indexes.Keys];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_statement_gives_the_rows_it_gives_without_the_index(string index)
    {
        await using var plain = await EngineAsync(null, ExecutionEngine.Vectorised);
        await using var vectorised = await EngineAsync(index, ExecutionEngine.Vectorised);
        await using var reference = await EngineAsync(index, ExecutionEngine.Reference);
        List<string> expected = [], answers = [];
        var lookups = 0;
        foreach (var (condition, value) in Conditions)
        {
            var sql = $"SELECT id FROM members WHERE {condition} ORDER BY id";
            var (rows, _) = await RowsAsync(plain, sql, value);
            Assert.NotEmpty(rows);
            foreach (var engine in new[] { vectorised, reference })
            {
                var how = engine == vectorised ? "vectorised" : "reference";
                var (answer, lookup) = await RowsAsync(engine, sql, value);
                expected.Add($"{how}: {condition} [{value}]: {rows}");
                answers.Add($"{how}: {condition} [{value}]: {answer}");
                lookups += lookup ? 1 : 0;
            }
        }

        Assert.Equal(expected, answers);
        Assert.True(lookups > 0, "no statement was answered through the index");
    }

    private static async Task<(string Rows, bool Lookup)> RowsAsync(ChalkEngine engine, string sql, object? value)
    {
        var prepared = await engine.PrepareAsync(sql, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, value is null ? (IReadOnlyList<object?>)[] : [value], ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join('|', row.Select(column => Convert.ToString(column, CultureInfo.InvariantCulture)))));
            }
        }

        return (string.Join(' ', rows), PlanWalker.Has(prepared.Plan, Rel.KindOneofCase.IndexLookup));
    }

    private async Task<ChalkEngine> EngineAsync(string? index, ExecutionEngine engine)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"descending-{index}",
                Sources =
                [
                    new PocoSourceBuilder("app")
                        .NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("members", Members, t =>
                        {
                            t.UniqueKey(x => x.Id);
                            if (index is not null)
                            {
                                Indexes[index](t);
                            }
                        })
                        .Build(),
                ],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = engine },
            },
            Ct);
    }

    private sealed record Member(int Id, string Company, string? Team, int At);
}
