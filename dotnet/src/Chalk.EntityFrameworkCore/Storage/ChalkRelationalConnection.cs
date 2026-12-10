using System.Data.Common;
using Chalk.Client;
using Chalk.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Storage;

/// <summary>
/// EF Core's connection over a ChalkQL one (design 83 §3.1): made by the configured data source, or the
/// host's own, carrying the principal's context (§3.8, §12.4).
/// </summary>
/// <remarks>
/// The context in force is the one <c>Database.SetChalkContext</c> set for this request, else the one
/// configured. When a pooled <c>DbContext</c> goes back to its pool, EF Core resets this connection, and
/// the context goes back to the configured one (D382): a request that sets none is then refused on an
/// entitled data source, never served as the last principal.
/// </remarks>
internal sealed class ChalkRelationalConnection : RelationalConnection
{
    private readonly ChalkOptionsExtension _options;
    private readonly RequestContext? _configuredContext;
    private RequestContext? _context;
    private RequestContext? _preparedFor;

    public ChalkRelationalConnection(RelationalConnectionDependencies dependencies)
        : base(dependencies)
    {
        _options = dependencies.ContextOptions.FindExtension<ChalkOptionsExtension>() ?? throw Refusals.NoDataSource();
        var given = _options.Connection as ChalkConnection;
        _configuredContext = _options.Context ?? given?.Context;
        _context = _configuredContext;
        _preparedFor = _options.PreparedFor;
        if (given is not null)
        {
            Carry(given);
        }
    }

    /// <summary>Sets the principal's context for this request (D382), on the connection and every command after.</summary>
    public void SetContext(RequestContext? context)
    {
        _context = context;
        Carry((ChalkConnection)DbConnection);
    }

    /// <summary>Sets what this request's statements are prepared for (§2.10).</summary>
    public void SetPreparedFor(RequestContext? preparedFor)
    {
        _preparedFor = preparedFor;
        Carry((ChalkConnection)DbConnection);
    }

    protected override DbConnection CreateDbConnection()
    {
        var connection = (_options.DataSource ?? throw Refusals.NoDataSource()).CreateConnection();
        Carry(connection);
        return connection;
    }

    protected override void ResetState(bool disposeDbConnection)
    {
        base.ResetState(disposeDbConnection);
        Restore();
    }

    protected override async ValueTask ResetStateAsync(bool disposeDbConnection)
    {
        await base.ResetStateAsync(disposeDbConnection).ConfigureAwait(false);
        Restore();
    }

    /// <summary>Back to the configured context and preparation, as a pooled context leaves a request.</summary>
    private void Restore()
    {
        _context = _configuredContext;
        _preparedFor = _options.PreparedFor;
        Carry((ChalkConnection)DbConnection);
    }

    private void Carry(ChalkConnection connection)
    {
        connection.Context = _context;
        connection.PreparedFor = _preparedFor;
    }
}
