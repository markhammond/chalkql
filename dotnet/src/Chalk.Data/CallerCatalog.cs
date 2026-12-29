using Chalk.Catalog;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// What an endpoint may tell a caller of the catalog: the tables they may use, the columns, keys and indexes
/// of each, and the relations between them. It is the one source of every listing. Each protocol, and each
/// client of one, has an adapter that turns the client's question into the names wanted and gives the answer
/// the shape the client reads; what may be told is decided here and nowhere else.
/// </summary>
/// <remarks>
/// Without an access policy a caller may see the whole catalog. Under one, they see what
/// <see cref="CallerListing"/> reads from the planner. A table that is not theirs is answered as one that does
/// not exist: neither is in a list, and nothing here says that something was left out.
/// </remarks>
/// <param name="dataSource">What the caller's statements run through.</param>
/// <param name="notListed">Told of each table left out, by schema, name and the code of the refusal: never its message.</param>
internal sealed class CallerCatalog(ChalkDataSource dataSource, Action<string, string, string> notListed)
{
    private readonly CallerListing? _listing = dataSource.IsEntitled ? new CallerListing(dataSource, notListed) : null;

    private CatalogContext Catalog => dataSource.Engine.Catalog;

    /// <summary>The schema a table's name belongs to when a statement gives none: the catalog's first.</summary>
    public string DefaultSchema => Catalog.Schemas[0].Name;

    /// <summary>Whether an access policy decides what a caller sees.</summary>
    public bool IsEntitled => _listing is not null;

    /// <summary>
    /// What everything told here to a caller turns on: callers with one key are told the same. It is read before the
    /// catalog is, so that an answer read while the catalog changes is taken for the older one, and read again.
    /// </summary>
    public CallerRights RightsOf(RequestContext? caller) => CallerRights.Of(dataSource, caller);

    /// <summary>The tables a caller may see among those <paramref name="wanted"/>, by schema and then by name.</summary>
    public async Task<IReadOnlyList<CallerTable>> TablesAsync(RequestContext? caller, TablesWanted wanted, CancellationToken ct)
    {
        // By name first: under a policy each table asked about is a statement prepared for this caller. A native
        // query that takes arguments is called, and cannot be opened by its name as a table can.
        var candidates = Catalog.Schemas
            .SelectMany(schema => schema.Tables.Select(table => (Schema: schema, Table: table)))
            .Where(t => t.Table.NativeQuery is not { Parameters.Count: > 0 } && wanted.Admit(t.Schema.Name, t.Table.Name))
            .OrderBy(t => t.Schema.Name, StringComparer.Ordinal)
            .ThenBy(t => t.Table.Name, StringComparer.Ordinal)
            .ToList();
        return _listing is null
            ? [.. candidates.Select(t => Whole(t.Schema, t.Table))]
            : await _listing.ListAsync(caller, candidates, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The relations from the tables <paramref name="referencing"/> to the tables <paramref name="referenced"/>:
    /// the catalog's foreign keys, and its associations across schemas. One is told of only where the caller may
    /// use every column of it as a value, on both sides, since it names them all.
    /// </summary>
    public async Task<IReadOnlyList<CallerRelation>> RelationsAsync(
        RequestContext? caller, TablesWanted referencing, TablesWanted referenced, CancellationToken ct)
    {
        var relations = Relations()
            .Where(r => referencing.Admit(r.From.Schema, r.From.Table) && referenced.Admit(r.To.Schema, r.To.Table))
            .ToList();
        if (relations.Count == 0)
        {
            return [];
        }

        var ends = relations.SelectMany(r => new[] { r.From, r.To }).ToHashSet();
        var listed = (await TablesAsync(caller, new TablesWanted((schema, table) => ends.Contains((schema, table))), ct).ConfigureAwait(false))
            .ToDictionary(t => (t.Schema, t.Name));
        return
        [
            .. relations.Where(r => Values(r.From, r.Columns) && Values(r.To, r.ReferencedColumns)),
        ];

        bool Values((string, string) end, IReadOnlyList<string> columns) =>
            listed.TryGetValue(end, out var table) && columns.All(table.HasValue);
    }

    /// <summary>
    /// How many rows the catalog says a table has; null where it does not say, and always under an access
    /// policy, since the number counts every caller's rows and not this one's.
    /// </summary>
    public long? RowCountOf(CallerTable table)
    {
        if (_listing is not null)
        {
            return null;
        }

        var count = Catalog.Schemas.First(s => s.Name == table.Schema).Tables.First(t => t.Name == table.Name).RowCount;
        return count < 0 ? null : count;
    }

    /// <summary>Every relation the catalog declares, with its columns' names.</summary>
    private IEnumerable<CallerRelation> Relations()
    {
        foreach (var schema in Catalog.Schemas)
        {
            foreach (var table in schema.Tables)
            {
                foreach (var key in table.ForeignKeys)
                {
                    var parent = schema.FindTable(key.ParentTable)!;
                    yield return new CallerRelation(
                        key.Name,
                        (schema.Name, table.Name),
                        [.. key.Columns.Select(c => table.Columns[c].Name)],
                        (schema.Name, parent.Name),
                        [.. key.ParentColumns.Select(c => parent.Columns[c].Name)]);
                }
            }
        }

        foreach (var association in Catalog.Associations)
        {
            // An association is matched to its tables without regard to case, and told of as they are declared.
            var (from, fromColumn) = Declared(association.FromSchema, association.FromTable, association.FromColumn);
            var (to, toColumn) = Declared(association.ToSchema, association.ToTable, association.ToColumn);
            yield return new CallerRelation(association.Name, from, [fromColumn], to, [toColumn]);
        }
    }

    private ((string Schema, string Table) Table, string Column) Declared(string schema, string table, string column)
    {
        var (inSchema, found) = Catalog.FindTable(schema, table)!.Value;
        return ((inSchema.Name, found.Name), found.Columns.First(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase)).Name);
    }

    private static CallerTable Whole(SchemaDescriptor schema, TableDescriptor table) =>
        CallerTable.Of(schema, table, [.. table.Columns.Select(c => new CallerColumn(c.Name, c.Type, Disclosure: null))]);
}

/// <summary>
/// One version of the catalog, and one set of rights to it: the canonical context's plan key, which is empty for a caller
/// without a context. The key can hold values of the context, so it is never logged or told.
/// </summary>
internal readonly record struct CallerRights(long Epoch, long ShapeEpoch, string Context)
{
    public static CallerRights Of(ChalkDataSource dataSource, RequestContext? caller) =>
        new(dataSource.Engine.Catalog.Epoch, dataSource.Engine.ShapeEpoch, dataSource.Canonical(caller)?.PlanKey ?? string.Empty);

    public override string ToString() => $"catalog version {Epoch}";
}

/// <summary>The tables a question is about, by schema and name.</summary>
internal readonly record struct TablesWanted(Func<string, string, bool> Admit)
{
    /// <summary>Every table there is.</summary>
    public static TablesWanted All { get; } = new((_, _) => true);
}

/// <summary>
/// A relation between two tables: each value of the referencing columns, unless one is NULL, is the
/// referenced columns' in some row of the other table. The name is the host's, and may be empty.
/// </summary>
internal sealed record CallerRelation(
    string Name,
    (string Schema, string Table) From,
    IReadOnlyList<string> Columns,
    (string Schema, string Table) To,
    IReadOnlyList<string> ReferencedColumns);
