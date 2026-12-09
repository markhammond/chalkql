using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// What a statement is prepared for: its text, the parameter types the command declared, and the
/// context its plan was prepared under. Two commands with the same key share one plan.
/// </summary>
internal readonly record struct StatementKey(string Sql, string Declared, string Context);

/// <summary>Whether a command found its statement held, prepared it, or prepared it again because it was stale.</summary>
internal enum StatementOutcome
{
    Held,
    Prepared,
    PreparedAgain,
}

/// <summary>
/// A data source's prepared statements, by key, the least recently used dropped first (D379).
/// </summary>
/// <remarks>
/// <para>
/// ADO.NET sends a statement's text with every execution, and the engine keeps no statement by text: a
/// host holds its <see cref="PreparedQuery"/> objects. So the data source holds them for its commands.
/// EF Core keeps the text of one LINQ shape stable, and Dapper sends the text it was given, so the same
/// text comes back and finds its plan.
/// </para>
/// <para>
/// A statement is prepared again when <see cref="PreparedQuery.IsStale"/> says so, as the guide's host
/// does: a table it reads changed shape, or drifted tenfold since it was planned. Two commands that
/// miss together both prepare, and the second's plan is the one kept: a little work twice, never a wait
/// on another command's planning.
/// </para>
/// </remarks>
internal sealed class StatementCache(int capacity)
{
    private readonly Dictionary<StatementKey, LinkedListNode<(StatementKey Key, PreparedQuery Query)>> _byKey = [];
    private readonly LinkedList<(StatementKey Key, PreparedQuery Query)> _byUse = new();
    private readonly Lock _gate = new();
    private long _hits;
    private long _misses;
    private long _evictions;

    /// <summary>How many statements the cache holds at most; 0 holds none.</summary>
    public int Capacity { get; } = capacity;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _byKey.Count;
            }
        }
    }

    public long Hits => Interlocked.Read(ref _hits);

    public long Misses => Interlocked.Read(ref _misses);

    public long Evictions => Interlocked.Read(ref _evictions);

    /// <summary>The statement for <paramref name="key"/>, prepared now if none is held or it is stale.</summary>
    public async ValueTask<(PreparedQuery Query, StatementOutcome Outcome)> GetAsync(
        StatementKey key, Func<CancellationToken, ValueTask<PreparedQuery>> prepare, CancellationToken ct)
    {
        var (held, stale) = TryGet(key);
        if (held is not null)
        {
            Interlocked.Increment(ref _hits);
            DataMetrics.CacheHits.Add(1);
            return (held, StatementOutcome.Held);
        }

        Interlocked.Increment(ref _misses);
        DataMetrics.CacheMisses.Add(1);
        var prepared = await prepare(ct).ConfigureAwait(false);
        Put(key, prepared);
        return (prepared, stale ? StatementOutcome.PreparedAgain : StatementOutcome.Prepared);
    }

    /// <summary>Drops <paramref name="key"/>'s statement, when it is <paramref name="query"/>.</summary>
    public void Drop(StatementKey key, PreparedQuery query)
    {
        lock (_gate)
        {
            if (_byKey.TryGetValue(key, out var node) && ReferenceEquals(node.Value.Query, query))
            {
                _byKey.Remove(key);
                _byUse.Remove(node);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byKey.Clear();
            _byUse.Clear();
        }
    }

    private (PreparedQuery? Held, bool Stale) TryGet(StatementKey key)
    {
        lock (_gate)
        {
            if (!_byKey.TryGetValue(key, out var node))
            {
                return (null, false);
            }

            if (node.Value.Query.IsStale)
            {
                _byKey.Remove(key);
                _byUse.Remove(node);
                return (null, true);
            }

            _byUse.Remove(node);
            _byUse.AddFirst(node);
            return (node.Value.Query, false);
        }
    }

    private void Put(StatementKey key, PreparedQuery query)
    {
        if (Capacity == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_byKey.TryGetValue(key, out var node))
            {
                _byUse.Remove(node);
            }

            node = _byUse.AddFirst((key, query));
            _byKey[key] = node;
            while (_byKey.Count > Capacity)
            {
                var last = _byUse.Last!;
                _byUse.RemoveLast();
                _byKey.Remove(last.Value.Key);
                Interlocked.Increment(ref _evictions);
                DataMetrics.CacheEvictions.Add(1);
            }
        }
    }
}
