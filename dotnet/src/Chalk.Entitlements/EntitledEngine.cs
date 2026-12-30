using Chalk.Client;

namespace Chalk.Entitlements;

/// <summary>
/// The one way to attach a policy to an engine
/// (<c>docs/design/29-entitlements-as-a-wrapper.md</c> §3, D213).
/// </summary>
public static class ChalkEngineEntitlements
{
    /// <summary>
    /// Wraps an engine so every statement prepared through the wrapper carries these entitlement
    /// options, and every prepared query hands back what the policy did.
    /// </summary>
    /// <param name="engine">The engine to wrap. It is not modified, and is still usable directly.</param>
    /// <param name="options">
    /// What this host wants done with entitled columns it cannot disclose, and with stars over
    /// entitled tables (§6). Every default is what a statement gets when nothing is said.
    /// </param>
    /// <param name="audit">
    /// A host's observer of entitled executions (D157, D205). Null — the default — raises nothing
    /// and builds nothing: no audit event unless subscribed (§0).
    /// </param>
    /// <param name="indeterminate">
    /// A host's observer of the policy's indeterminate decisions, handed each with its reason (F302,
    /// design 82). Null — the default — builds no reason and keeps nothing.
    /// </param>
    public static EntitledEngine WithEntitlements(
        this ChalkEngine engine,
        EntitlementsOptions? options = null,
        IEntitlementsAudit? audit = null,
        IIndeterminateDecisions? indeterminate = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return new EntitledEngine(engine, options ?? new EntitlementsOptions(), audit, indeterminate);
    }
}

/// <summary>
/// An engine with a policy on it: prepare through this and every request carries the options as an
/// extension, and every answer carries the report back (D212, D213).
/// </summary>
/// <remarks>
/// Engine-shaped rather than an <c>IChalkEngine</c> implementation, because the thing being wrapped
/// is one method and one answer: <see cref="PrepareAsync"/> attaches, <see cref="EntitledQuery"/>
/// exposes. Everything else — executing, refreshing the catalog, the arena pool — is the engine's
/// own and is reached through <see cref="Engine"/>, which is the same object a host that never
/// referenced this package would have.
/// </remarks>
public sealed class EntitledEngine
{
    private readonly IEntitlementsAudit? _audit;
    private readonly IIndeterminateDecisions? _indeterminate;
    private long _observerFaults;
    private Type? _lastObserverFault;

    internal EntitledEngine(
        ChalkEngine engine,
        EntitlementsOptions options,
        IEntitlementsAudit? audit,
        IIndeterminateDecisions? indeterminate = null)
    {
        Engine = engine;
        Options = options;
        _audit = audit;
        _indeterminate = indeterminate;
    }

    /// <summary>
    /// How many times the observer of indeterminate decisions threw (F302, design 82). Its exceptions do
    /// not propagate, since a broken logger must not fail a statement that would have answered, and are
    /// never surfaced, since one could quote the reason it was handed; they are counted here.
    /// </summary>
    public long IndeterminateObserverFaults => Interlocked.Read(ref _observerFaults);

    /// <summary>The type of the last exception the observer threw, never its message; null if none.</summary>
    public Type? LastIndeterminateObserverFault => Volatile.Read(ref _lastObserverFault);

    /// <summary>What a query through this engine hands its execution's indeterminate decisions to; null where nothing listens.</summary>
    internal IIndeterminateDecisions? Indeterminate => _indeterminate;

    /// <summary>Hands one decision to the observer, counting what it throws rather than letting it through.</summary>
    internal void Resolved(IndeterminateDecision decision)
    {
        try
        {
            _indeterminate?.Resolved(decision);
        }
        catch (Exception fault)
        {
            Interlocked.Increment(ref _observerFaults);
            Volatile.Write(ref _lastObserverFault, fault.GetType());
        }
    }

    /// <summary>The engine underneath. Execution, catalog refresh and everything else go through it.</summary>
    public ChalkEngine Engine { get; }

    /// <summary>The options every prepare through this wrapper attaches.</summary>
    public EntitlementsOptions Options { get; }

    /// <summary>
    /// Plans and compiles a statement with this policy and these bound values, and returns what the
    /// policy did to it.
    /// </summary>
    public async ValueTask<EntitledQuery> PrepareAsync(
        string sql,
        RequestContext? context = null,
        PrepareOptions? options = null,
        CancellationToken ct = default)
    {
        var prepared = await Engine
            .PrepareAsync(sql, context, With(options), ct)
            .ConfigureAwait(false);
        return new EntitledQuery(this, sql, prepared, options, _audit);
    }

