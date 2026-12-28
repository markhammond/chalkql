using System.Collections.Frozen;

namespace Chalk;

/// <summary>
/// The SQLSTATE each <see cref="ChalkErrorCodes"/> code answers as
/// <see cref="System.Data.Common.DbException.SqlState"/>: the SQL standard's where it has one, and
/// PostgreSQL's where it does not, since ADO.NET tools and retry policies, and OpenTelemetry's
/// <c>db.response.status_code</c>, read a database's error class there (D380).
/// </summary>
/// <remarks>
/// <para>
/// One SQLSTATE per code. A host that branches on a class reads its first two characters: <c>42</c> for
/// the statement or access, <c>22</c> for a value, <c>57</c> for a cancellation, <c>08</c> for the
/// planner's connection. Every access refusal is <c>42501</c>, while the code says which rule. The
/// glossary, <c>docs/errors.md</c>, lists each code's SQLSTATE beside it.
/// </para>
/// <para>
/// A SQLSTATE is part of the contract once released: a host may branch on it, so changing one is a
/// breaking change.
/// </para>
/// </remarks>
public static class ChalkSqlStates
{
    private static readonly FrozenDictionary<string, string> ByCode = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Catalog declarations.
        [ChalkErrorCodes.EmptyName] = "42602",
        [ChalkErrorCodes.DuplicateName] = "42710",
        [ChalkErrorCodes.UnknownName] = "42704",
        [ChalkErrorCodes.ColumnIndexOutOfRange] = "42P10",
        [ChalkErrorCodes.ReservedName] = "42939",
        [ChalkErrorCodes.ValueOutOfRange] = "22003",
        [ChalkErrorCodes.TypeMismatch] = "42804",
        [ChalkErrorCodes.UnsupportedType] = "0A000",
        [ChalkErrorCodes.NotAUniqueKey] = "42830",
        [ChalkErrorCodes.IncompleteDeclaration] = "42P17",
        [ChalkErrorCodes.InvalidIndex] = "42P17",
        [ChalkErrorCodes.InvalidForeignKey] = "42830",
        [ChalkErrorCodes.InvalidPartitioning] = "42P16",
        [ChalkErrorCodes.InvalidNativeQuery] = "42P17",
        [ChalkErrorCodes.InvalidFunction] = "42P13",
        [ChalkErrorCodes.InvalidCapabilities] = "42P17",
        [ChalkErrorCodes.InvalidJoinPolicy] = "42P17",
        [ChalkErrorCodes.InvalidZone] = "42P17",
        // Entitlement declarations.
        [ChalkErrorCodes.InvalidEntitlement] = "42P17",
        [ChalkErrorCodes.MaskReadsProtectedColumn] = "42P17",
        [ChalkErrorCodes.MissingEntitlement] = "42P17",
        // Tenancy policy.
        [ChalkErrorCodes.InvalidPolicy] = "42P17",
        [ChalkErrorCodes.InvalidTenancyPath] = "42P17",
        [ChalkErrorCodes.VisibilityCycle] = "42P19",
        [ChalkErrorCodes.ProtectedBridgeKey] = "42P17",
        [ChalkErrorCodes.InvalidAccessRule] = "42P17",
        [ChalkErrorCodes.UnansweredCombination] = "42P17",
        [ChalkErrorCodes.ConfinementUnavailable] = "42P17",
        [ChalkErrorCodes.ParentVisibilityLeavesRoleOut] = "42P17",
        // Principals and grants.
        [ChalkErrorCodes.InvalidGrant] = "28000",
        [ChalkErrorCodes.UndeclaredCombination] = "28000",
        // Request context and parameters.
        [ChalkErrorCodes.ContextRequired] = "28000",
        [ChalkErrorCodes.InvalidContext] = "22023",
        [ChalkErrorCodes.ParameterBinding] = "22023",
        // Statements.
        [ChalkErrorCodes.SqlSyntax] = "42601",
        [ChalkErrorCodes.SqlValidation] = "42000",
        [ChalkErrorCodes.UnsupportedStatement] = "0A000",
        [ChalkErrorCodes.UnsupportedSql] = "0A000",
        [ChalkErrorCodes.UnsupportedFunction] = "0A000",
        [ChalkErrorCodes.UnsupportedCast] = "42846",
        [ChalkErrorCodes.IncomparableType] = "42804",
        [ChalkErrorCodes.NonConstantArgument] = "0A000",
        [ChalkErrorCodes.CrossSourceJoinRefused] = "54000",
        [ChalkErrorCodes.NotTotallyOrdered] = "0A000",
        [ChalkErrorCodes.PlanningAborted] = "57014",
        [ChalkErrorCodes.PlanTooDeep] = "54001",
        // Entitlement refusals.
        [ChalkErrorCodes.PopulationOnly] = "42501",
        [ChalkErrorCodes.Statistical] = "42501",
        [ChalkErrorCodes.Redacted] = "42501",
        [ChalkErrorCodes.Star] = "42501",
        [ChalkErrorCodes.NoVisibleRows] = "42501",
        [ChalkErrorCodes.PushdownRequired] = "42501",
        [ChalkErrorCodes.EntitlementBinding] = "42501",
        [ChalkErrorCodes.DisclosureNameCollision] = "42701",
        // Execution.
        [ChalkErrorCodes.UnknownSource] = "42704",
        [ChalkErrorCodes.UnsupportedOperator] = "0A000",
        [ChalkErrorCodes.UserFunctionContract] = "39000",
        [ChalkErrorCodes.UserFunctionUnavailable] = "42883",
        [ChalkErrorCodes.InvalidUtf8] = "22021",
        [ChalkErrorCodes.MemoryBudgetExceeded] = "53200",
        [ChalkErrorCodes.BatchLifetime] = "55000",
        [ChalkErrorCodes.ExecutionFailed] = "38000",
        [ChalkErrorCodes.CommandTimeout] = "57014",
        [ChalkErrorCodes.PolicyIndeterminate] = "42501",
        // Sources.
        [ChalkErrorCodes.SourceContract] = "HV000",
        [ChalkErrorCodes.SourceRefresh] = "22023",
        [ChalkErrorCodes.DeclarationNotHeld] = "23000",
        [ChalkErrorCodes.SourceFailed] = "HV000",
        [ChalkErrorCodes.SourceTimeout] = "57014",
        [ChalkErrorCodes.StalePlan] = "0A000",
        [ChalkErrorCodes.ConformanceFailed] = "HV000",
        // Standing views.
        [ChalkErrorCodes.ClockRequired] = "55000",
        [ChalkErrorCodes.InexactAccumulation] = "0A000",
        [ChalkErrorCodes.NondeterministicFunction] = "42P17",
        [ChalkErrorCodes.UnsupportedInView] = "0A000",
        [ChalkErrorCodes.SourceOutsideEpochs] = "0A000",
        // Engine and planner.
        [ChalkErrorCodes.PlannerUnavailable] = "08006",
        [ChalkErrorCodes.IrVersionMismatch] = "08P01",
        [ChalkErrorCodes.InvalidConfiguration] = "22023",
        [ChalkErrorCodes.InvalidRequest] = "22023",
        [ChalkErrorCodes.UnknownExtension] = "0A000",
        [ChalkErrorCodes.RecordedPlanMissing] = "26000",
        [ChalkErrorCodes.PlanningCancelled] = "57014",
        [ChalkErrorCodes.PlanBreaksEntitlements] = "XX000",
        [ChalkErrorCodes.Internal] = "XX000",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The SQLSTATE <paramref name="code"/> answers, or null for a code ChalkQL does not raise.</summary>
    public static string? Of(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return ByCode.GetValueOrDefault(code);
    }
}
