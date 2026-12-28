using Chalk.Catalog;
using Chalk.Entitlements;

namespace Chalk.Client;

/// <summary>
/// Whether a refresh changed what an access policy gives anyone, over all the tables a policy goes through.
/// </summary>
/// <remarks>
/// A plan is out of use once a table it reads changes shape, and a table's policy is part of its shape. A policy
/// also decides from tables the plan does not read. A row seen through its parent needs no look at the parent
/// where the parent's own policy gives every row, so the plan leaves the parent out; and a caller given nothing
/// has a plan that reads no table at all. Which tables were left out is the planner's to know. So where a policy
/// moved, every plan made before it is out of use: it is planned once more, and a policy seldom changes.
/// </remarks>
internal static class PolicyRoutes
{
    /// <summary>Whether a policy, or a table one goes through, is among the tables that changed or were removed.</summary>
    public static bool Moved(
        CatalogContext before, CatalogContext after, IReadOnlyList<TableKey> changed, IReadOnlyList<TableKey> removed)
    {
        foreach (var table in changed)
        {
            if (!string.Equals(PolicyOf(before, table), PolicyOf(after, table), StringComparison.Ordinal))
            {
                return true;
            }
        }

        var routes = new HashSet<(string Schema, string Table)>(Routes(before).Concat(Routes(after)));
        return routes.Count > 0 && changed.Concat(removed).Any(t => routes.Contains(Named(t.Schema, t.Table)));
    }

    private static string? PolicyOf(CatalogContext catalog, TableKey key) =>
        catalog.Schemas
            .Where(s => string.Equals(s.SourceId, key.SourceId, StringComparison.Ordinal)
                && string.Equals(s.Name, key.Schema, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Tables)
            .FirstOrDefault(t => string.Equals(t.Name, key.Table, StringComparison.OrdinalIgnoreCase))
            ?.Entitlement?.DescriptorHash;

    /// <summary>The tables a policy steps to from the one it is over: its parents, and each step of its paths.</summary>
    private static IEnumerable<(string Schema, string Table)> Routes(CatalogContext catalog) =>
        from schema in catalog.Schemas
        from table in schema.Tables
        where table.Entitlement is not null
        from route in Of(table.Entitlement!, schema.Name)
        select route;

    private static IEnumerable<(string Schema, string Table)> Of(TableEntitlementDescriptor policy, string own) =>
        policy.Through.Select(t => Named(In(t.ParentSchema, own), t.ParentTable))
            .Concat(policy.Inherited.SelectMany(p => p.Steps
                .Select(s => Named(In(s.Schema, own), s.Table))
                .Append(Named(In(p.EndpointSchema, own), p.EndpointTable))));

    private static string In(string schema, string own) => schema.Length > 0 ? schema : own;

    private static (string Schema, string Table) Named(string schema, string table) =>
        (schema.ToUpperInvariant(), table.ToUpperInvariant());
}
