using System.Data;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;

namespace Chalk.Data;

/// <summary>A column as a caller may use it: the type they are given it as, and what the access policy says it discloses.</summary>
internal sealed record CallerColumn(string Name, ChalkType Type, string? Disclosure)
{
    /// <summary>For a column the caller may only aggregate, the aggregates it allows; null otherwise.</summary>
    public IReadOnlyList<string>? Aggregates { get; init; }
}

/// <summary>A unique key every column of which is listed as a value, and whether it is the first the table declares.</summary>
internal sealed record CallerKey(bool First, IReadOnlyList<string> Columns);

/// <summary>
/// A declared index every column of which is listed as a value, with the direction of each. An index on
/// columns that are a unique key's is that key's, and is not told of again.
/// </summary>
internal sealed record CallerIndex(string Name, IndexKind Kind, bool Unique, IReadOnlyList<string> Columns, IReadOnlyList<bool> Descending);

/// <summary>A table as a caller may see it.</summary>
internal sealed record CallerTable(
    string Schema, string Name, IReadOnlyList<CallerColumn> Columns, IReadOnlyList<CallerKey> Keys, IReadOnlyList<CallerIndex> Indexes)
{
    /// <summary>
    /// The table with these columns of it, and those of its keys and indexes that name no other: a key or an
    /// index is told of only where the caller may use each of its columns as a value.
    /// </summary>
    public static CallerTable Of(SchemaDescriptor schema, TableDescriptor table, IReadOnlyList<CallerColumn> columns)
    {
        var values = columns.Where(c => c.Aggregates is null).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> Names(IReadOnlyList<int> at) => [.. at.Select(c => table.Columns[c].Name)];
        return new CallerTable(
            schema.Name,
            table.Name,
            columns,
            [.. table.UniqueKeys.Select((key, i) => new CallerKey(i == 0, Names(key.Columns))).Where(key => key.Columns.All(values.Contains))],
            [
                .. table.Indexes
                    .Where(index => !table.UniqueKeys.Any(key => key.Columns.Order().SequenceEqual(index.Columns.Order())))
                    .Select(index => new CallerIndex(
                        index.Name,
                        index.Kind,
                        index.Unique,
                        Names(index.Columns),
                        [.. index.Columns.Select((_, i) => index.DirectionAt(i) is SortDirection.DescNullsFirst or SortDirection.DescNullsLast)]))
                    .Where(index => index.Columns.All(values.Contains)),
            ]);
    }

    /// <summary>Whether the caller may use the column as a value, and not only in an aggregate.</summary>
    public bool HasValue(string column) => Columns.Any(c => c.Aggregates is null && c.Name == column);
}

/// <summary>
/// The catalog a caller sees under an access policy, for an endpoint that lists one: a table is listed when
/// a statement naming it can be prepared for the caller, and a column when the caller may use it in some
/// statement, as a value (whole, masked or per row) or in an aggregate. A column that discloses nothing is
/// not listed.
/// </summary>
/// <remarks>
/// <para>
/// The listing is read from the planner, never from the policy apart from it. For each table it prepares a
/// statement naming every column, with the caller's context, through the data source every statement runs
/// through, and reads what comes back: the prepared shape and each column's <c>chalk.disclosure</c> label, or
/// the structured refusal, which names the column it refused and why. A column refused because it may only be
/// aggregated is listed as such, with the aggregates it allows; any other column the refusal names is left
/// out; and the statement is prepared again without it, until one prepares. A refusal that names no column,
/// of the whole statement, leaves the table out. So the listing cannot disagree with what a statement then
/// does.
/// </para>
/// <para>
/// A table's answer is remembered per catalog version, canonical context and table, in a bounded memo, and the
/// first listing of a large catalog prepares a few tables at a time. The statements themselves are not kept.
/// </para>
/// </remarks>
/// <param name="dataSource">What the caller's statements run through.</param>
/// <param name="notListed">Told of each table left out, by schema, name and the code of the refusal: never its message.</param>
internal sealed class CallerListing(ChalkDataSource dataSource, Action<string, string, string> notListed)
{
    /// <summary>How many tables' answers the memo keeps; the least recently used is forgotten first.</summary>
    internal const int MemoCapacity = 8192;

    /// <summary>How many tables are prepared at once for one listing.</summary>
    internal const int Parallelism = 4;

    private readonly Memo _memo = new(MemoCapacity);
    private long _probes;

    /// <summary>How many statements the listing has prepared, to read what it was asked from what it remembered.</summary>
    internal long Probes => Interlocked.Read(ref _probes);

