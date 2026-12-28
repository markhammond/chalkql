using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>A connection to a <see cref="ChalkDataSource"/>: commands run on its engine, under its context.</summary>
/// <remarks>
/// <para>
/// Opening and closing does no I/O: the engine is already running. A connection made by
/// <see cref="ChalkDataSource.CreateConnection"/> opens on that data source; one made from a
/// connection string opens on the data source registered under the name it gives
/// (<c>Data Source=name</c>).
/// </para>
/// <para>
/// Under an access policy, <see cref="Context"/> is the principal's: each command is prepared for
/// <see cref="PreparedFor"/>, which is that context itself unless the data source or the connection says
/// otherwise, so the principal is given all that the policy gives them. However plans are shared, a command
/// runs with the context's own values.
/// </para>
/// <para>
/// There are no transactions: ChalkQL cannot yet hold one version of the tables across commands, and
/// a transaction that held nothing would promise what it does not keep. Each command reads the tables
/// as they stand when it starts.
/// </para>
/// </remarks>
public sealed class ChalkConnection : DbConnection
{
    private static readonly string Version =
        typeof(ChalkEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ChalkEngine).Assembly.GetName().Version?.ToString()
        ?? string.Empty;

    private readonly List<ChalkDataReader> _readers = [];
    private ChalkDataSource? _source;
    private string _connectionString = string.Empty;
    private string? _name;
    private ConnectionState _state = ConnectionState.Closed;
    private bool _disposed;
    private RequestContext? _preparedFor;

    /// <summary>A connection with no data source yet: give it a connection string before opening it.</summary>
    public ChalkConnection()
    {
    }

    /// <summary>A connection to the data source registered under the name <paramref name="connectionString"/> gives.</summary>
    public ChalkConnection(string? connectionString)
    {
        ConnectionString = connectionString;
    }

    internal ChalkConnection(ChalkDataSource source)
    {
        _source = source;
        _name = source.Name;
        _connectionString = source.ConnectionString;
    }