    /// <summary>
    /// A statement prepared again in a view's place, as <see cref="PrepareAsync"/> prepares it, for
    /// <paramref name="reason"/> (D361).
    /// </summary>
    internal async ValueTask<EntitledQuery> PrepareAgainAsync(
        string sql, RequestContext? context, PrepareOptions? options, PrepareReason reason, CancellationToken ct)
    {
        var prepared = await Engine
            .PrepareAgainAsync(sql, context, With(options), reason, ct)
            .ConfigureAwait(false);
        return new EntitledQuery(this, sql, prepared, options, _audit);
    }

    /// <summary>
    /// What this principal's policy resolves to for a statement, without executing it and without
    /// the caller needing a plan (<c>docs/design/16-entitlements.md</c> §3.12, D207).
    /// </summary>
    /// <remarks>
    /// Per entitled table the folded row predicate as SQL text, whether it reached the source and
    /// which of its conjuncts stayed local; per column the folded disclosure — a constant name where
    /// the fold settled it, and the folded rule conditions where it varies by row — the mask, the
    /// stand-in and the group-size floor. It is computed by the same pass that enforces the policy,
    /// from the same folded expressions, so it cannot drift from what runs: that is the whole of its
    /// value as an oracle.
    /// </remarks>
    public async ValueTask<EntitlementsExplanation> ExplainAsync(
        string sql,
        RequestContext? context = null,
        PrepareOptions? options = null,
        CancellationToken ct = default)
    {
        var extensions = await Engine
            .PlanExtensionsAsync(sql, context, With(options, explain: true), ct)
            .ConfigureAwait(false);
        return Disclosures.Explanation(Disclosures.Find<Rpc.EntitlementsExplain>(extensions), Engine.Catalog);
    }

    /// <summary>
    /// The host's options with this engine's extension appended: a <c>with</c> over the record, so a
    /// prepare option added later is carried without anyone remembering to copy it (F141).
    /// </summary>
    private PrepareOptions With(PrepareOptions? options, bool explain = false)
    {
        options ??= new PrepareOptions();
        return options with { Extensions = [.. options.Extensions, Options.ToProto(explain)] };
    }
}

/// <summary>
/// A prepared statement and what the policy did to it (§3.12). Executes through the engine like any
/// other: <c>engine.ExecuteAsync(entitled, …)</c> takes it directly.
/// </summary>
public sealed class EntitledQuery
{
    private readonly EntitledEngine _engine;
    private readonly string _sql;
    private readonly PrepareOptions? _options;

    private readonly IEntitlementsAudit? _audit;

    internal EntitledQuery(
        EntitledEngine engine,
        string sql,
        PreparedQuery prepared,
        PrepareOptions? options,
        IEntitlementsAudit? audit)
    {
        _engine = engine;
        _sql = sql;
        _options = options;
        _audit = audit;
        Query = prepared;
        _reported = prepared.Extension<Rpc.EntitlementsReport>();
        Entitlements = Disclosures.Report(prepared, engine.Engine.Catalog);

        // The plan against the report (I-IR-E's last clause, §3.10, D201). The core validated
        // everything its own catalog can answer for before it compiled; this is the clause that
        // needs the report, so the package that has the report is the one that asks for it (D213).
        Validate(prepared.Plan, _reported);

        // `chalk.disclosure` on every field that discloses anything but the value itself, the audit
        // event before each execution, and the same check on every plan the statement takes after
        // this one. All through the one seam the core keeps for an extension; a plan with nothing to
        // say leaves the compiler's own schema by reference.
        prepared.Decorate(
            schema => Disclosures.Decorate(schema, Entitlements.Columns),
            audit is null || Entitlements.Tables.Count == 0 ? null : run => Audit(audit, run),
            Check,
            PrepareAgainAsync,
            engine.Indeterminate is null || Entitlements.Tables.Count == 0 ? null : Indeterminate);
    }

    /// <summary>
    /// This statement prepared again in a view's place (D361): a table it reads changed shape, or its
    /// plan drifted past what the background plans again. Through the policy, with the context it was
    /// prepared with, so that the new statement is labelled, audited and checked as this one is.
    /// </summary>
    private async ValueTask<PreparedQuery> PrepareAgainAsync(PrepareReason reason, CancellationToken ct)
    {
        var again = await _engine.PrepareAgainAsync(_sql, Query.Context, _options, reason, ct).ConfigureAwait(false);
        return again.Query;
    }

