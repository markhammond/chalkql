using System.Collections.Concurrent;
using Chalk.Entitlements;
using Chalk.TestKit;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The access policy through the endpoint, held to the policy's own corpus: every statement as every caller, all
/// callers at once over one engine, so that a plan or a row given to the wrong one would show.
/// <see cref="JdbcPolicyProbe"/> does the same with Microsoft's JDBC driver.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PolicyCorpusTests(SharedSidecar sidecar)
{
    [Theory]
    [InlineData(PolicyCorpus.Policy, false)]
    [InlineData(PolicyCorpus.Policy, true)]
    [InlineData(PolicyCorpus.Hostile, false)]
    [InlineData(PolicyCorpus.Hostile, true)]
    public async Task Every_caller_is_given_what_the_policy_says_and_no_more(string family, bool forEachCaller)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var corpus = PolicyCorpus.Of(family);
        await using var engine = await corpus.EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine.WithEntitlements(), PolicyCorpus.Login, PolicyCorpus.Planning(forEachCaller));
        var verdicts = new ConcurrentBag<(string Statement, Verdict Verdict)>();

        await Task.WhenAll(PolicyCorpus.Callers.Select(async caller =>
        {
            await using var connection = await host.OpenAsync(caller);
            foreach (var statement in corpus.Statements)
            {
                var (rows, refusal) = await AskAsync(connection, statement);
                verdicts.Add((statement.Name, await PolicyCorpus.JudgeAsync(
                    statement, caller, forEachCaller, rows, refusal, () => corpus.OracleAsync(sidecar, statement, caller))));
            }
        }));

        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(", ", verdicts.CountBy(v => v.Verdict).OrderBy(v => v.Key).Select(v => $"{v.Value} {v.Key}")));
        Assert.Equal(corpus.Statements.Count * PolicyCorpus.Callers.Count, verdicts.Count);
        Assert.NotEmpty(Given(Verdict.AsThePolicySays));
        Assert.NotEmpty(Given(Verdict.RefusedByThePolicy));

        // Each way of giving less than the policy does happens for the statements known for it, and no others.
        Assert.Equal(forEachCaller ? [] : corpus.Expected(Verdict.RefusedByTheSharedPlan), Given(Verdict.RefusedByTheSharedPlan));
        Assert.Equal(forEachCaller ? [] : corpus.Expected(Verdict.WithheldByTheSharedPlan), Given(Verdict.WithheldByTheSharedPlan));
        if (forEachCaller)
        {
            Assert.Equal(corpus.Expected(Verdict.KnownDefect), Given(Verdict.KnownDefect));
        }

        IEnumerable<string> Given(Verdict verdict) => verdicts.Where(v => v.Verdict == verdict).Select(v => v.Statement).Distinct().Order(StringComparer.Ordinal);

        // What the host may log is no way round the policy either.
        Assert.DoesNotContain(TenancyCanaries.Marker, host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>
    /// The check these tests rest on fails when it should: wherever the corpus gives two callers different
    /// answers, one's answer given to the other is caught, and so is an answer given to a caller who is refused.
    /// </summary>
    [Theory]
    [InlineData(PolicyCorpus.Policy)]
    [InlineData(PolicyCorpus.Hostile)]
    public async Task An_answer_meant_for_another_caller_is_caught(string family)
    {
        var caught = 0;
        foreach (var statement in PolicyCorpus.Of(family).Statements)
        {
            foreach (var (caller, own) in statement.Answers)
            {
                foreach (var other in statement.Answers.Values.OfType<IReadOnlyList<string>>().Where(o => own is null || !o.SequenceEqual(own)))
                {
                    var rows = other.Select(r => r.Split('|').Select(object? (c) => c == "<null>" ? null : c).ToArray()).ToList();
                    await Assert.ThrowsAnyAsync<Exception>(() => PolicyCorpus.JudgeAsync(
                        statement, caller, forEachCaller: true, rows, null, () => Task.FromResult<IReadOnlyList<string>>(["the policy's own"])));
                    caught++;
                }
            }
        }

        Assert.True(caught > 1000, $"only {caught} answers were given to another caller");
    }

    private static async Task<(List<object?[]>? Rows, string? Refusal)> AskAsync(SqlConnection connection, PolicyCorpus.Statement statement)
    {
        try
        {
            return (await TdsHost.QueryAsync(connection, statement.Sql(i => $"@P{i}"), [.. statement.Values.Select((v, i) => ($"@P{i}", (object?)v))]), null);
        }
        catch (SqlException refused)
        {
            return (null, refused.Message);
        }
    }
}