    /// <summary>
    /// <c>Data Source=name</c>: the registered data source to open on. Set only while the connection is
    /// closed. A key other than <c>Data Source</c> is refused, since a connection string can only name
    /// a data source.
    /// </summary>
    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != ConnectionState.Closed)
            {
                throw new InvalidOperationException(
                    "The connection string of an open connection cannot change. Close the connection first.");
            }

            var builder = new ChalkConnectionStringBuilder(value ?? string.Empty);
            _connectionString = value ?? string.Empty;
            _name = string.IsNullOrEmpty(builder.DataSource) ? null : builder.DataSource;
            _source = null;
        }
    }

    /// <summary>Empty: ChalkQL has no database to name. Tables are named by their schema.</summary>
    public override string Database => string.Empty;

    /// <summary>The name of the data source the connection opens on, or empty when it has none.</summary>
    public override string DataSource => _name ?? _source?.Name ?? string.Empty;

    /// <summary>The ChalkQL version.</summary>
    public override string ServerVersion => Version;

    public override ConnectionState State => _state;

    /// <summary>
    /// The request context commands run with: under an access policy, the principal's. Null runs with
    /// none. It may change between commands.
    /// </summary>
    public RequestContext? Context { get; set; }

    /// <summary>
    /// The context each command's plan is prepared for: by default what
    /// <see cref="ChalkDataSourceOptions.CanonicalContext"/> makes of <see cref="Context"/>, which is the
    /// context itself unless the host says otherwise, so its values are folded into the plan. Set
    /// <c>Context.Shape()</c> for a plan that serves every context of that shape, or
    /// <c>Context.Shape(names)</c> to leave only the named entries open.
    /// </summary>
    /// <remarks>
    /// The values of <see cref="Context"/> are the ones a command runs with. When this holds others, as when
    /// it was set for a caller and <see cref="Context"/> has changed since or been cleared, the command is refused.
    /// </remarks>
    public RequestContext? PreparedFor
    {
        get => _preparedFor ?? (_source is { } source ? source.Canonical(Context) : Context);
        set => _preparedFor = value;
    }

    /// <summary>
    /// What a command is prepared for and what it is run with, each held to <see cref="Context"/>: the values
    /// a run binds, for a plan that leaves some open, and the request it is, for one that carries them.
    /// </summary>
    internal (RequestContext? PreparedFor, RequestContext? Run, RequestContext? Request) Contexts()
    {
        var preparedFor = PreparedFor;
        var open = preparedFor is not null && (preparedFor.ShapeOnly || preparedFor.ShapeNames.Count > 0);

        // With no context, a plan that leaves names open is refused by the engine, which has nothing to bind them
        // to. One that carries its values asks for nothing, so it is held here to a context that binds none.
        var run = preparedFor is null || (Context is null && open)
            ? Context
            : _preparedFor is null
                ? (Context ?? RequestContext.Empty).BoundFor(
                    preparedFor,
                    ChalkDataSource.CanonicalContextName,
                    "It may leave a name open, or put a list's rows in another order: it says which callers share a plan, "
                    + "and not what a caller may see, which is for the caller's own context to say.")
                : (Context ?? RequestContext.Empty).BoundFor(
                    preparedFor,
                    nameof(ChalkConnection) + "." + nameof(PreparedFor),
                    "A plan gives the rows of the caller whose values it carries. Set it again whenever Context changes, or set it to null.");
        return (preparedFor, open ? run : null, open ? null : Context);
    }

    /// <summary>The data source the open connection runs on.</summary>
    internal ChalkDataSource OpenDataSource =>
        _state == ConnectionState.Open && _source is { } source
            ? source
            : throw new InvalidOperationException("The connection is not open. Open it first.");

    protected override DbProviderFactory DbProviderFactory => ChalkProviderFactory.Instance;

    public override void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_state == ConnectionState.Open)
        {
            throw new InvalidOperationException("The connection is already open.");
        }

        _source ??= Resolve();
        ObjectDisposedException.ThrowIf(_source.IsDisposed, _source);
        _state = ConnectionState.Open;
        OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
    }

    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Open();
        return Task.CompletedTask;
    }

    /// <summary>Closes the connection, and any reader still open on it. Closing a closed connection does nothing.</summary>
    public override void Close()
    {
        if (_state == ConnectionState.Closed)
        {
            return;
        }

        ChalkDataReader[] open;
        lock (_readers)
        {
            open = [.. _readers];
            _readers.Clear();
        }

        foreach (var reader in open)
        {
            reader.Close();
        }

        _state = ConnectionState.Closed;
        OnStateChange(new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));
    }

    /// <summary>Refused: ChalkQL has no database to change to.</summary>
    public override void ChangeDatabase(string databaseName) =>
        throw new NotSupportedException(
            "ChalkQL has no database to change to: a statement names a table by its schema.");

    public new ChalkCommand CreateCommand() => new() { Connection = this };

    /// <summary>
    /// The metadata collections: <c>MetaDataCollections</c>, <c>DataSourceInformation</c>,
    /// <c>DataTypes</c>, <c>Restrictions</c>, <c>ReservedWords</c>, <c>Tables</c>, <c>Columns</c> and
    /// <c>Indexes</c>, the last three from the engine's catalog.
    /// </summary>
    public override DataTable GetSchema() => GetSchema(DbMetaDataCollectionNames.MetaDataCollections);

    public override DataTable GetSchema(string collectionName) => GetSchema(collectionName, []);

    /// <remarks>
    /// Under an access policy, <c>Tables</c>, <c>Columns</c> and <c>Indexes</c> are refused: nothing yet
    /// says which tables and columns a context may read across the whole catalog. A statement's shape
    /// says what it may read: read <c>GetSchemaTable()</c> from a reader opened with
    /// <see cref="CommandBehavior.SchemaOnly"/>.
    /// </remarks>
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues)
    {
        ArgumentNullException.ThrowIfNull(collectionName);
        return SchemaCollections.Get(OpenDataSource, collectionName, restrictionValues ?? []);
    }

    /// <summary>
    /// Refused: ChalkQL cannot yet hold one version of the tables across commands, and a transaction
    /// that held nothing would promise what it does not keep.
    /// </summary>
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException(
            "ChalkQL has no transactions: it cannot yet hold one version of the tables across "
            + "commands, and each command reads the tables as they stand when it starts. ChalkQL has "
            + "no statements that change data either, so there is nothing to commit.");

    protected override DbCommand CreateDbCommand() => CreateCommand();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            Close();
            _disposed = true;
        }

        base.Dispose(disposing);
    }

    internal void Opened(ChalkDataReader reader)
    {
        lock (_readers)
        {
            _readers.Add(reader);
        }
    }

    internal void Closed(ChalkDataReader reader)
    {
        lock (_readers)
        {
            _readers.Remove(reader);
        }
    }

    private ChalkDataSource Resolve()
    {
        if (_name is null)
        {
            throw new InvalidOperationException(
                "The connection has no data source. Make it with dataSource.CreateConnection(), or give "
                + "it a connection string naming a registered data source: Data Source=name.");
        }

        return ChalkDataSource.Find(_name)
            ?? throw new InvalidOperationException(
                $"No ChalkQL data source is registered as '{_name}'. Register one with "
                + "ChalkDataSource.Register, or make the connection from the data source.");
    }
}
