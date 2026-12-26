using System.Globalization;
using Apache.Arrow;
using Chalk.Client;
using Grpc.Core;

namespace Chalk.FlightSql;

/// <summary>A prepared statement the server holds for a connection.</summary>
internal sealed class PreparedEntry
{
    private readonly Lock _gate = new();
    private object?[]? _bound;
    private long _binding;

    public required string Id { get; init; }

    public required string Sql { get; init; }

    public required string Subject { get; init; }

    public required string Connection { get; init; }

    public required DateTimeOffset Expires { get; init; }

    /// <summary>How the statement's parameters are written: positionally, by name, or none.</summary>
    public required ParameterStyle Style { get; init; }

    /// <summary>The statement's parameters, in the order a client binds them.</summary>
    public required IReadOnlyList<ParameterDescriptor> Parameters { get; init; }

    /// <summary>The result's columns.</summary>
    public required IReadOnlyList<WireColumn> Columns { get; init; }

    public required Schema ParameterSchema { get; init; }

    public bool TakesParameters => Parameters.Count > 0;

    /// <summary>The values bound now and the binding they belong to, or null and 0 when none were.</summary>
    public (object?[]? Values, long Binding) Bound
    {
        get
        {
            lock (_gate)
            {
                return (_bound, _binding);
            }
        }
    }

    /// <summary>Binds <paramref name="values"/>, replacing what was bound; the new binding's number.</summary>
    public long Bind(object?[] values)
    {
        lock (_gate)
        {
            _bound = values;
            return ++_binding;
        }
    }
}

/// <summary>
/// The prepared statements the endpoint holds, by handle, at most <c>MaxPreparedStatements</c> per connection
/// (design 92 §3.1). It is a cache over the sealed handles: a statement missing from it, after a restart or
/// on another instance, is prepared again from its handle; only bound parameter values are lost, and the
/// client is told to bind again.
/// </summary>
internal sealed class PreparedStatements(int perConnection, TimeProvider clock)
{
    private readonly Dictionary<string, PreparedEntry> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _byConnection = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _byId.Count;
            }
        }
    }

    /// <summary>Holds <paramref name="entry"/>, or refuses it when its connection holds as many as it may.</summary>
    public void Add(PreparedEntry entry)
    {
        lock (_gate)
        {
            if (_byId.ContainsKey(entry.Id))
            {
                return;
            }

            if (!_byConnection.TryGetValue(entry.Connection, out var held))
            {
                held = new HashSet<string>(StringComparer.Ordinal);
                _byConnection[entry.Connection] = held;
            }

            SweepLocked(held);
            if (held.Count >= perConnection)
            {
                throw Errors.Refuse(
                    StatusCode.ResourceExhausted,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"This connection holds {held.Count} prepared statements, the most MaxPreparedStatements allows. Close one before preparing another."));
            }

            held.Add(entry.Id);
            _byId[entry.Id] = entry;
        }
    }

    /// <summary>The statement held for <paramref name="id"/>, or null when none is, or it has expired.</summary>
    public PreparedEntry? Find(string id)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id, out var entry))
            {
                return null;
            }

            if (entry.Expires <= clock.GetUtcNow())
            {
                RemoveLocked(entry);
                return null;
            }

            return entry;
        }
    }

    /// <summary>Drops the statement held for <paramref name="id"/>; false when none was.</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id, out var entry))
            {
                return false;
            }

            RemoveLocked(entry);
            return true;
        }
    }

    /// <summary>How many statements <paramref name="connection"/> holds now.</summary>
    public int HeldBy(string connection)
    {
        lock (_gate)
        {
            return _byConnection.TryGetValue(connection, out var held) ? held.Count : 0;
        }
    }

    private void SweepLocked(HashSet<string> held)
    {
        var now = clock.GetUtcNow();
        foreach (var id in held.ToArray())
        {
            if (_byId.TryGetValue(id, out var entry) && entry.Expires <= now)
            {
                RemoveLocked(entry);
            }
        }
    }

    private void RemoveLocked(PreparedEntry entry)
    {
        _byId.Remove(entry.Id);
        if (_byConnection.TryGetValue(entry.Connection, out var held))
        {
            held.Remove(entry.Id);
            if (held.Count == 0)
            {
                _byConnection.Remove(entry.Connection);
            }
        }
    }
}

/// <summary>The results running now, at most <c>MaxConcurrentResults</c> per connection (design 92 §3.1).</summary>
internal sealed class ResultSlots(int perConnection)
{
    private readonly Dictionary<string, int> _running = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Takes a slot for <paramref name="connection"/>, or refuses when it holds every one it may.</summary>
    public Slot Take(string connection)
    {
        lock (_gate)
        {
            var running = _running.GetValueOrDefault(connection);
            if (running >= perConnection)
            {
                throw Errors.Refuse(
                    StatusCode.ResourceExhausted,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"This connection is reading {running} results, the most MaxConcurrentResults allows. Wait for one to end before starting another."));
            }

            _running[connection] = running + 1;
            return new Slot(this, connection);
        }
    }

    /// <summary>How many results <paramref name="connection"/> is reading now.</summary>
    public int RunningFor(string connection)
    {
        lock (_gate)
        {
            return _running.GetValueOrDefault(connection);
        }
    }

    /// <summary>Raised when a result ends and gives its slot back, with the connection it belonged to.</summary>
    internal event Action<string>? Released;

    private void Release(string connection)
    {
        ReleaseLocked(connection);
        Released?.Invoke(connection);
    }

    private void ReleaseLocked(string connection)
    {
        lock (_gate)
        {
            var running = _running.GetValueOrDefault(connection) - 1;
            if (running <= 0)
            {
                _running.Remove(connection);
            }
            else
            {
                _running[connection] = running;
            }
        }
    }

    /// <summary>A result's slot, given back when disposed.</summary>
    public sealed class Slot(ResultSlots owner, string connection) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(connection);
            }
        }
    }
}
