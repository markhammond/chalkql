using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.TestKit;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The access policy's own corpus, for clients of the endpoint: statements that use the policy
/// (<c>corpus/queries/m7-tenancy</c>) and statements written to get round it
/// (<c>corpus/queries/m7-adversarial</c>), and what each caller of the fixture is given for each, as recorded in
/// <c>corpus/plans</c>.
/// </summary>
/// <remarks>
/// The recorded answers are not this endpoint's. The integration suite records them from the engine, planning
/// each statement for its caller, and holds them to an oracle that states the policy in C#, row by row, with no
/// engine in it. A client given these answers is given what the policy says, however it asks.
/// </remarks>
internal sealed partial class PolicyCorpus
{
    /// <summary>The corpus's two families, by the names of their folders.</summary>
    public const string Policy = "m7-tenancy";

    public const string Hostile = "m7-adversarial";

    /// <summary>
    /// Statements a plan shared between callers refuses to all of them, though the policy gives some an answer:
    /// each uses as a value a column that the policy lets some caller only aggregate, and a shared plan cannot
    /// know that this is not that caller.
    /// </summary>
    private static readonly HashSet<string> RefusedWhenShared = new(StringComparer.Ordinal)
    {
        "01_members_star", "03_orders_star", "04_members_like_prefix", "05_members_national_id_is_null", "06_members_national_id",
        "12_orders_value_use_of_amount", "14_members_global_grant", "20_members_outside_the_scope", "29_members_test_in_the_select_list",
        "30_members_test_in_the_where", "31_members_test_not_equals", "32_members_test_in_list", "45_members_row_order_over_a_tested_identifier",
        "08_probe_is_not_null_on_a_placeholder", "18_probe_cast_coalesce_and_case", "19_probe_arithmetic_on_amount", "41_probe_test_like",
        "42_probe_test_upper", "43_probe_test_against_a_column", "44_probe_test_case_branch", "45_probe_test_is_null", "46_probe_test_order_by",
        "47_probe_test_group_by", "48_probe_test_values_join", "49_probe_test_in_subquery", "53_the_amount_of_an_order_reached_along_the_path",
        "64_composite_aggregate_over_a_population_only_column", "65_composite_aggregate_over_another_population_only_column",
    };

    /// <summary>
    /// Statements for which a shared plan answers some callers NULL where the policy gives them a number: it
    /// withholds an aggregate of few rows from everyone, since it must from some.
    /// </summary>
    private static readonly HashSet<string> WithheldWhenShared = new(StringComparer.Ordinal)
    {
        "02_orders_by_org_through_the_path", "07_orders_avg_amount", "13_orders_avg_by_org", "33_members_count_filtered_by_org",
        "34_members_count_filtered", "40_known_limit_differencing_on_the_guard", "66_population_aggregate_over_a_population_only_column",
    };

    /// <summary>
    /// Statements the planner fails for a reason that is not the policy's, for some callers or all: each is a
    /// known defect, and what matters here is that none answers with more than the policy gives.
    /// </summary>
    private static readonly HashSet<string> KnownToFail = new(StringComparer.Ordinal)
    {
        "14_probe_string_agg", "16_probe_window_rank", "24_correlated_exists_on_a_shared_value", "25_not_exists_over_an_invisible_child",
        "27_messages_through_an_invisible_thread", "31_intersect_with_a_probe_list",
    };

    private readonly TenancyFixture _fixture;
    private readonly bool _hostile;

    private PolicyCorpus(string family, TenancyFixture fixture, IReadOnlyList<CorpusQuery> queries)
    {
        _fixture = fixture;
        _hostile = family == Hostile;
        Statements =
        [
            .. queries.Select(q => new Statement(
                q,
                [.. (CorpusQueries.Parameters(q.Name) ?? []).Select(p => (string)p!)],
                Recorded(Path.Combine(RepoLayout.Corpus.FullName, "plans", family, q.Name + ".txt")))),
        ];
    }