    /// <summary>The report the planner sent with the plan this statement was prepared with.</summary>
    private readonly Rpc.EntitlementsReport? _reported;

    /// <summary>
    /// A plan this statement takes after its prepare, checked as the prepare's was (design 69 §4): one
    /// for another length of a list parameter, at its first execution, or one a background run made.
    /// It must come with the report this statement holds, which its labels and its audit describe, and
    /// keep it. Throws to refuse it: the execution is then refused, or the background plan not taken.
    /// </summary>
    private void Check(PlanResult candidate)
    {
        var reported = Disclosures.Find<Rpc.EntitlementsReport>(candidate.Extensions);
        if (Disclosures.Difference(_reported, reported) is { } difference)
        {
            throw new Chalk.Ir.InvalidPlanException(
                ChalkErrorCodes.PlanBreaksEntitlements,
                "I-IR-E",
                "plan",
                $"a plan this statement took after its prepare came with another entitlements report: {difference}");
        }

        Validate(candidate.Plan, reported);
    }

    /// <summary>I-IR-E's last clause: <paramref name="plan"/> against the report it came with.</summary>
    private void Validate(Chalk.Ir.Plan plan, Rpc.EntitlementsReport? reported)
    {
        if (Entitlements.Tables.Count == 0)
        {
            return;
        }

        Chalk.Ir.PlanValidator.Validate(
            plan,
            new Chalk.Ir.PlanValidationOptions
            {
                EntitledTables = _engine.Engine.EntitledColumnCount,
                PopulationAggregates = _engine.Engine.IsPopulationAggregate,
                ReportedDisclosures = Disclosures.Outcomes(reported),
                ReportedDescriptorHashes = DescriptorHashOf,
                NestingLimit = _engine.Engine.PlanNestingLimit,
            });
    }

