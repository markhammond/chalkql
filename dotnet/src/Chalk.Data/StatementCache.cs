using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// What a statement is prepared for: its text, the parameter types the command declared, the context its
/// plan was prepared under, and the database its names may begin with. Two commands with the same key
/// share one plan.
/// </summary>
internal readonly record struct StatementKey(string Sql, string Declared, string Context, string? Database = null);

/// <summary>Whether a command found its statement held, prepared it, or prepared it again because it was stale.</summary>
internal enum StatementOutcome
{
    Held,
    Prepared,
    PreparedAgain,
}

/// <summary>
/// A data source's prepared statements: a cache for each context they are prepared for, and so for each
/// distinct set of entitlements where the host's canonical context says no more than that (D379).
/// </summary>
/// <remarks>
/// <para>
/// ADO.NET sends a statement's text with every execution, and the engine keeps no statement by text: a
/// host holds its <see cref="PreparedQuery"/> objects. So the data source holds them for its commands.
/// EF Core keeps the text of one LINQ shape stable, and Dapper sends the text it was given, so the same
/// text comes back and finds its plan.
/// </para>
/// <para>
/// The contexts share one capacity. When it is reached, a context with more than a quarter of it gives up its
/// own least recently used statement, so that a caller who never asks the same thing twice does not empty the
/// others' caches. Otherwise the context used longest ago gives up its own, so that the statements of a
/// context nobody has any more, a caller's before their grants changed, are the first to go.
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
    private readonly Dictionary<string, LinkedListNode<ContextStatements>> _byContext = new(StringComparer.Ordinal);
    private readonly LinkedList<ContextStatements> _byUse = new();
    private readonly int _share = Math.Max(1, capacity / 4);
    private readonly Lock _gate = new();
    private int _count;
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
                return _count;
            }
        }
    }

    /// <summary>How many contexts have a statement held.</summary>
    public int Contexts
    {
        get
        {
            lock (_gate)
            {
                return _byContext.Count;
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
            if (_byContext.TryGetValue(key.Context, out var context) && ReferenceEquals(context.Value.Find(key), query))
            {
                Remove(context, key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byContext.Clear();
            _byUse.Clear();
            _count = 0;
        }
    }

    private (PreparedQuery? Held, bool Stale) TryGet(StatementKey key)
    {
        lock (_gate)
        {
            if (!_byContext.TryGetValue(key.Context, out var context) || context.Value.Find(key) is not { } query)
            {
                return (null, false);
            }

            if (query.IsStale)
            {
                Remove(context, key);
                return (null, true);
            }

            Used(context);
            context.Value.Used(key);
            return (query, false);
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
            if (!_byContext.TryGetValue(key.Context, out var context))
            {
                context = _byUse.AddFirst(new ContextStatements(key.Context));
                _byContext.Add(key.Context, context);
            }

            Used(context);
            if (context.Value.Put(key, query))
            {
                _count++;
            }

            while (_count > Capacity)
            {
                var from = context.Value.Count > _share ? context : _byUse.Last!;
                Remove(from, from.Value.Oldest);
                Interlocked.Increment(ref _evictions);
                DataMetrics.CacheEvictions.Add(1);
            }
        }
    }

    private void Used(LinkedListNode<ContextStatements> context)
    {
        _byUse.Remove(context);
        _byUse.AddFirst(context);
    }

    private void Remove(LinkedListNode<ContextStatements> context, StatementKey key)
    {
        context.Value.Remove(key);
        _count--;
        if (context.Value.Count == 0)
        {
            _byContext.Remove(context.Value.Context);
            _byUse.Remove(context);
        }
    }

    /// <summary>One context's statements, the least recently used last.</summary>
    private sealed class ContextStatements(string context)
    {
        private readonly Dictionary<StatementKey, LinkedListNode<(StatementKey Key, PreparedQuery Query)>> _byKey = [];
        private readonly LinkedList<(StatementKey Key, PreparedQuery Query)> _byUse = new();

        public string Context => context;

        public int Count => _byKey.Count;

        public StatementKey Oldest => _byUse.Last!.Value.Key;

        public PreparedQuery? Find(StatementKey key) => _byKey.TryGetValue(key, out var node) ? node.Value.Query : null;

        public void Used(StatementKey key)
        {
            var node = _byKey[key];
            _byUse.Remove(node);
            _byUse.AddFirst(node);
        }

        /// <summary>Whether the statement is one more, and not in place of another for its key.</summary>
        public bool Put(StatementKey key, PreparedQuery query)
        {
            var added = !_byKey.Remove(key, out var old);
            if (old is not null)
            {
                _byUse.Remove(old);
            }

            _byKey.Add(key, _byUse.AddFirst((key, query)));
            return added;
        }

        public void Remove(StatementKey key)
        {
            _byKey.Remove(key, out var node);
            _byUse.Remove(node!);
        }
    }
}