    /// <summary>Those of <paramref name="candidates"/> the caller may see, in the order given.</summary>
    public async Task<IReadOnlyList<CallerTable>> ListAsync(
        RequestContext? context, IReadOnlyList<(SchemaDescriptor Schema, TableDescriptor Table)> candidates, CancellationToken ct)
    {
        var listed = new CallerTable?[candidates.Count];
        using var gate = new SemaphoreSlim(Parallelism);
        await Task.WhenAll(candidates.Select(async (candidate, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                listed[i] = await ListAsync(context, candidate.Schema, candidate.Table, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return [.. listed.OfType<CallerTable>()];
    }

    private async Task<CallerTable?> ListAsync(RequestContext? context, SchemaDescriptor schema, TableDescriptor table, CancellationToken ct)
    {
        // Read off statements prepared for the canonical context, so callers who share those share this.
        var key = new MemoKey(
            dataSource.Engine.Catalog.Epoch, dataSource.Engine.ShapeEpoch, dataSource.Canonical(context)?.CanonicalHash ?? string.Empty, schema.Name, table.Name);
        if (_memo.TryGet(key, out var remembered))
        {
            return remembered;
        }

        var answer = await ProbeAsync(context, schema, table, ct).ConfigureAwait(false);
        _memo.Put(key, answer);
        return answer;
    }

    private async Task<CallerTable?> ProbeAsync(RequestContext? context, SchemaDescriptor schema, TableDescriptor table, CancellationToken ct)
    {
        var remaining = table.Columns.Select(c => c.Name).ToList();
        var aggregateOnly = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, (ChalkType Type, string? Disclosure)>(StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            var sql = $"SELECT {string.Join(", ", remaining.Select(Quote))} FROM {Quote(schema.Name)}.{Quote(table.Name)}";
            Interlocked.Increment(ref _probes);
            try
            {
                await using var connection = dataSource.CreateConnection();
                connection.Open();
                connection.Context = context;
                await using var command = new ChalkCommand(sql, connection) { CommandTimeout = 0, KeepsStatement = false };
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false);
                foreach (var column in reader.GetColumnSchema().Cast<ChalkDbColumn>())
                {
                    if (remaining.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase) && DisclosesItsValue(column.Disclosure))
                    {
                        values[column.ColumnName] = (column.ChalkType, column.Disclosure);
                    }
                }

                break;
            }
            catch (EntitlementException refused)
                when (refused.Refusal is { Column: { } column } refusal
                    && remaining.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                if (refusal.Reason == RefusalReason.PopulationOnly && refusal.Permitted.Count > 0)
                {
                    aggregateOnly[column] = refusal.Permitted;
                }

                remaining.RemoveAll(c => string.Equals(c, column, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception refused) when (RefusesTheTable(refused))
            {
                notListed(schema.Name, table.Name, CodeOf(refused));
                return null;
            }
        }

        var columns = new List<CallerColumn>();
        foreach (var declared in table.Columns)
        {
            if (values.TryGetValue(declared.Name, out var value))
            {
                columns.Add(new CallerColumn(declared.Name, value.Type, value.Disclosure));
            }
            else if (aggregateOnly.TryGetValue(declared.Name, out var aggregates))
            {
                columns.Add(new CallerColumn(declared.Name, declared.Type, "AGGREGATE") { Aggregates = aggregates });
            }
        }

        if (columns.Count == 0)
        {
            notListed(schema.Name, table.Name, "no column the caller may use");
            return null;
        }

        return CallerTable.Of(schema, table, columns);
    }

    /// <summary>Whether a column labelled <paramref name="disclosure"/> discloses its value, whole, masked or per row.</summary>
    private static bool DisclosesItsValue(string? disclosure) =>
        disclosure is null or "FULL" or "MASKED" or "PER_ROW";

    /// <summary>
    /// Whether a failure says no statement naming the table can be prepared for this caller: a refusal of
    /// the whole statement, a context it lacks, or the planner's own verdict on the statement. Anything else,
    /// such as a planner that cannot be reached, fails the listing rather than hiding the table.
    /// </summary>
    private static bool RefusesTheTable(Exception failure) => failure switch
    {
        EntitlementException => true,
        ContextRequiredException => true,
        PlanningException { Kind: PlanErrorKinds.Parse or PlanErrorKinds.Validation or PlanErrorKinds.Unsupported or PlanErrorKinds.Policy } => true,
        _ => false,
    };

    private static string CodeOf(Exception failure) => failure switch
    {
        ChalkException { Code: { } code } => code,
        ContextRequiredException required => required.Code,
        _ => failure.GetType().Name,
    };

    /// <summary>A name quoted exactly as the catalog declares it, in the SQL this data source's statements are written in.</summary>
    private string Quote(string name) =>
        dataSource.Options.Prepare.Dialect == StatementDialect.SqlServer
            ? "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]"
            : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private readonly record struct MemoKey(long Epoch, long ShapeEpoch, string Context, string Schema, string Table);

    /// <summary>The tables' answers, the least recently used forgotten first.</summary>
    private sealed class Memo(int capacity)
    {
        private readonly Dictionary<MemoKey, LinkedListNode<(MemoKey Key, CallerTable? Value)>> _byKey = [];
        private readonly LinkedList<(MemoKey Key, CallerTable? Value)> _byUse = new();
        private readonly Lock _gate = new();

        public bool TryGet(MemoKey key, out CallerTable? value)
        {
            lock (_gate)
            {
                if (_byKey.TryGetValue(key, out var node))
                {
                    _byUse.Remove(node);
                    _byUse.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }

                value = null;
                return false;
            }
        }

        public void Put(MemoKey key, CallerTable? value)
        {
            lock (_gate)
            {
                if (_byKey.Remove(key, out var old))
                {
                    _byUse.Remove(old);
                }

                _byKey[key] = _byUse.AddFirst((key, value));
                while (_byKey.Count > capacity)
                {
                    _byKey.Remove(_byUse.Last!.Value.Key);
                    _byUse.RemoveLast();
                }
            }
        }
    }
}
