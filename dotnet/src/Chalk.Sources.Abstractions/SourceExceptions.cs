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

    /// <summary>The same, with the source's SQLSTATE where its provider's exception doesn't answer with it.</summary>
    internal SourceExecutionException(string sourceId, string subject, Exception? innerException, string? sqlState)
        : this(sourceId, subject, innerException) => SourceState = sqlState;

    public string SourceId { get; }

    /// <summary>What it was doing: a table name for a scan, or the query text for a pushed query.</summary>
    public string Subject { get; }

    /// <summary>What the source's own settings read as the provider's SQLSTATE, or null.</summary>
    internal string? SourceState { get; }

    /// <summary>The database's SQLSTATE where its provider gives one; else ChalkQL's for a source that failed.</summary>
    public override string? SqlState => SourceState ?? base.SqlState;
}

/// <summary>Which time limit stopped a source's query (D397).</summary>
public enum SourceTimeLimit
{
    /// <summary>
    /// ChalkQL's own: the source's <c>SourceOptions.QueryTimeout</c>, or the host's for this engine,
    /// spent waiting on the database (D86, F328).
    /// </summary>
    QueryTimeout,

    /// <summary>
    /// The connection's: the provider's own command timeout, or the database's own statement limit
    /// (PostgreSQL's <c>statement_timeout</c>, MySQL's <c>max_execution_time</c>), which the connection
    /// string or the database sets, not ChalkQL.
    /// </summary>
    Connection,
}

/// <summary>
/// A time limit stopped a source's query: ChalkQL's own <c>SourceOptions.QueryTimeout</c>, or one the
/// connection or the database enforced (D86, F328, D397); <see cref="Limit"/> says which. Distinct
/// from <see cref="OperationCanceledException"/>, which is the caller changing their mind: this one
/// is the source being too slow for a limit.
/// </summary>
public sealed class SourceTimeoutException : ChalkException
{
    /// <summary>ChalkQL's own limit, spent while reading: what every caller before D397 meant.</summary>
    public SourceTimeoutException(string sourceId, string subject, TimeSpan timeout, Exception? innerException)
        : this(sourceId, subject, SourceTimeLimit.QueryTimeout, timeout, whileOpening: false, innerException)
    {
    }

    public SourceTimeoutException(
        string sourceId,
        string subject,
        SourceTimeLimit limit,
        TimeSpan? timeout,
        bool whileOpening,
        Exception? innerException = null)
        : base(ChalkErrorCodes.SourceTimeout, Describe(sourceId, subject, limit, timeout, whileOpening), innerException)
    {
        SourceId = sourceId;
        Subject = subject;
        Limit = limit;
        Timeout = timeout;
        WhileOpening = whileOpening;
    }

    public string SourceId { get; }

    public string Subject { get; }

    /// <summary>Which limit stopped the query.</summary>
    public SourceTimeLimit Limit { get; }

    /// <summary>
    /// ChalkQL's own limit for the query: what <see cref="SourceTimeLimit.QueryTimeout"/> spent, or,
    /// for <see cref="SourceTimeLimit.Connection"/>, the one it had besides, <c>null</c> when it left
    /// the limit to the connection.
    /// </summary>
    public TimeSpan? Timeout { get; }

    /// <summary>The time ran out opening a connection, as when a pool has none free, not reading.</summary>
    public bool WhileOpening { get; }

    private static string Describe(
        string sourceId, string subject, SourceTimeLimit limit, TimeSpan? timeout, bool whileOpening)
    {
        var doing = whileOpening ? $"opening a connection to run {subject}" : $"running {subject}";
        return limit == SourceTimeLimit.Connection
            ? $"Source '{sourceId}' was stopped by a time limit of its connection while {doing}: the "
              + "provider's command timeout or the database's own statement limit, which the connection "
              + "string or the database sets, not ChalkQL."
            : $"Source '{sourceId}' did not answer within {timeout?.TotalSeconds:0.###}s while {doing}. "
              + "Raise SourceOptions.QueryTimeout, set it to null to leave the limit to the connection, or "
              + "set Timeout.InfiniteTimeSpan to wait indefinitely.";
    }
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

    private InvalidUtf8Exception(string message, string subject, long row)
        : base(ChalkErrorCodes.InvalidUtf8, message)
    {
        Subject = subject;
        Row = row;
    }

    /// <summary>
    /// A statement's cast of bytes that are no text (D416). It names no byte of the value, which a
    /// policy may hide.
    /// </summary>
    internal static InvalidUtf8Exception OfCast(long row) => new(
        "A CAST of a binary value to text met bytes that are not valid UTF-8. To get NULL for such a "
        + "value instead of this error, write SAFE_CAST in place of CAST and prepare the statement with "
        + "Libraries = [SqlLibrary.BigQuery], or TRY_CAST with Libraries = [SqlLibrary.Mssql].",
        "a CAST of a binary value to text",
        row)
    {
        IsCast = true,
    };

    /// <summary>
    /// Whether a statement's or a policy's cast met them, as a text that is no number meets a cast to
    /// one, rather than a source or a function that gave a STRING column what is no text.
    /// </summary>
    internal bool IsCast { get; private init; }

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