    public static PolicyCorpus Of(string family) => family == Policy
        ? new PolicyCorpus(family, TenancyFixture.Shared, CorpusQueries.LoadM7Tenancy())
        : new PolicyCorpus(family, TenancyFixture.Subversion, CorpusQueries.LoadM7Adversarial());

    /// <summary>One statement, the values of its parameters, and what each caller is given for it.</summary>
    /// <param name="Query">The statement as the corpus has it.</param>
    /// <param name="Values">Its parameters' values, all text.</param>
    /// <param name="Answers">By caller, the rows as the corpus writes them; null for a refusal.</param>
    public sealed partial record Statement(CorpusQuery Query, IReadOnlyList<string> Values, IReadOnlyDictionary<string, IReadOnlyList<string>?> Answers)
    {
        public string Name => Query.Name;

        /// <summary>
        /// The statement with each parameter written as <paramref name="parameter"/> has it, by its place, and with
        /// the place of NULL in each order written out: the corpus's statements are in ChalkQL's SQL, where NULL is
        /// the highest value, and in SQL Server's it is the lowest.
        /// </summary>
        public string Sql(Func<int, string> parameter)
        {
            var parts = Order().Replace(Query.Sql, order => order.Value + (order.Groups["down"].Success ? " NULLS FIRST" : " NULLS LAST")).Replace("@guess", "?", StringComparison.Ordinal).Split('?');
            Assert.Equal(Values.Count, parts.Length - 1);
            return string.Concat(parts.Select((part, i) => i == 0 ? part : parameter(i - 1) + part));
        }

