using System.Collections.Concurrent;
using System.Data.Common;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// ChalkQL as an ADO.NET data source: the connections, commands and readers of
/// <c>System.Data.Common</c> over an engine the host built (design 83, D379).
/// </summary>
/// <remarks>
/// <para>
/// Make one with <c>engine.AsDataSource()</c>, or <c>entitled.AsDataSource()</c> over an engine an
/// access policy wraps, whose rules then hold for every command. The engine is the data source's
/// state: its sources, its planner and its policy. A connection string cannot build one, so a
/// connection comes from the data source, or names one registered with
/// <see cref="Register(string, ChalkDataSource)"/> (<c>Data Source=name</c>).
/// </para>
/// <para>
/// Opening and closing a connection does no I/O, and the engine stays the host's: disposing the data
/// source drops its prepared statements and its registration, and leaves the engine running.
/// </para>
/// <para>
/// ChalkQL has no statements that change data, so every command reads. A host changes data through
/// its sources.
/// </para>
/// </remarks>
public sealed class ChalkDataSource : DbDataSource
{
    private static readonly ConcurrentDictionary<string, ChalkDataSource> Registry =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    private string? _name;
    private bool _disposed;

    internal ChalkDataSource(StatementHost host, ChalkDataSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.StatementCacheSize);
        ArgumentNullException.ThrowIfNull(options.Prepare);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Prepare.PlanCacheSize);
        if (options.Prepare.ParameterTypes is not null)
        {
            throw new ArgumentException(
                "ChalkDataSourceOptions.Prepare declares parameter types, which a data source cannot "
                + "hold for every statement: each command declares its own, from its parameters' "
                + "ChalkType or DbType. Leave PrepareOptions.ParameterTypes unset.",
                nameof(options));
        }

        Host = host;
        Options = options;
        Statements = new StatementCache(options.StatementCacheSize);
        Log = host.Engine.LoggerFactory.CreateLogger(DataLog.Category);
    }

    /// <summary>The engine the data source runs statements on.</summary>
    public ChalkEngine Engine => Host.Engine;

    /// <summary>True when an access policy wraps the engine, so every statement is prepared under it.</summary>
    public bool IsEntitled => Host.Entitled;

    /// <summary>The name the data source is registered under, or null.</summary>
    public string? Name
    {
        get
        {
            lock (_gate)
            {
                return _name;
            }
        }
    }

    /// <summary>
    /// <c>Data Source=name</c> when the data source is registered, and empty when it is not: a connection
    /// string can only name a data source, never describe one.
    /// </summary>
    public override string ConnectionString => Name is { } name ? $"Data Source={name}" : string.Empty;

    /// <summary>How many prepared statements the data source holds now.</summary>
    public int CachedStatements => Statements.Count;

    internal StatementHost Host { get; }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    internal ChalkDataSourceOptions Options { get; }

    /// <summary>What a statement is prepared for, to be run with <paramref name="context"/>.</summary>
    internal RequestContext? Canonical(RequestContext? context) =>
        context is null ? null
        : Options.CanonicalContext is not { } canonical ? context.Shape()
        : canonical(context) ?? throw new InvalidOperationException(
            $"{CanonicalContextName} gave no context. Nothing was run.");

    internal const string CanonicalContextName =
        nameof(ChalkDataSourceOptions) + "." + nameof(ChalkDataSourceOptions.CanonicalContext);

    internal StatementCache Statements { get; }

    /// <summary>The provider's logger, from the engine's factory, under <c>Chalk.Data</c>.</summary>
    internal Microsoft.Extensions.Logging.ILogger Log { get; }

    /// <summary>
    /// Registers <paramref name="dataSource"/> as <paramref name="name"/>, for a tool that takes only a
    /// connection string: a <see cref="ChalkConnection"/> given <c>Data Source=name</c> opens on it.
    /// </summary>
    /// <remarks>
    /// A name is held by one data source at a time, and a data source holds one name; either taken
    /// already is refused. Disposing the data source, or <see cref="Unregister(string)"/>, frees the
    /// name. Names match regardless of case.
    /// </remarks>
    public static void Register(string name, ChalkDataSource dataSource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(dataSource);
        lock (dataSource._gate)
        {
            ObjectDisposedException.ThrowIf(dataSource._disposed, dataSource);
            if (dataSource._name is { } held)
            {
                throw new InvalidOperationException(
                    $"This data source is already registered as '{held}'. Unregister it first to "
                    + $"register it as '{name}'.");
            }

            if (!Registry.TryAdd(name, dataSource))
            {
                throw new InvalidOperationException(
                    $"Another data source is registered as '{name}'. Unregister it first, or choose "
                    + "another name.");
            }

            dataSource._name = name;
        }
    }

    /// <summary>Frees <paramref name="name"/>. False when no data source holds it.</summary>
    public static bool Unregister(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Registry.TryRemove(name, out var dataSource))
        {
            return false;
        }

        lock (dataSource._gate)
        {
            dataSource._name = null;
        }

        return true;
    }

    /// <summary>The data source registered as <paramref name="name"/>, or null.</summary>
    public static ChalkDataSource? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Registry.TryGetValue(name, out var dataSource) ? dataSource : null;
    }

    public new ChalkConnection CreateConnection() => (ChalkConnection)CreateDbConnection();

    public new ChalkConnection OpenConnection() => (ChalkConnection)OpenDbConnection();

    public new async ValueTask<ChalkConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
        (ChalkConnection)await OpenDbConnectionAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>A command on a connection of its own, opened now and closed when the command is disposed.</summary>
    public new ChalkCommand CreateCommand(string? commandText = null) => (ChalkCommand)CreateDbCommand(commandText);

    protected override DbConnection CreateDbConnection()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        return new ChalkConnection(this);
    }

    protected override DbCommand CreateDbCommand(string? commandText = null)
    {
        var connection = OpenConnection();
        return new ChalkCommand(commandText, connection) { OwnsConnection = true };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            string? name;
            lock (_gate)
            {
                _disposed = true;
                name = _name;
            }

            if (name is not null && Registry.TryGetValue(name, out var held) && ReferenceEquals(held, this))
            {
                Unregister(name);
            }

            Statements.Clear();
        }

        base.Dispose(disposing);
    }

    protected override ValueTask DisposeAsyncCore()
    {
        Dispose(disposing: true);
        return ValueTask.CompletedTask;
    }
}
