using Chalk.Client;

namespace Chalk.Data;

/// <summary>How a <see cref="ChalkDataSource"/> prepares and keeps its commands' statements.</summary>
public sealed record ChalkDataSourceOptions
{
    /// <summary>
    /// How many prepared statements the data source keeps, over every context they are prepared for.
    /// 0 keeps none, so every execution prepares. 256 by default.
    /// </summary>
    public int StatementCacheSize { get; init; } = 256;

    /// <summary>
    /// The options every statement is prepared with: its SQL conformance, function libraries, pushdown
    /// and the rest. <see cref="PrepareOptions.ParameterTypes"/> must be left unset, since each command
    /// declares its own from its parameters.
    /// </summary>
    public PrepareOptions Prepare { get; init; } = new();

    /// <summary>
    /// The canonical form of a caller's context: what a statement is planned for, so that callers whose
    /// canonical contexts are equal share its plan. A connection's
    /// <see cref="ChalkConnection.PreparedFor"/>, when set, is used instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>context =&gt; context</c> plans for the context as it is: callers share when all their values are the
    /// same, and each is given all that an access policy gives them. A host whose contexts also say who a
    /// caller is leaves that open, <c>context =&gt; context.Shape(["user"])</c>, and there is one plan for each
    /// distinct set of entitlements. <c>context =&gt; context.Shape()</c> leaves everything open: one plan for
    /// every caller, which refuses to all of them a column that the policy lets any only aggregate.
    /// </para>
    /// <para>
    /// It may leave names open, and put a list's rows in another order. It cannot change what a caller sees:
    /// each run is given the caller's own values, and a form with any other, or with a name added or left out,
    /// is refused before anything runs. It is asked at each run, so it should be quick.
    /// </para>
    /// <para>
    /// Null, the default, leaves everything open. The SQL Server endpoint's default is the context as it is.
    /// </para>
    /// </remarks>
    public Func<RequestContext, RequestContext>? CanonicalContext { get; init; }
}
