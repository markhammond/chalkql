using Chalk.Catalog;
using Chalk.Entitlements;

namespace Chalk.Client;

/// <summary>
/// The access policies a host has given a running engine with <see cref="RefreshBuilder.Entitle"/>, each in place
/// of the one its table's source describes. Read and replaced under the refresh lock.
/// </summary>
internal sealed class GivenPolicies(IReadOnlyDictionary<TableKey, TableEntitlementDescriptor> policies)
{
    public static GivenPolicies None { get; } = new(new Dictionary<TableKey, TableEntitlementDescriptor>());

    /// <summary>
    /// What each source last described, and what that became. A table the source left as it was stays the object
    /// it was here too, which is how a publish knows that nothing but numbers moved.
    /// </summary>
    private readonly Dictionary<string, (SchemaDescriptor Described, SchemaDescriptor Given)> _last = new(StringComparer.Ordinal);

    public GivenPolicies With(IEnumerable<KeyValuePair<TableKey, TableEntitlementDescriptor>> given)
    {
        var next = new Dictionary<TableKey, TableEntitlementDescriptor>(policies);
        foreach (var (table, policy) in given)
        {
            next[table] = policy;
        }

        return new GivenPolicies(next);
    }

    /// <summary>A source's schema with the policies given for its tables.</summary>
    public SchemaDescriptor Over(SchemaDescriptor described)
    {
        if (policies.Count == 0 || !described.Tables.Any(t => Of(described, t) is not null))
        {
            return described;
        }

        var held = _last.GetValueOrDefault(described.SourceId);
        if (ReferenceEquals(held.Described, described))
        {
            return held.Given;
        }

        var tables = new TableDescriptor[described.Tables.Count];
        for (var i = 0; i < tables.Length; i++)
        {
            var table = described.Tables[i];
            tables[i] = Of(described, table) is not { } policy ? table
                : held.Described is { } last && i < last.Tables.Count && ReferenceEquals(last.Tables[i], table) ? held.Given.Tables[i]
                : Under(table, policy);
        }

        var given = Holding(described, tables);
        _last[described.SourceId] = (described, given);
        return given;
    }

    private TableEntitlementDescriptor? Of(SchemaDescriptor schema, TableDescriptor table) =>
        policies.GetValueOrDefault(new TableKey(schema.SourceId, schema.Name, table.Name));

    /// <summary>The table as it is described, under another policy. One that was public is under a policy now.</summary>
    internal static TableDescriptor Under(TableDescriptor table, TableEntitlementDescriptor policy) => new()
    {
        Name = table.Name,
        RemoteName = table.RemoteName,
        Columns = table.Columns,
        RowCount = table.RowCount,
        RowCountKind = table.RowCountKind,
        CostProfile = table.CostProfile,
        UniqueKeys = table.UniqueKeys,
        Collations = table.Collations,
        Indexes = table.Indexes,
        ForeignKeys = table.ForeignKeys,
        Partitioning = table.Partitioning,
        Entitlement = policy,
        IsPublic = false,
    };

    internal static SchemaDescriptor Holding(SchemaDescriptor schema, IReadOnlyList<TableDescriptor> tables) => new()
    {
        SourceId = schema.SourceId,
        Name = schema.Name,
        Kind = schema.Kind,
        Dialect = schema.Dialect,
        Capabilities = schema.Capabilities,
        DialectProfile = schema.DialectProfile,
        CostProfile = schema.CostProfile,
        Tables = tables,
        Functions = schema.Functions,
        TrustSourceRowLevelSecurity = schema.TrustSourceRowLevelSecurity,
        Zone = schema.Zone,
        Catalog = schema.Catalog,
    };
}
