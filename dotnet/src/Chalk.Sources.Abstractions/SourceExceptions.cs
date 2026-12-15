namespace Chalk.Sources;

/// <summary>
/// Valid IR that this executor cannot run yet — a node kind, function or type combination outside
/// what this build implements. Distinct from <c>InvalidPlanException</c>, which means the plan is
/// malformed. Raised at plan compilation, never mid-stream.
/// </summary>
public sealed class UnsupportedFeatureException : ChalkException
{
    /// <summary>
    /// An operation this executor or source does not run: <see cref="ChalkErrorCodes.UnsupportedOperator"/>.
    /// </summary>
    public UnsupportedFeatureException(string feature, string detail)
        : this(ChalkErrorCodes.UnsupportedOperator, feature, detail)
    {
    }

    /// <summary>The same, with the code of the rule it meets: an unsupported function, type or cast, say.</summary>
    public UnsupportedFeatureException(string code, string feature, string detail)
        : base(code, $"Unsupported in this build: {feature}. {detail}")
    {
        Feature = feature;
    }

    /// <summary>What is unsupported, e.g. <c>HashJoin</c> or <c>LIKE(STRING, STRING) with a non-constant pattern</c>.</summary>
    public string Feature { get; }
}

/// <summary>
/// The plan was made against a different catalog than the one the engine holds. A stale plan run
/// against a changed schema is a wrong-answer bug, so this is checked before every execution.
/// </summary>
public sealed class StalePlanException : ChalkException
{
    public StalePlanException(string planContextId, long planEpoch, string liveContextId, long liveEpoch)
        : this(planContextId, planEpoch, liveContextId, liveEpoch, table: null)
    {
    }

    /// <summary>
    /// The same, naming the table whose shape moved (D271 (d)). Staleness is per table since D271:
    /// a plan is stale when a table <em>it reads</em> changed shape, and the one that did is what a
    /// host wants to see in the message.
    /// </summary>
    public StalePlanException(
        string planContextId, long planEpoch, string liveContextId, long liveEpoch, string? table)
        : base(
            ChalkErrorCodes.StalePlan,
            table is null
                ? $"The plan was made against catalog ({planContextId}, epoch {planEpoch}) but the engine now holds "
                    + $"({liveContextId}, epoch {liveEpoch}). Re-prepare the query against the current catalog."
                : $"The plan reads '{table}', whose shape has changed since it was planned at epoch "
                    + $"{planEpoch} (the engine is now at epoch {liveEpoch}). Re-prepare the query "
                    + "against the current catalog.")
    {
        PlanContextId = planContextId;
        PlanEpoch = planEpoch;
        LiveContextId = liveContextId;
        LiveEpoch = liveEpoch;
        Table = table;
    }

    public string PlanContextId { get; }

    public long PlanEpoch { get; }

    public string LiveContextId { get; }

    public long LiveEpoch { get; }

    /// <summary>
    /// The table whose shape moved, as <c>schema.table</c>, or null when the plan belongs to another
    /// catalog altogether and no single table is to blame (D271 (d)).
    /// </summary>
    public string? Table { get; }
}

/// <summary>Something went wrong while running a plan. Carries the plan digest and the failing operator's path.</summary>
public sealed class ExecutionException : ChalkException
{
    /// <summary>An operator that failed while the query ran: <see cref="ChalkErrorCodes.ExecutionFailed"/>.</summary>
    public ExecutionException(ulong planDigest, string operatorPath, string detail)
        : this(ChalkErrorCodes.ExecutionFailed, planDigest, operatorPath, detail, innerException: null)
    {
    }

    /// <summary>The same, wrapping the failure: <see cref="ChalkErrorCodes.ExecutionFailed"/>.</summary>
    public ExecutionException(ulong planDigest, string operatorPath, string detail, Exception? innerException)
        : this(ChalkErrorCodes.ExecutionFailed, planDigest, operatorPath, detail, innerException)
    {
    }

    /// <summary>The same, with the code of the rule it meets: a context the execution did not bind, say.</summary>
    public ExecutionException(
        string code, ulong planDigest, string operatorPath, string detail, Exception? innerException)
        : base(code, $"Execution failed at {operatorPath} (plan {planDigest:x16}): {detail}", innerException)
    {
        PlanDigest = planDigest;
        OperatorPath = operatorPath;
    }

    public ulong PlanDigest { get; }

    /// <summary>The operator's position in the plan, e.g. <c>root/HashAggregate/Filter/Read</c>.</summary>
    public string OperatorPath { get; }
}

/// <summary>
/// A source broke the batch protocol: a batch whose schema does not match the one it was asked for,
/// a pushed filter it never declared, or a projection it did not honour.
/// </summary>
public sealed class SourceContractException : ChalkException
{
    /// <summary>A source that answered outside its contract: <see cref="ChalkErrorCodes.SourceContract"/>.</summary>
    public SourceContractException(string sourceId, string table, string detail)
        : this(ChalkErrorCodes.SourceContract, sourceId, table, detail)
    {
    }

    /// <summary>The same, with the code of the rule it meets: a refresh that does not fit its source, say.</summary>
    public SourceContractException(string code, string sourceId, string table, string detail)
        : base(code, $"Source '{sourceId}' broke the scan contract for table '{table}': {detail}")
    {
        SourceId = sourceId;
        Table = table;
    }

    public string SourceId { get; }

    public string Table { get; }
}

