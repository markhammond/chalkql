using System.Data;
using Apache.Arrow.Flight.Server;
using Chalk.Client;
using Chalk.Data;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql;

/// <summary>
/// Statements, prepared and run through the ADO.NET provider's data source (design 92 §9 t): one statement
/// cache, and one set of rules for parameters, stale plans and refusals, shared with every ADO.NET host.
/// </summary>
/// <remarks>
/// <para>
/// A statement's shape comes from a reader opened with <see cref="CommandBehavior.SchemaOnly"/>, and its
/// rows from <see cref="ChalkDataReader.ReadBatchAsync"/>, batch by batch as the engine produces them. The
/// call's cancellation token is the command's, so a client that cancels, disconnects or passes its
/// deadline stops the work in the sources too.
/// </para>
/// <para>
/// One thing the data source does not say is what a statement's parameters are: ADO.NET has no call for
/// it. A prepared statement's parameter schema is therefore read from a prepare on the engine, with the
/// same prepare options and the same context shape the data source uses.
/// </para>
/// </remarks>
internal sealed class Statements(EndpointState state)
{
    /// <summary>The columns <paramref name="sql"/> would return for <paramref name="caller"/>.</summary>
    public async Task<IReadOnlyList<WireColumn>> ShapeAsync(Caller caller, string sql, CancellationToken ct)
    {
        await LogAsync("prepare", caller, sql, ct).ConfigureAwait(false);
        await using var connection = Open(caller);
        await using var command = Command(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false);
        return ColumnsOf(reader);
    }

    /// <summary>
    /// <paramref name="sql"/> prepared on the engine for <paramref name="caller"/>, through the access policy
    /// when there is one, for what the data source cannot say: its parameters. Prepared for the context's
    /// shape, as the data source prepares a command.
    /// </summary>
    public async Task<PreparedQuery> PrepareAsync(Caller caller, string sql, CancellationToken ct)
    {
        await LogAsync("prepare", caller, sql, ct).ConfigureAwait(false);
        var preparedFor = caller.Context?.Shape();
        return state.Entitled is { } entitled
            ? (await entitled.PrepareAsync(sql, preparedFor, state.PrepareOptions, ct).ConfigureAwait(false)).Query
            : await state.Engine.PrepareAsync(sql, preparedFor, state.PrepareOptions, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="sql"/> with <paramref name="values"/> bound to <paramref name="parameters"/>, and
    /// writes each batch to <paramref name="stream"/> as it is produced.
    /// </summary>
    public async Task RunAsync(
        Caller caller,
        string sql,
        IReadOnlyList<ParameterDescriptor> parameters,
        ParameterStyle style,
        object?[]? values,
        FlightServerRecordBatchStreamWriter stream,
        CancellationToken ct)
    {
        await LogAsync("run", caller, sql, ct).ConfigureAwait(false);
        await using var connection = Open(caller);
        await using var command = Command(sql, connection);
        if (values is not null)
        {
            for (var i = 0; i < values.Length; i++)
            {
                command.Parameters.Add(style == ParameterStyle.Named
                    ? new ChalkParameter("@" + parameters[i].Name, values[i])
                    : new ChalkParameter(null, values[i]));
            }
        }

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.Default, ct).ConfigureAwait(false);
        var columns = ColumnsOf(reader);
        var schema = Wire.SchemaOf(columns, caller.Native);
        await stream.SetupStream(schema).ConfigureAwait(false);
        while (await reader.ReadBatchAsync(ct).ConfigureAwait(false) is { } batch)
        {
            try
            {
                // The gRPC stream's back-pressure is the reader's pace: the next batch is asked for once
                // this one is written.
                await stream.WriteAsync(Wire.Convert(batch, schema, columns, caller.Native)).ConfigureAwait(false);
            }
            finally
            {
                batch.Dispose();
            }
        }
    }

    public static IReadOnlyList<WireColumn> ColumnsOf(ChalkDataReader reader) =>
        [.. reader.GetColumnSchema().Cast<ChalkDbColumn>().Select(c => new WireColumn(c.ColumnName, c.ChalkType, c.Disclosure))];

    private ChalkConnection Open(Caller caller)
    {
        var connection = state.DataSource.CreateConnection();
        connection.Open();
        connection.Context = caller.Context;
        return connection;
    }

    /// <summary>
    /// A command with no clock of its own unless the host set <see cref="ChalkFlightSqlOptions.StatementTimeout"/>:
    /// the client's deadline and the host's limits govern.
    /// </summary>
    private ChalkCommand Command(string sql, ChalkConnection connection) => new(sql, connection)
    {
        CommandTimeout = state.Options.StatementTimeout is { } limit
            ? (int)Math.Max(1, Math.Ceiling(limit.TotalSeconds))
            : 0,
    };

    /// <summary>
    /// The statement, redacted, at <see cref="LogLevel.Debug"/>: every literal a keyed pseudonym, by the
    /// engine's own redaction. Never the text itself, and nothing at all when the level is off.
    /// </summary>
    private async ValueTask LogAsync(string call, Caller caller, string sql, CancellationToken ct)
    {
        if (!state.Log.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        string text;
        try
        {
            text = (await state.Engine.RedactSqlAsync(sql, ct).ConfigureAwait(false)).Sql;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            text = "(withheld: the statement could not be redacted)";
        }

        EndpointLog.Statement(state.Log, call, caller.Subject, text);
    }
}
