using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An in-process table with an index on the column its policy reads. The rows a caller may see are found through
/// the index, and the answers are those of the same table without one (F563).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PolicyColumnIndexTests(SharedSidecar sidecar)
{
    /// <summary>Forty companies of ten members, so that reading one through an index costs less than reading them all.</summary>
    private static readonly Member[] Members =
    [
        .. Enumerable.Range(0, 400).Select(i => new Member(i, $"c{i % 40:00}", i % 7 == 0 ? null : i % 40, 1000 - (i * 3 % 400), $"name {i}")),
    ];

    private static readonly Dictionary<string, Action<PocoTableBuilder<Member>>> Indexes = new(StringComparer.Ordinal)
    {
        ["company"] = t => t.Index(x => x.Company),
        ["company, hash"] = t => t.Index(null, IndexKind.Hash, unique: false, x => x.Company),
        ["company, clustered"] = t => t.ClusteredIndex(x => x.Company),
        ["company, at"] = t => t.Index(x => x.Company, x => x.At),
        ["company, id"] = t => t.UniqueIndex(x => x.Company, x => x.Id),
        ["team, at"] = t => t.Index(x => x.Team, x => x.At),
        ["at"] = t => t.Index(x => x.At),
    };

    private static readonly string[] Policies =
    [
        "company IN (@ctx.one)",
        "company IN (@ctx.two)",
        "company = @ctx.tenant",
        "company LIKE 'c1%'",
        "company LIKE @ctx.pattern",
        "STARTS_WITH(company, 'c1')",
        "company >= 'c38'",
        "company BETWEEN 'c03' AND 'c04'",
        "company IN (@ctx.two) AND at > @ctx.since",
        "company IN (@ctx.two) OR id = @ctx.me",
        "team IN (@ctx.teams)",
        "team < @ctx.me",
    ];

    private static readonly string[] Statements =
    [
        "SELECT id FROM members",
        "SELECT COUNT(*) FROM members",
        "SELECT id, company FROM members",
        "SELECT id FROM members WHERE at > 800",
        "SELECT id FROM members WHERE company = 'c03'",
        "SELECT company, COUNT(*), MAX(at) FROM members GROUP BY company",
        "SELECT id FROM members ORDER BY company, id LIMIT 3",
        "SELECT id FROM members WHERE (company, id) > ('c03', 50) ORDER BY company, id LIMIT 3",
        "SELECT a.id, b.id FROM members a JOIN members b ON b.team = a.team AND b.id < a.id",
        "SELECT id FROM members WHERE company IN (SELECT company FROM members WHERE at > 900)",
    ];

    private static readonly RequestContext Context = new()
    {
        Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tenant"] = "c03", ["pattern"] = "c1%", ["since"] = 800, ["me"] = 7 },
        Lists = new Dictionary<string, ContextRelation>(StringComparer.Ordinal) { ["one"] = List("c03"), ["two"] = List("c03", "c04"), ["teams"] = List(3, 9) },
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Kinds => [.. Indexes.Keys];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_policy_answered_through_an_index_gives_the_rows_it_gives_without_one(string index)
    {
        List<string> expected = [], answers = [];
        var lookups = 0;
        foreach (var policy in Policies)
        {
            await using var plain = await EngineAsync(policy, null, ExecutionEngine.Reference);
            await using var vectorised = await EngineAsync(policy, index, ExecutionEngine.Vectorised);
            await using var reference = await EngineAsync(policy, index, ExecutionEngine.Reference);
            foreach (var sql in Statements)
            {
                var (rows, _) = await RowsAsync(plain, sql);
                foreach (var engine in new[] { vectorised, reference })
                {
                    var what = $"{(engine == vectorised ? "vectorised" : "reference")}: {policy}: {sql}: ";
                    expected.Add(what + rows);
                    try
                    {
                        var (answer, lookup) = await RowsAsync(engine, sql);
                        answers.Add(what + answer);
                        lookups += lookup ? 1 : 0;
                    }
                    catch (ChalkException refused)
                    {
                        answers.Add(what + refused.Message);
                    }
                }
            }
        }

        Assert.Equal(expected, answers);
        Assert.True(lookups > 0, "no statement was answered through the index");
    }

    private static ContextRelation List(params object?[] values) => new() { Columns = ["id"], Rows = [.. values.Select(value => new[] { value })] };

    private static async Task<(string Rows, bool Lookup)> RowsAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.WithEntitlements().PrepareAsync(sql, Context, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join('|', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))));
            }
        }

        return (string.Join(' ', rows.Order(StringComparer.Ordinal)), PlanWalker.Has(prepared.Plan, Rel.KindOneofCase.IndexLookup));
    }

    private async Task<ChalkEngine> EngineAsync(string policy, string? index, ExecutionEngine engine)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"policy-index-{policy}-{index}",
                Sources =
                [
                    new PocoSourceBuilder("app")
                        .NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("members", Members, t =>
                        {
                            t.UniqueKey(x => x.Id).Entitlement(new TableEntitlementDescriptor { RowPredicate = policy });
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

    private sealed record Member(int Id, string Company, int? Team, int At, string Name);
}
