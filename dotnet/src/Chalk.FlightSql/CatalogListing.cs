using System.Text;
using System.Text.RegularExpressions;
using Chalk.Catalog;

namespace Chalk.FlightSql;

/// <summary>A table as the caller may see it: its columns, and its primary key when it has one.</summary>
internal sealed record ListedTable(string Schema, string Table, IReadOnlyList<WireColumn> Columns, IReadOnlyList<string> PrimaryKey);

/// <summary>
/// The catalog Excel's Navigator lists (design 92 §4). There are no catalogs: ChalkQL's schemas and
/// tables are listed as the ADO.NET provider lists them, so a client writes two-part names.
/// </summary>
/// <remarks>
/// A table's primary key is the first unique key the catalog declares for it, in declaration order, as
/// the ADO.NET provider's <c>Indexes</c> collection lists it first.
/// </remarks>
internal class CatalogListing(EndpointState state)
{
    protected EndpointState State { get; } = state;

    /// <summary>The schemas holding a table the caller may see, filtered by a Flight SQL pattern.</summary>
    public async ValueTask<IReadOnlyList<string>> SchemasAsync(Caller caller, string? schemaPattern, CancellationToken ct)
    {
        var tables = await TablesAsync(caller, schemaPattern, tablePattern: null, ct).ConfigureAwait(false);
        return [.. tables.Select(t => t.Schema).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>The tables the caller may see, filtered by Flight SQL patterns, ordered by schema and name.</summary>
    public virtual ValueTask<IReadOnlyList<ListedTable>> TablesAsync(
        Caller caller, string? schemaPattern, string? tablePattern, CancellationToken ct)
    {
        IReadOnlyList<ListedTable> listed = [.. Candidates(schemaPattern, tablePattern).Select(c => new ListedTable(
            c.Schema.Name,
            c.Table.Name,
            [.. c.Table.Columns.Select(column => new WireColumn(column.Name, column.Type, Disclosure: null))],
            PrimaryKeyOf(c.Table)))];
        return ValueTask.FromResult(listed);
    }

    /// <summary>The catalog's tables matching the patterns, ordered by schema and name.</summary>
    protected IEnumerable<(SchemaDescriptor Schema, TableDescriptor Table)> Candidates(string? schemaPattern, string? tablePattern)
    {
        var schemaMatch = SqlPattern.Of(schemaPattern);
        var tableMatch = SqlPattern.Of(tablePattern);
        return State.Engine.Catalog.Schemas
            .Where(s => schemaMatch(s.Name))
            .SelectMany(s => s.Tables.Where(t => tableMatch(t.Name)).Select(t => (Schema: s, Table: t)))
            .OrderBy(c => c.Schema.Name, StringComparer.Ordinal)
            .ThenBy(c => c.Table.Name, StringComparer.Ordinal);
    }

    protected static IReadOnlyList<string> PrimaryKeyOf(TableDescriptor table) =>
        table.UniqueKeys.Count == 0 ? [] : [.. table.UniqueKeys[0].Columns.Select(i => table.Columns[i].Name)];
}

/// <summary>
/// A Flight SQL search pattern: <c>%</c> any run of characters, <c>_</c> any one, <c>\</c> the escape. Names
/// match regardless of case, as ChalkQL's unquoted names and the ADO.NET provider's restrictions do.
/// </summary>
internal static class SqlPattern
{
    public const string Escape = "\\";

    /// <summary>A pattern matching <paramref name="name"/> and nothing else.</summary>
    public static string Exact(string name) =>
        name.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    public static Func<string, bool> Of(string? pattern)
    {
        if (pattern is null)
        {
            return static _ => true;
        }

        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                regex.Append(Regex.Escape(pattern[++i].ToString()));
            }
            else
            {
                regex.Append(c switch
                {
                    '%' => ".*",
                    '_' => ".",
                    _ => Regex.Escape(c.ToString()),
                });
            }
        }

        regex.Append('$');
        var compiled = new Regex(
            regex.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
            TimeSpan.FromSeconds(1));
        return compiled.IsMatch;
    }
}