/// <summary>
/// A source failed while running a query or a scan (D86, §4). Every provider exception an adapter
/// meets is wrapped in this, so a failure names the source and what it was doing rather than
/// arriving as an <c>SqliteException</c> from somewhere in a pipeline.
/// </summary>
/// <remarks>
/// A faulted execution surfaces nothing partial: the enumerator throws instead of yielding, the
/// arena is returned, and <c>QueryExecution.Stats</c> records what had been fetched when the fault
/// happened.
/// </remarks>
public sealed class SourceExecutionException : ChalkException
{
    public SourceExecutionException(string sourceId, string subject, Exception? innerException = null)
        : base(
            ChalkErrorCodes.SourceFailed,
            innerException is null
                ? $"Source '{sourceId}' failed running {subject}."
                : $"Source '{sourceId}' failed running {subject}: {innerException.GetType().Name}: {innerException.Message}",
            innerException)
    {
        SourceId = sourceId;
        Subject = subject;
    }

    public string SourceId { get; }

    /// <summary>What it was doing: a table name for a scan, or the query text for a pushed query.</summary>
    public string Subject { get; }
}

/// <summary>
/// A source waited on its database longer than its <c>SourceOptions.QueryTimeout</c> (D86, F328). Distinct from
/// <see cref="OperationCanceledException"/>, which is the caller changing their mind: this one is
/// the source being too slow, and it names how long it was given.
/// </summary>
public sealed class SourceTimeoutException : ChalkException
{
    public SourceTimeoutException(string sourceId, string subject, TimeSpan timeout, Exception? innerException = null)
        : base(
            ChalkErrorCodes.SourceTimeout,
            $"Source '{sourceId}' did not answer within {timeout.TotalSeconds:0.###}s while running {subject}. "
            + "Raise SourceOptions.QueryTimeout, or Timeout.InfiniteTimeSpan to wait indefinitely.",
            innerException)
    {
        SourceId = sourceId;
        Subject = subject;
        Timeout = timeout;
    }

    public string SourceId { get; }

    public string Subject { get; }

    public TimeSpan Timeout { get; }
}

/// <summary>
/// Bytes that were about to become a STRING column's value are not valid UTF-8 (D144,
/// <c>docs/design/24-zero-gc.md</c> §2).
/// </summary>
/// <remarks>
/// <para>
/// Raised exactly where bytes <em>enter</em> a column — a POCO chunk writer reading a
/// <see cref="Utf8String"/> property, a Tier 1 delegate returning one — so an Arrow buffer never
/// holds invalid UTF-8 and every reader downstream may take validity for granted. A value coming out
/// of a column is valid by construction and is never re-checked.
/// </para>
/// <para>
/// A <see cref="Utf8String"/> is bytes: nothing validates when one is constructed, because a host
/// that already holds UTF-8 should not pay to prove it twice. This is the one boundary that does.
/// </para>
/// </remarks>
public sealed class InvalidUtf8Exception : ChalkException
{
    public InvalidUtf8Exception(string subject, long row)
        : base(
            ChalkErrorCodes.InvalidUtf8,
            $"{subject} is not valid UTF-8 at row {row}. A Utf8String holds UTF-8 bytes with "
            + "ordinal semantics; bytes that are not UTF-8 are refused where they enter a column, so "
            + "that no reader downstream has to check. Encode the value, or declare the member "
            + "BINARY (byte[] or ReadOnlyMemory<byte>) if it is not text.")
    {
        Subject = subject;
        Row = row;
    }

    /// <summary>What was being written — a column, or a function's result.</summary>
    public string Subject { get; }

    /// <summary>The row within the chunk or batch being written.</summary>
    public long Row { get; }
}

/// <summary>
/// An access policy met data it could not decide for a row, and the statement's result is withheld
/// (F302, design 82): a condition or a mask of the policy, or a source running one, could not be
/// evaluated for a row, where that could not be settled closed without withholding the result.
/// Nothing in ChalkQL failed. The reason is not reported, as it could quote a value the policy hides;
/// a host that registered an observer of indeterminate decisions is handed it there, under the same
/// <see cref="CorrelationId"/>.
/// </summary>
public sealed class PolicyIndeterminateException : ChalkException
{
    /// <summary>A withheld result: <see cref="ChalkErrorCodes.PolicyIndeterminate"/>.</summary>
    public PolicyIndeterminateException(string tables, Guid correlationId, string? sqlState)
        : base(
            ChalkErrorCodes.PolicyIndeterminate,
            $"The policy on {tables} could not reach a decision for a row, so its result is withheld. "
            + "The reason is not reported, as it could quote a value the policy hides. "
            + $"Correlation {correlationId}.")
    {
        Tables = tables;
        CorrelationId = correlationId;
        _sourceState = sqlState;
    }

    private readonly string? _sourceState;

    /// <summary>The entitled tables whose policy reached no decision, <c>schema.table</c>.</summary>
    public string Tables { get; }

    /// <summary>The execution's, shared with every decision a host's observer is handed for it.</summary>
    public Guid CorrelationId { get; }

    /// <summary>
    /// The source's error class where a source raised and its provider gives one; else
    /// <c>42501</c>, as every access refusal answers (D380). It is the
    /// <see cref="System.Data.Common.DbException.SqlState"/> every ADO.NET error carries (D379).
    /// </summary>
    public override string? SqlState => _sourceState ?? base.SqlState;
}

