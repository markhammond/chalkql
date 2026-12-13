namespace Chalk.Client;

/// <summary>
/// Whether a prepare asks if its statement is totally ordered, and whether it refuses the statement when
/// it is not (design 86, D385), chosen through <see cref="PrepareOptions.TotalOrdering"/>.
/// </summary>
/// <remarks>
/// <para>
/// SQL leaves some orders unspecified: a <c>LIMIT</c> with no <c>ORDER BY</c>, an <c>ORDER BY</c> with ties,
/// a first row per group with no order, an aggregate such as <c>STRING_AGG</c> with no
/// <c>WITHIN GROUP</c>. Each is answered in whatever order its rows happen to arrive, so its answer can
/// differ from one run to the next: under the same plan, as a database's scans, parallel work and
/// hashing vary, and more so when the plan changes. A statement is totally ordered when it leaves no such
/// order open: its rows are total when the statement and the catalog's declarations fix every row it
/// returns, and its order is total when they also fix the order the rows come in. Floating-point
/// summation is tolerated: a <c>SUM</c> over <c>DOUBLE</c> may differ in its last digits with the order
/// its values were added in.
/// </para>
/// <para>
/// EF Core warns of the commonest case from a LINQ query's shape alone, as
/// <c>RowLimitingOperationWithoutOrderByWarning</c> (a <c>Skip</c> or <c>Take</c> with no <c>OrderBy</c>)
/// and <c>FirstWithoutOrderByAndFilterWarning</c>. The planner decides from the statement and what each
/// source declares instead: it says nothing where a key or a declared order already decides the rows,
/// names an <c>ORDER BY</c> whose keys tie, and covers SQL written by hand as well as SQL EF Core writes.
/// Through ChalkQL's EF Core provider, what <see cref="Report"/> finds is raised in EF Core's own logging
/// too, as <c>ChalkEventId.NotTotallyOrderedWarning</c>, so it reaches <c>LogTo</c>, and
/// <c>ConfigureWarnings</c> can ignore it or make it throw.
/// </para>
/// <para>
/// A twin of the wire's <c>chalk.v1.TotalOrderingPolicy</c>, value for value, as
/// <see cref="PushdownLevel"/> is of its own (ADR 0014).
/// </para>
/// </remarks>
public enum TotalOrderingPolicy
{
    /// <summary>Nothing is computed and nothing changes. The default.</summary>
    Off = 1,

    /// <summary>
    /// Stabilise what a declared order can, then report what is left in
    /// <see cref="PreparedQuery.TotalOrdering"/>. Where a table declares an order that covers a unique
    /// key, an open first row over it is chosen by that order, as if the statement had said
    /// <c>ORDER BY</c>, so asking can change which of the correct rows come back, and can add a sort.
    /// </summary>
    Report = 2,

    /// <summary>
    /// Stabilise, then refuse what is left at prepare, as
    /// <see cref="Chalk.Ir.ChalkErrorCodes.NotTotallyOrdered"/> naming each reason.
    /// </summary>
    Require = 3,
}

/// <summary>The kinds of <see cref="TotalOrderingReason"/>, by the names the planner sends.</summary>
public static class TotalOrderingReasons
{
    /// <summary>A <c>LIMIT</c>, <c>OFFSET</c> or first row with no <c>ORDER BY</c>.</summary>
    public const string UnorderedRowLimit = nameof(UnorderedRowLimit);

    /// <summary>A <c>LIMIT</c>, <c>OFFSET</c> or first row whose <c>ORDER BY</c> ties.</summary>
    public const string TiedRowLimit = nameof(TiedRowLimit);

    /// <summary>
    /// A window function whose value depends on the order among tied rows: <c>ROW_NUMBER</c>,
    /// <c>NTILE</c>, <c>FIRST_VALUE</c>, <c>LAST_VALUE</c>, <c>NTH_VALUE</c>, <c>LAG</c>, <c>LEAD</c>, or
    /// an aggregate over a <c>ROWS</c> frame.
    /// </summary>
    public const string TiedWindow = nameof(TiedWindow);

    /// <summary>An aggregate whose value depends on an order it is not given: <c>STRING_AGG</c>, <c>ARRAY_AGG</c>, <c>ANY_VALUE</c>.</summary>
    public const string UnorderedAggregate = nameof(UnorderedAggregate);

    /// <summary>A result of more than one row with no <c>ORDER BY</c>.</summary>
    public const string UnorderedResult = nameof(UnorderedResult);

    /// <summary>A result whose <c>ORDER BY</c> ties.</summary>
    public const string TiedResult = nameof(TiedResult);
}

/// <summary>One thing that leaves a statement's order open.</summary>
public sealed record TotalOrderingReason
{
    /// <summary>One of <see cref="TotalOrderingReasons"/>, or a kind a newer planner sends.</summary>
    public required string Kind { get; init; }

    /// <summary>The operator, as SQL names it: <c>LIMIT</c>, <c>ROW_NUMBER</c>, <c>ORDER BY</c>.</summary>
    public required string Operator { get; init; }

    /// <summary>The columns involved, by the names the plan gives them; empty where there are none.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];
}

/// <summary>
/// Whether a prepared statement is totally ordered, and what leaves its order open (design 86, D385).
/// About the statement and the catalog, not the plan: a plan swap does not change it.
/// </summary>
public sealed record TotalOrderingAssessment
{
    /// <summary>Whether every row the statement returns is fixed.</summary>
    public required bool Rows { get; init; }

    /// <summary>Whether the order the rows come in is fixed too.</summary>
    public required bool Order { get; init; }

    /// <summary>What leaves either open; empty when the statement is totally ordered.</summary>
    public IReadOnlyList<TotalOrderingReason> Reasons { get; init; } = [];

    /// <summary>Whether the statement is totally ordered: both its rows and their order are fixed.</summary>
    public bool IsTotal => Rows && Order;

    internal static TotalOrderingAssessment FromProto(Rpc.TotalOrdering message) =>
        new()
        {
            Rows = message.RowsTotal,
            Order = message.OrderTotal,
            Reasons =
            [
                .. message.Reasons.Select(r => new TotalOrderingReason
                {
                    Kind = r.Kind,
                    Operator = r.Operator,
                    Columns = [.. r.Columns],
                }),
            ],
        };
}
