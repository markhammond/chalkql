using Chalk.Catalog;

namespace Chalk.Sources.Conformance;

/// <summary>
/// The few spellings the kit writes itself, where databases differ. The planner writes everything it
/// sends through the source's own dialect; the kit's probes are SQL of its own, so they need these.
/// </summary>
internal static class KitSql
{
    /// <summary>
    /// A row limit: <c>FETCH FIRST n ROWS ONLY</c> for Oracle, which refuses <c>LIMIT</c>
    /// (ORA-03047), and <c>LIMIT n</c> everywhere else the kit has run.
    /// </summary>
    public static string RowLimit(DialectProfileDescriptor profile, int rows) =>
        IsOracle(profile) ? $"FETCH FIRST {rows} ROWS ONLY" : $"LIMIT {rows}";

    /// <summary>
    /// A string type to cast to: <c>VARCHAR2(4000)</c> for Oracle, whose <c>VARCHAR</c> needs a length
    /// (ORA-00906), and <c>VARCHAR</c> elsewhere.
    /// </summary>
    public static string StringType(DialectProfileDescriptor profile) =>
        IsOracle(profile) ? "VARCHAR2(4000)" : "VARCHAR";

    private static bool IsOracle(DialectProfileDescriptor profile) =>
        profile.Dialect.Equals("oracle", StringComparison.OrdinalIgnoreCase);
}
