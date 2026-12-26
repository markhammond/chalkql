using System.Data;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql;

/// <summary>
/// The catalog a caller sees under an access policy (design 92 §4.2): a table is listed when a statement
/// naming it can be prepared for the caller, and a column when the caller may use it in some statement, as
/// a value (whole, masked or per row) or in an aggregate. A column that discloses nothing is not listed.
/// </summary>
/// <remarks>
/// <para>
/// The listing is read from the planner, never from the policy apart from it. For each table the endpoint
/// prepares a statement naming every column, with the caller's context, through the ADO.NET data source
/// every statement runs through, and reads what comes back: the prepared shape and each column's
/// <c>chalk.disclosure</c> label, or the structured refusal, which names the column it refused and why. A
/// column refused because it may only be aggregated is listed as such, with the aggregates it allows; any
/// other column the refusal names is left out; and the statement is prepared again without it, until one
/// prepares. A refusal that names no column, of the whole statement, leaves the table out. So the listing
/// cannot disagree with what a statement then does.
/// </para>
/// <para>
/// A table's answer is remembered per catalog version, context and table, in a bounded memo, and the
/// first listing of a large catalog prepares a few tables at a time.
/// </para>
/// </remarks>
internal sealed class EntitledCatalogListing(EndpointState state) : CatalogListing(state)
{
    /// <summary>How many tables' answers the memo keeps; the least recently used is forgotten first.</summary>
    internal const int MemoCapacity = 8192;

    /// <summary>How many tables are prepared at once for one listing.</summary>
    internal const int Parallelism = 4;

    private readonly Memo _memo = new(MemoCapacity);
    private long _probes;

    /// <summary>How many statements the listing has prepared, to read what it was asked from what it remembered.</summary>
    internal long Probes => Interlocked.Read(ref _probes);

    public override async ValueTask<IReadOnlyList<ListedTable>> TablesAsync(
        Caller caller, string? schemaPattern, string? tablePattern, CancellationToken ct)
    {
        var candidates = Candidates(schemaPattern, tablePattern).ToList();
        var listed = new ListedTable?[candidates.Count];
        using var gate = new SemaphoreSlim(Parallelism);
        await Task.WhenAll(candidates.Select(async (candidate, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                listed[i] = await ListAsync(caller, candidate.Schema, candidate.Table, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return [.. listed.OfType<ListedTable>()];
    }

    private async Task<ListedTable?> ListAsync(Caller caller, SchemaDescriptor schema, TableDescriptor table, CancellationToken ct)
    {
        var key = new MemoKey(State.Engine.Catalog.Epoch, State.Engine.ShapeEpoch, caller.Context?.CanonicalHash ?? string.Empty, schema.Name, table.Name);
        if (_memo.TryGet(key, out var remembered))
        {
            return remembered;
        }

        var answer = await ProbeAsync(caller, schema, table, ct).ConfigureAwait(false);
        _memo.Put(key, answer);
        return answer;
    }

    private async Task<ListedTable?> ProbeAsync(Caller caller, SchemaDescriptor schema, TableDescriptor table, CancellationToken ct)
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
                await using var connection = State.DataSource.CreateConnection();
                connection.Open();
                connection.Context = caller.Context;
                await using var command = new ChalkCommand(sql, connection) { CommandTimeout = 0 };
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
                EndpointLog.TableNotListed(State.Log, schema.Name, table.Name, CodeOf(refused));
                return null;
            }
        }

        var columns = new List<WireColumn>();
        foreach (var declared in table.Columns)
        {
            if (values.TryGetValue(declared.Name, out var value))
            {
                columns.Add(new WireColumn(declared.Name, value.Type, value.Disclosure));
            }
            else if (aggregateOnly.TryGetValue(declared.Name, out var aggregates))
            {
                columns.Add(new WireColumn(declared.Name, declared.Type, "AGGREGATE") { Aggregates = aggregates });
            }
        }

        if (columns.Count == 0)
        {
            EndpointLog.TableNotListed(State.Log, schema.Name, table.Name, "no column the caller may use");
            return null;
        }

        // A key is listed only where every column of it is listed as a value: a key names its columns.
        var key = PrimaryKeyOf(table);
        var keyListed = key.All(k => values.ContainsKey(k));
        return new ListedTable(schema.Name, table.Name, columns, keyListed ? key : []);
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

    /// <summary>A name as ChalkQL reads it quoted: exactly as the catalog declares it.</summary>
    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private readonly record struct MemoKey(long Epoch, long ShapeEpoch, string Context, string Schema, string Table);

    /// <summary>The tables' answers, the least recently used forgotten first.</summary>
    private sealed class Memo(int capacity)
    {
        private readonly Dictionary<MemoKey, LinkedListNode<(MemoKey Key, ListedTable? Value)>> _byKey = [];
        private readonly LinkedList<(MemoKey Key, ListedTable? Value)> _byUse = new();
        private readonly Lock _gate = new();

        public bool TryGet(MemoKey key, out ListedTable? value)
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

        public void Put(MemoKey key, ListedTable? value)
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