    /// <summary>
    /// The descriptor hash the report names for one table, or null where it names none (D231).
    /// </summary>
    /// <remarks>
    /// The read carries the hash of the descriptor it was compiled under and the digest covers it,
    /// so a changed policy is a different plan by construction; this is the client asking that the
    /// plan in its hand and the report beside it speak about the same one.
    /// </remarks>
    private string? DescriptorHashOf(Chalk.Ir.TableRef table)
    {
        // Keyed by (schema, table), and the schema is checked first. Two sources may hold a table
        // of one name under one policy, each with its own descriptor, so a match on the bare name
        // would hand the first one's hash to the second one's read — and the check this feeds is
        // exactly the one that says the plan and the report speak about the same descriptor (D231).
        foreach (var reported in Entitlements.Tables)
        {
            if (string.Equals(reported.Schema, table.Schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(reported.Table, table.Table, StringComparison.OrdinalIgnoreCase))
            {
                return reported.DescriptorHash;
            }
        }

        // A report that names no schema at all is one this client did not plan against a catalog
        // that could tell two of them apart; the bare name is then all there is, and it is enough.
        foreach (var reported in Entitlements.Tables)
        {
            if (reported.Schema.Length == 0
                && string.Equals(reported.Table, table.Table, StringComparison.OrdinalIgnoreCase))
            {
                return reported.DescriptorHash;
            }
        }

        return null;
    }

    /// <summary>The prepared statement itself.</summary>
    public PreparedQuery Query { get; }

    /// <summary>What the entitlement rewrite did (§3.12).</summary>
    public EntitlementsReport Entitlements { get; }

    /// <summary>
    /// One per output column, in order, with what it discloses. Every column reads
    /// <see cref="ReportedDisclosure.Full"/> for a plan over a catalog without entitlements.
    /// </summary>
    public IReadOnlyList<EntitledColumn> Columns => Entitlements.Columns;

    /// <summary>The plan for the shape prepared at prepare time.</summary>
    public Chalk.Ir.Plan Plan => Query.Plan;

    public ulong PlanDigest => Query.PlanDigest;

    /// <summary>The Arrow schema every produced batch matches, disclosure metadata and all.</summary>
    public Apache.Arrow.Schema OutputSchema => Query.OutputSchema;

    /// <summary>What the policy resolved to for this statement, in the policy's own terms (D207).</summary>
    public ValueTask<EntitlementsExplanation> ExplainAsync(CancellationToken ct = default) =>
        _engine.ExplainAsync(_sql, Query.Context, _options, ct);

    /// <summary>
    /// This statement planned again with <paramref name="more"/>'s bindings folded into what this
    /// plan left open, and the policy's answer for the narrower plan (§2.1, D233).
    /// </summary>
    /// <remarks>
    /// The narrowed plan is identical to preparing with the union of the two bindings from the
    /// start, and so is the report beside it: what the fold settles is settled, and every label the
    /// narrowing turns from <c>PerRow</c> into a constant is one the folded plan would have carried
    /// too. A value this plan already folded is refused naming it.
    /// </remarks>
    public async ValueTask<EntitledQuery> NarrowAsync(
        RequestContext more, CancellationToken ct = default)
    {
        var narrowed = await Query.NarrowAsync(more, ct).ConfigureAwait(false);
        return new EntitledQuery(_engine, _sql, narrowed, _options, _audit);
    }

    /// <summary>So an entitled query goes wherever a prepared one does.</summary>
    public static implicit operator PreparedQuery(EntitledQuery entitled)
    {
        ArgumentNullException.ThrowIfNull(entitled);
        return entitled.Query;
    }

    /// <summary>The same, spelled out for a language that has no implicit conversions.</summary>
    public PreparedQuery ToPreparedQuery() => Query;

    /// <summary>
    /// One event per execution, and per update of a standing view, before anything runs (D157, D205,
    /// D361). It carries what identifies the policy and the request and never a context value: the
    /// digest, the descriptor hashes, the row counts of the bound lists, the host's own purpose and
    /// actor, and a view's version.
    /// </summary>
    /// <remarks>
    /// The request is the run's: its context is the one it runs with — the one it binds, for a plan
    /// prepared with shapes, or the one it was prepared with, for a plan that folded its values. Read
    /// off the prepared query instead, a plan prepared once for a shape and run for many principals
    /// was audited with the preparer's purpose and actor, and with every list it binds at execution
    /// counted as empty (F166).
    /// </remarks>
    /// <summary>
    /// An execution's indeterminate decisions, each handed to the engine's observer with what identifies
    /// the run, as the audit does (F302, design 82).
    /// </summary>
    private void Indeterminate(StatementRun run, IReadOnlyList<IndeterminateHeard> records)
    {
        var context = run.Context;
        var trace = System.Diagnostics.Activity.Current?.TraceId.ToString();
        foreach (var record in records)
        {
            var named = record.Tables.Split(", ", StringSplitOptions.RemoveEmptyEntries);
            var hashes = named
                .Select(t => Entitlements.Tables.FirstOrDefault(r => $"{r.Schema}.{r.Table}" == t)?.DescriptorHash ?? "")
                .ToList();
            _engine.Resolved(new IndeterminateDecision
            {
                CorrelationId = record.CorrelationId,
                TraceId = trace,
                PlanDigest = run.PlanDigest,
                Tables = record.Tables,
                DescriptorHashes = hashes,
                At = record.AtSource ? IndeterminateAt.Source : IndeterminateAt.ChalkQL,
                SqlState = record.SqlState,
                Resolution = record.Settled switch
                {
                    IndeterminateSettled.RowsNotAdmitted => ClosedResolution.RowsNotAdmitted,
                    IndeterminateSettled.RuleNotApplied => ClosedResolution.RuleNotApplied,
                    IndeterminateSettled.EvaluatedHere => ClosedResolution.EvaluatedHere,
                    _ => ClosedResolution.StatementWithheld,
                },
                Occurrences = record.Occurrences,
                Reason = record.Reason,
                Cause = record.Cause,
                Purpose = context?.Purpose ?? "",
                Actor = context?.Actor ?? "",
                Version = run.Version,
            });
        }
    }

    private void Audit(IEntitlementsAudit observer, StatementRun run)
    {
        var context = run.Context;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (context is not null)
        {
            foreach (var (name, list) in context.Lists)
            {
                counts[name] = list.Rows.Count;
            }

            foreach (var (name, relation) in context.Relations)
            {
                counts[name] = relation.Rows.Count;
            }
        }

        observer.Executed(new EntitlementsAuditEvent
        {
            PlanDigest = run.PlanDigest,
            DescriptorHashes = Entitlements.DescriptorHashes,
            Tables = Entitlements.Tables,
            ContextListRowCounts = counts,
            Purpose = context?.Purpose ?? "",
            Actor = context?.Actor ?? "",
            Version = run.Version,
        });
    }
}
