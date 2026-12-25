using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// What an access policy evaluates is quarantined (F302, design 82): a condition of the policy that
/// raises for a row is decided as having no answer, and the statement does not fail; what cannot be so
/// settled withholds the result, naming the table and quoting nothing; and a host's observer is handed
/// each indeterminate decision with its reason, under one correlation id.
/// </summary>
/// <remarks>
/// <c>reports</c> holds a level written as text: R1's is <c>1</c>, R2's is <c>X</c>, which does not
/// convert, and R3's is <c>3</c>. Before the quarantine a policy could not cast it at all (F292), and
/// had it been allowed to, R2's would have failed every statement over the table, quoting <c>'X'</c>.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class QuarantineTests(SharedSidecar sidecar)
{
    private sealed record Report(string ReportId, string Level, string Note, double Score);

    private static readonly Report[] Reports =
    [
        new("R1", "1", "first", 1.3),
        new("R2", "X", "second", 2.6),
        new("R3", "3", "third", 3.9),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<ExecutionEngine> Engines => new() { ExecutionEngine.Vectorised, ExecutionEngine.Reference };

    /// <summary>
    /// A row predicate that casts admits the rows that convert and pass, and no other: R2's level does
    /// not convert, so R2 is not admitted, and the statement answers.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_row_predicate_that_casts_admits_what_converts_and_passes(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var observer = new Decisions();
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = "CAST(Level AS INTEGER) <= 2" }, executor);

        Assert.Equal(["R1"], await fixture.RowsAsync("SELECT ReportId FROM s.reports ORDER BY ReportId", observer));

        var decision = Assert.Single(observer.Seen);
        Assert.Equal(ClosedResolution.RowsNotAdmitted, decision.Resolution);
        Assert.Equal(1, decision.Occurrences);
        Assert.Equal("s.reports", decision.Tables);
        Assert.Equal(IndeterminateAt.ChalkQL, decision.At);
        Assert.Contains("X", decision.Reason, StringComparison.Ordinal);
        Assert.NotEqual(Guid.Empty, decision.CorrelationId);
    }

    /// <summary>
    /// D416: bytes that are not UTF-8 have no text, and a policy that casts them to one has no answer for
    /// that row alone, as for a text that is no number. The reason quotes none of the bytes.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_row_predicate_over_bytes_that_are_no_text_admits_the_rest(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var observer = new Decisions();
        const string Bytes = "CASE WHEN Level = 'X' THEN X'FFFE' ELSE CAST(Level AS VARBINARY) END";
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = $"CAST({Bytes} AS VARCHAR) <= '2'" }, executor);

        Assert.Equal(["R1"], await fixture.RowsAsync("SELECT ReportId FROM s.reports ORDER BY ReportId", observer));

        var decision = Assert.Single(observer.Seen);
        Assert.Equal(ClosedResolution.RowsNotAdmitted, decision.Resolution);
        Assert.Contains("not valid UTF-8", decision.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("FFFE", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>D416: the bytes and the length of a masked text are the mask's.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task The_bytes_of_a_masked_text_are_the_masks(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var fixture = await Fixture.CreateAsync(sidecar, NoteMasked("LEFT(Note, 1)"), executor);

        Assert.Equal(
            ["R1|1|f", "R2|1|s", "R3|1|t"],
            await fixture.RowsAsync("SELECT ReportId, OCTET_LENGTH(Note) AS n, CAST(CAST(Note AS VARBINARY) AS VARCHAR) AS t FROM s.reports ORDER BY ReportId"));
        Assert.Empty(await fixture.RowsAsync("SELECT ReportId FROM s.reports WHERE CAST(Note AS VARBINARY) = X'6669727374'"));
    }

    /// <summary>
    /// Aimed at the excluded row by a condition the principal writes, which crosses the barrier: the
    /// statement neither fails nor returns it, so nothing says what R2's level holds.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task Aimed_at_an_excluded_row_the_statement_neither_fails_nor_returns_it(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = "CAST(Level AS INTEGER) <= 2" }, executor);

        Assert.Empty(await fixture.RowsAsync("SELECT ReportId FROM s.reports WHERE ReportId = 'R2'"));
    }

    /// <summary>
    /// A granting rule whose condition casts: R2's condition has no answer, so the rule is not applied
    /// and R2's note gets the <c>otherwise</c>, withheld; R1's is shown; nothing fails.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_granting_rule_whose_condition_raises_falls_to_the_next(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var observer = new Decisions();
        await using var fixture = await Fixture.CreateAsync(sidecar, NoteGranted("CAST(Level AS INTEGER) = 1"), executor);

        Assert.Equal(
            ["R1|first", "R2|<null>", "R3|<null>"],
            await fixture.RowsAsync("SELECT ReportId, Note FROM s.reports ORDER BY ReportId", observer));

        // The reference executor settles the row the same way and is the oracle of what is returned;
        // the decisions a host is handed are the vectorised executor's.
        if (executor == ExecutionEngine.Vectorised)
        {
            var decision = Assert.Single(observer.Seen);
            Assert.Equal(ClosedResolution.RuleNotApplied, decision.Resolution);
            Assert.Equal(1, decision.Occurrences);
        }
    }

    /// <summary>
    /// A restricting rule whose condition can raise is refused as the engine is built: on an error the
    /// row would fall through to the rule after it, which shows the note in full.
    /// </summary>
    [Fact]
    public async Task A_restricting_rule_whose_condition_can_raise_is_refused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var restricting = new TableEntitlementDescriptor
        {
            Columns =
            [
                new ColumnEntitlementDescriptor
                {
                    Column = 2,
                    Rules =
                    [
                        new DisclosureRule { When = "CAST(Level AS INTEGER) = 1", Then = Disclosure.None },
                        new DisclosureRule { When = "TRUE", Then = Disclosure.Full },
                    ],
                    Otherwise = Disclosure.None,
                },
            ],
        };

        var refused = await Assert.ThrowsAsync<PlanningException>(
            () => Fixture.CreateAsync(sidecar, restricting, ExecutionEngine.Vectorised));

        Assert.Equal(ChalkErrorCodes.InvalidEntitlement, refused.Code);
        Assert.Contains("(Note).rules[0].when", refused.Message, StringComparison.Ordinal);
        Assert.Contains("rules[1] after it discloses FULL", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A mask that raises after all, through a host function that breaks its promise to be leakproof:
    /// the result is withheld with <c>PolicyIndeterminate</c>, naming the table and a correlation id
    /// and quoting nothing; the host's observer is handed the reason under the same id.
    /// </summary>
    [Fact]
    public async Task A_mask_that_raises_withholds_the_result_and_quotes_nothing()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var observer = new Decisions();
        await using var fixture = await Fixture.CreateAsync(sidecar, NoteMasked("boom(Note)"), ExecutionEngine.Vectorised);

        var withheld = await Assert.ThrowsAsync<PolicyIndeterminateException>(
            () => fixture.RowsAsync("SELECT ReportId, Note FROM s.reports ORDER BY ReportId", observer));

        Assert.Equal(ChalkErrorCodes.PolicyIndeterminate, withheld.Code);
        Assert.Equal("s.reports", withheld.Tables);
        Assert.Contains("could not reach a decision for a row", withheld.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("second", withheld.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Execution failed", withheld.Message, StringComparison.Ordinal);

        var decision = Assert.Single(observer.Seen);
        Assert.Equal(ClosedResolution.StatementWithheld, decision.Resolution);
        Assert.Equal(withheld.CorrelationId, decision.CorrelationId);
        Assert.Contains("second", decision.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// An observer that throws is counted and never let through: the statement answers as it would
    /// have, and the engine says its observer failed, by type alone.
    /// </summary>
    [Fact]
    public async Task An_observer_that_throws_is_counted_and_the_statement_answers()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var broken = new Decisions { Throws = true };
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = "CAST(Level AS INTEGER) <= 2" }, ExecutionEngine.Vectorised);

        Assert.Equal(["R1"], await fixture.RowsAsync("SELECT ReportId FROM s.reports ORDER BY ReportId", broken, out var entitled));
        Assert.Equal(1, entitled.IndeterminateObserverFaults);
        Assert.Equal(typeof(InvalidOperationException), entitled.LastIndeterminateObserverFault);
    }

    /// <summary>
    /// Floating-point arithmetic in a mask, which raises for no input in ChalkQL: a quarter-step
    /// rounding is accepted and computed.
    /// </summary>
    [Fact]
    public async Task A_floating_point_mask_is_accepted_and_computed()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var masked = new TableEntitlementDescriptor
        {
            Columns =
            [
                new ColumnEntitlementDescriptor
                {
                    Column = 3,
                    Rules = [new DisclosureRule { When = "TRUE", Then = Disclosure.Masked, Mask = "ROUND(Score * 4, 0) / 4" }],
                    Otherwise = Disclosure.None,
                },
            ],
        };
        await using var fixture = await Fixture.CreateAsync(sidecar, masked, ExecutionEngine.Vectorised);

        Assert.Equal(
            ["R1|1.25", "R2|2.5", "R3|4"],
            await fixture.RowsAsync("SELECT ReportId, Score FROM s.reports ORDER BY ReportId"));
    }

    private static TableEntitlementDescriptor NoteGranted(string when) => new()
    {
        Columns =
        [
            new ColumnEntitlementDescriptor
            {
                Column = 2,
                Rules = [new DisclosureRule { When = when, Then = Disclosure.Full }],
                Otherwise = Disclosure.None,
            },
        ],
    };

    private static TableEntitlementDescriptor NoteMasked(string mask) => new()
    {
        Columns =
        [
            new ColumnEntitlementDescriptor
            {
                Column = 2,
                Rules = [new DisclosureRule { When = "TRUE", Then = Disclosure.Masked, Mask = mask }],
                Otherwise = Disclosure.None,
            },
        ],
    };

    /// <summary>
    /// The statement's own condition is the statement's, in a sub-query as at the top: one that divides
    /// by zero on R3, a row the user is shown, fails the statement both ways, and is not settled as the
    /// policy's. Settled, the sub-query's count would have been one short, with nothing said.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_statements_own_condition_fails_in_a_sub_query_as_at_the_top(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        const string Divides = "1 / (CASE WHEN x.Note = 'third' THEN 0 ELSE 1 END) = 1";
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = "ReportId <> 'R2'" }, executor);

        var top = await Assert.ThrowsAnyAsync<ChalkException>(
            () => fixture.RowsAsync($"SELECT x.ReportId FROM s.reports AS x WHERE {Divides}"));
        var nested = await Assert.ThrowsAnyAsync<ChalkException>(
            () => fixture.RowsAsync($"SELECT ReportId FROM s.reports WHERE 2 = (SELECT COUNT(*) FROM s.reports AS x WHERE {Divides})"));

        Assert.IsNotType<PolicyIndeterminateException>(top);
        Assert.IsNotType<PolicyIndeterminateException>(nested);
    }

    /// <summary>
    /// The statement's own aggregate is the statement's: a sum that overflows over the rows the user
    /// is shown fails with its own error, at the top and in a sub-query, and is not reported as a
    /// decision the policy could not reach.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_statements_sum_that_overflows_fails_as_its_own(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        const string Sum = "SELECT SUM(CAST(9223372036854775807 AS BIGINT)) FROM s.reports";
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = "ReportId <> 'R2'" }, executor);

        var top = await Assert.ThrowsAnyAsync<ChalkException>(() => fixture.RowsAsync(Sum));
        var nested = await Assert.ThrowsAnyAsync<ChalkException>(
            () => fixture.RowsAsync($"SELECT ReportId FROM s.reports WHERE 0 < ({Sum})"));

        Assert.IsNotType<PolicyIndeterminateException>(top);
        Assert.IsNotType<PolicyIndeterminateException>(nested);
    }

    /// Maintained, the row predicate that casts admits what converts and passes at every update: a report
    /// added whose level does not convert is not admitted, and the update does not fail.
    /// </summary>
    [Fact]
    public async Task A_maintained_view_admits_what_converts_and_passes_at_each_update()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var fixture = await Fixture.CreateAsync(
            sidecar, new TableEntitlementDescriptor { RowPredicate = "CAST(Level AS INTEGER) <= 2" }, ExecutionEngine.Vectorised);
        await using var maintained = await fixture.MaintainAsync("SELECT ReportId FROM s.reports");

        var first = await maintained.UpdateAsync([], default, fixture.Engine.Version, whole: false, Ct);
        Assert.Equal(["R1"], Keys(first.Now));

        await fixture.Engine.RefreshAsync(
            r => r.Upsert(fixture.Poco, "reports", (IReadOnlyList<Report>)[new("R4", "Y", "fourth", 4.0), new("R5", "2", "fifth", 5.0)]),
            Ct);
        var next = await maintained.UpdateAsync([], default, fixture.Engine.Version, whole: false, Ct);
        Assert.Equal(["R5"], Keys(next.Now));
    }

    private static string[] Keys(Apache.Arrow.RecordBatch batch) =>
        [.. batch.ToRows().Select(r => Convert.ToString(r[0], CultureInfo.InvariantCulture)!).Order(StringComparer.Ordinal)];

    private sealed class Decisions : IIndeterminateDecisions
    {
        public List<IndeterminateDecision> Seen { get; } = [];

        public bool Throws { get; init; }

        public void Resolved(IndeterminateDecision decision)
        {
            Seen.Add(decision);
            if (Throws)
            {
                throw new InvalidOperationException("the host's logger broke on " + decision.Reason);
            }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private ChalkEngine _engine = null!;

        public ChalkEngine Engine => _engine;

        public PocoSource Poco { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(
            SharedSidecar sidecar, TableEntitlementDescriptor descriptor, ExecutionEngine executor)
        {
            var fixture = new Fixture { Poco = Source(descriptor) };
            fixture._engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
            {
                ContextId = "quarantine",
                Sources = [fixture.Poco],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = executor },
                Functions = registry => registry.AddScalar<string, string>(
                    "boom",
                    static s => s == "second" ? throw new InvalidOperationException($"boom on '{s}'") : s),
            }, Ct);
            return fixture;
        }

        public Task<string[]> RowsAsync(string sql, IIndeterminateDecisions? observer = null) =>
            RowsAsync(sql, observer, out _);

        public Task<string[]> RowsAsync(string sql, IIndeterminateDecisions? observer, out EntitledEngine entitled)
        {
            entitled = _engine.WithEntitlements(indeterminate: observer);
            return RunAsync(entitled, sql);
        }

        public ValueTask DisposeAsync() => _engine.DisposeAsync();

        /// <summary>The statement maintained as a view's is, keyed by its first column.</summary>
        public async Task<MaintainedQuery> MaintainAsync(string sql)
        {
            var prepared = await _engine.WithEntitlements().PrepareAsync(sql, Context, ct: Ct);
            return await prepared.Query.MaintainAsync([], -1, [0], Ct);
        }

        private static RequestContext Context => new()
        {
            Lists = new Dictionary<string, ContextRelation>(StringComparer.Ordinal)
            {
                ["unused"] = new() { Columns = ["id"], Rows = [[1]], ColumnTypes = [ChalkType.Int32()] },
            },
        };

        private async Task<string[]> RunAsync(EntitledEngine entitled, string sql)
        {
            var prepared = await entitled.PrepareAsync(sql, Context, ct: Ct);
            var rows = new List<string>();
            await using var execution = await _engine.ExecuteAsync(prepared.Query, ct: Ct);
            await foreach (var batch in execution.Batches.WithCancellation(Ct))
            {
                using (batch)
                {
                    rows.AddRange(batch.ToRows().Select(r => string.Join("|", r.Select(v => v switch
                    {
                        null => "<null>",
                        double d => d.ToString(CultureInfo.InvariantCulture),
                        _ => v.ToString(),
                    }))));
                }
            }

            return [.. rows];
        }

        private static PocoSource Source(TableEntitlementDescriptor descriptor) =>
            new PocoSourceBuilder("s", "s")
                .AddTable("reports", Reports, t => t.UniqueKey(x => x.ReportId).Keyed(x => x.ReportId).Entitlement(descriptor))
                .AddFunction("boom", f => f.Scalar<string, string>("s").Strict().Leakproof().Client())
                .Build();
    }
}