        /// <summary>One key of an order, from the words before it or the comma after another.</summary>
        [GeneratedRegex("""(?<=\bORDER BY\s+([\w."]+(\s+(ASC|DESC))?(\s+NULLS \w+)?\s*,\s*)*)[\w."]+\b"?(\s+(ASC|(?<down>DESC)))?(?!\s+NULLS\b)(?![\w."])""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex Order();
    }

    public IReadOnlyList<Statement> Statements { get; }

    /// <summary>The statements of this family that some caller is to be given <paramref name="verdict"/> for.</summary>
    public IEnumerable<string> Expected(Verdict verdict) => Statements.Select(s => s.Name).Where((verdict switch
    {
        Verdict.RefusedByTheSharedPlan => RefusedWhenShared,
        Verdict.WithheldByTheSharedPlan => WithheldWhenShared,
        Verdict.KnownDefect => KnownToFail,
        _ => throw new ArgumentOutOfRangeException(nameof(verdict)),
    }).Contains);

    public static IReadOnlyList<string> Callers { get; } = [.. TenancyFixture.Principals.Select(p => p.Name)];

    /// <summary>
    /// For each caller, someone entitled to the same: another user, who owns other rows and whose masks are made
    /// with another key. No answers are recorded for them.
    /// </summary>
    public static IReadOnlyList<string> Colleagues { get; } = [.. Callers.Select(c => c + Colleague)];

    private const string Colleague = "'s colleague";

    public static RequestContext ContextOf(string caller)
    {
        if (!caller.EndsWith(Colleague, StringComparison.Ordinal))
        {
            return TenancyFixture.Principals.First(p => p.Name == caller).Context;
        }

        // Users 1 and 5 own what a policy gives its owner: orders' amounts, and notes.
        var own = ContextOf(caller[..^Colleague.Length]);
        return own.With("user", own.Scalars["user"] is 1 ? 5 : 1).With("mask_key", "another key");
    }

    /// <summary>The endpoint's data source options for <paramref name="plans"/>: for a plan for each context, the defaults.</summary>
    public static ChalkDataSourceOptions Planning(PlansFor plans) => plans switch
    {
        PlansFor.Everyone => new() { CanonicalContext = context => context.Shape() },
        PlansFor.EachContext => new(),
        _ => new() { CanonicalContext = context => context.Shape(TenancyFixture.PersonNames), StatementCacheSize = 4096 },
    };

    public ValueTask<ChalkEngine> EngineAsync(SharedSidecar sidecar) => EngineAsync(sidecar, _fixture.Source);

    private static ValueTask<ChalkEngine> EngineAsync(SharedSidecar sidecar, Chalk.Sources.Poco.PocoSource source) => ChalkEngine.CreateAsync(
        new ChalkEngineOptions
        {
            ContextId = TenancyFixture.ContextId,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
            Functions = TenancyAdoFixture.RegisterFunctions,
        },
        Ct);

    /// <summary>Each caller of the fixture by their name, with the one key.</summary>
    public static TdsLoginResult Login(TdsLoginAttempt attempt) =>
        attempt.Password == TdsHost.Key && (Callers.Contains(attempt.UserName) || Colleagues.Contains(attempt.UserName))
            ? TdsLoginResult.Accept(attempt.UserName, ContextOf(attempt.UserName))
            : TdsLoginResult.Refuse("The user name or connection key was not accepted.");

    /// <summary>
    /// Holds what a client was given to the policy, and says how it compares: the recorded answer, or a refusal
    /// where one is recorded, or one of the ways a shared plan and a known defect give less. Anything else
    /// fails, and so does a value anywhere in it that the oracle does not disclose to this caller.
    /// </summary>
    /// <param name="statement">What was asked.</param>
    /// <param name="caller">Who asked.</param>
    /// <param name="plans">Whom statements were planned for.</param>
    /// <param name="rows">The rows given, or null when it was refused.</param>
    /// <param name="refusal">The refusal's words.</param>
    /// <param name="oracle">The policy's own answer, for a statement with no recorded one.</param>
    public static async Task<Verdict> JudgeAsync(
        Statement statement, string caller, PlansFor plans, IReadOnlyList<object?[]>? rows, string? refusal, Func<Task<IReadOnlyList<string>>> oracle)
    {
        var what = $"{statement.Name} as {caller}";
        var given = rows?.Select(Row).ToList();
        LeakDetector.For(caller, ContextOf(caller)).Inspect(new LeakScan { Statement = what, Rows = given ?? [], Refusal = refusal });
        var recorded = statement.Answers[caller];
        if (given is null)
        {
            if (KnownToFail.Contains(statement.Name))
            {
                return Verdict.KnownDefect;
            }

            Assert.Contains("Refused by the entitlements", refusal, StringComparison.Ordinal);
            if (recorded is null)
            {
                return Verdict.RefusedByThePolicy;
            }

            Assert.True(plans == PlansFor.Everyone && RefusedWhenShared.Contains(statement.Name), $"{what} was refused, and the policy gives an answer: {refusal}");
            return Verdict.RefusedByTheSharedPlan;
        }

        if (recorded is null)
        {
            Assert.True(KnownToFail.Contains(statement.Name), $"{what} was answered, and the policy refuses it.");
            recorded = await oracle();
        }

        if (recorded.Select(Settled).SequenceEqual(given))
        {
            return Verdict.AsThePolicySays;
        }

        Assert.True(
            plans == PlansFor.Everyone && WithheldWhenShared.Contains(statement.Name) && NothingButWithheld(recorded.Select(Settled), given),
            $"{what} was given [{string.Join("; ", given)}], and the policy gives [{string.Join("; ", recorded)}].");
        return Verdict.WithheldByTheSharedPlan;
    }

    /// <summary>
    /// The statement's rows over a source that holds what the oracle discloses to the caller and nothing else,
    /// with no policy on it.
    /// </summary>
    public async Task<IReadOnlyList<string>> OracleAsync(SharedSidecar sidecar, Statement statement, string caller)
    {
        await using var engine = await EngineAsync(
            sidecar, TenancyOracle.Disclose(ContextOf(caller), subversionFunctions: _hostile, compositeTable: _hostile));
        var rows = new List<string>();
        await using var run = await engine.ExecuteAsync(await engine.PrepareAsync(statement.Query.Sql, null, statement.Query.PrepareOptions(), Ct), ct: Ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch).Select(Row));
            }
        }

        return rows;
    }

    /// <summary>
    /// The statement's rows for <paramref name="caller"/> from an engine that planned it for them alone, or null
    /// where it refuses them. That is how the recorded answers were made, for a caller who has none recorded.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> AloneAsync(ChalkDataSource alone, Statement statement, string caller)
    {
        await using var connection = await alone.OpenConnectionAsync(Ct);
        connection.Context = ContextOf(caller);
        await using var command = new ChalkCommand(statement.Sql(i => $"@P{i}"), connection);
        for (var i = 0; i < statement.Values.Count; i++)
        {
            command.Parameters.AddWithValue($"@P{i}", statement.Values[i]);
        }

        try
        {
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var rows = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(Row([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i))]));
            }

            return rows;
        }
        catch (ChalkException)
        {
            return null;
        }
    }

    /// <summary>Holds what a colleague was given to what they are given alone, and to what the oracle discloses to them.</summary>
    public static void JudgeColleague(Statement statement, string caller, IReadOnlyList<object?[]>? rows, string? refusal, IReadOnlyList<string>? alone)
    {
        var what = $"{statement.Name} as {caller}";
        var given = rows?.Select(Row).ToList();
        LeakDetector.For(caller, ContextOf(caller)).Inspect(new LeakScan { Statement = what, Rows = given ?? [], Refusal = refusal });
        Assert.True(
            given is null ? alone is null : alone is not null && alone.SequenceEqual(given),
            $"{what} was given [{(given is null ? refusal : string.Join("; ", given))}], and alone is given [{(alone is null ? "a refusal" : string.Join("; ", alone))}].");
    }

    private static bool NothingButWithheld(IEnumerable<string> recorded, IReadOnlyList<string> given)
    {
        var pairs = recorded.Select(r => r.Split('|')).Zip(given.Select(g => g.Split('|'))).ToList();
        return pairs.Count == given.Count && pairs.All(p => p.First.Length == p.Second.Length && p.First.Zip(p.Second).All(c => c.First == c.Second || c.Second == "<null>"));
    }

    /// <summary>A row as the corpus writes one: a number without its trailing zeros, and a composite, which is sent as JSON, by its values.</summary>
    private static string Row(object?[] cells) => LeakScan.Row(cells.Select(object? (cell) => cell switch
    {
        decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
        DateTime time => time.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
        string text when text.StartsWith('{') => JsonDocument.Parse(text).RootElement.EnumerateObject()
            .Select(object? (p) => p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.ToString()).ToArray(),
        _ => cell,
    }));

    /// <summary>A recorded row, its numbers without trailing zeros.</summary>
    private static string Settled(string row) => string.Join('|', row.Split('|').Select(cell =>
        cell.Contains('.', StringComparison.Ordinal) && decimal.TryParse(cell, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number.ToString("0.############################", CultureInfo.InvariantCulture)
            : cell));

    private static Dictionary<string, IReadOnlyList<string>?> Recorded(string file)
    {
        var answers = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
        foreach (var part in ("\n" + File.ReadAllText(file).ReplaceLineEndings("\n")).Split("\n-- ", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = part.TrimEnd('\n').Split('\n');
            answers.Add(lines[0], lines[1].StartsWith("report ", StringComparison.Ordinal) ? lines[2..] : null);
        }

        return answers;
    }
}

/// <summary>Whom a statement is planned for: the host's canonical form of a caller's context.</summary>
public enum PlansFor
{
    /// <summary>Everything is left open, so one plan serves every caller.</summary>
    Everyone,

    /// <summary>The context as it is, which is the endpoint's default.</summary>
    EachContext,

    /// <summary>Who the caller is left open, so one plan serves all who are entitled to the same.</summary>
    EachSetOfEntitlements,
}

/// <summary>How what a client was given compares with the policy. None is more than the policy gives.</summary>
internal enum Verdict
{
    /// <summary>The recorded answer, row for row.</summary>
    AsThePolicySays,

    /// <summary>A refusal, where one is recorded.</summary>
    RefusedByThePolicy,

    /// <summary>A refusal where the policy gives an answer: the plan is shared with callers it does not give it to.</summary>
    RefusedByTheSharedPlan,

    /// <summary>NULL where the policy gives a number, for the same reason.</summary>
    WithheldByTheSharedPlan,

    /// <summary>A known defect of the planner's: no answer.</summary>
    KnownDefect,
}
