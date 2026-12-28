using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Chalk.Client;
using Chalk.Sources;

namespace Chalk.Data;

/// <summary>A ChalkQL statement, run on a <see cref="ChalkConnection"/>.</summary>
/// <remarks>
/// <para>
/// The statement is prepared once per data source and kept: the next command with the same text,
/// declared parameter types and context finds its plan. <see cref="Prepare"/> prepares it now, and
/// otherwise the first execution does.
/// </para>
/// <para>
/// Parameters bind by the style the text uses: <c>@name</c> by name, <c>?</c> and <c>$1</c> by
/// position in <see cref="Parameters"/>. A statement uses one style.
/// </para>
/// <para>
/// ChalkQL has no statements that change data, so <see cref="ExecuteNonQuery"/> is refused; a query
/// runs through <see cref="DbCommand.ExecuteReader()"/> or <see cref="ExecuteScalar"/>.
/// </para>
/// </remarks>
public sealed class ChalkCommand : DbCommand
{
    private string _text = string.Empty;
    private int _timeout = 30;
    private ChalkConnection? _connection;
    private CommandRun? _running;

    public ChalkCommand()
    {
    }

    public ChalkCommand(string? commandText)
    {
        CommandText = commandText;
    }

    public ChalkCommand(string? commandText, ChalkConnection? connection)
    {
        CommandText = commandText;
        _connection = connection;
    }

    [AllowNull]
    public override string CommandText
    {
        get => _text;
        set => _text = value ?? string.Empty;
    }

    /// <summary>
    /// Seconds the command may take, from the start of the call that prepares or runs it until its
    /// reader is closed: 30 by default, 0 for no limit. Past it, the command is cancelled with a
    /// <see cref="CommandTimeoutException"/>.
    /// </summary>
    public override int CommandTimeout
    {
        get => _timeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _timeout = value;
        }
    }

    /// <summary><see cref="System.Data.CommandType.Text"/>, the only kind: ChalkQL runs statements as text.</summary>
    public override CommandType CommandType
    {
        get => CommandType.Text;
        set
        {
            if (value != CommandType.Text)
            {
                throw new NotSupportedException(
                    $"ChalkQL runs a command as text, and has no {value} command. Write the statement "
                    + "in CommandText.");
            }
        }
    }

    public override bool DesignTimeVisible { get; set; }

    public override UpdateRowSource UpdatedRowSource { get; set; }

    public new ChalkConnection? Connection
    {
        get => _connection;
        set => _connection = value;
    }

    public new ChalkParameterCollection Parameters { get; } = new();

    protected override DbConnection? DbConnection
    {
        get => _connection;
        set => _connection = value switch
        {
            null => null,
            ChalkConnection chalk => chalk,
            _ => throw new ArgumentException(
                $"A ChalkCommand runs on a ChalkConnection, and this is a {value.GetType().Name}.",
                nameof(value)),
        };
    }

    protected override DbParameterCollection DbParameterCollection => Parameters;

    protected override DbTransaction? DbTransaction
    {
        get => null;
        set
        {
            if (value is not null)
            {
                throw new ArgumentException(
                    "ChalkQL has no transactions, so a command cannot run in one.", nameof(value));
            }
        }
    }

    /// <summary>The connection this command opened for itself, closed when the command is disposed.</summary>
    internal bool OwnsConnection { get; init; }

    /// <summary>
    /// Whether the data source keeps the statement prepared for the next command with its text. Off for one
    /// whose answer is kept instead, so that it takes no place a caller's own statement would have.
    /// </summary>
    internal bool KeepsStatement { get; init; } = true;

    /// <summary>The database the statement may write before a schema, for an endpoint whose clients do; null for none.</summary>
    internal string? Database { get; init; }

    /// <summary>
    /// Whether the statement this command last prepared or ran is totally ordered, and what leaves its order
    /// open (design 86, D385), when the data source prepares with
    /// <see cref="PrepareOptions.TotalOrdering"/> at <see cref="TotalOrderingPolicy.Report"/> or
    /// <see cref="TotalOrderingPolicy.Require"/>; null before that, and when it is off.
    /// </summary>
    public TotalOrderingAssessment? TotalOrdering => Volatile.Read(ref _totalOrdering);

    private TotalOrderingAssessment? _totalOrdering;

    public new ChalkParameter CreateParameter() => new();

    protected override DbParameter CreateDbParameter() => CreateParameter();

    /// <summary>Prepares the statement now, for the parameters the command holds.</summary>
    public override void Prepare() => Blocking.Run(() => new ValueTask(PrepareAsync(CancellationToken.None)));

    /// <summary>Prepares the statement now, for the parameters the command holds.</summary>
    public override async Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        using var run = Start(cancellationToken);
        try
        {
            await StatementAsync(run).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (run.TimedOut)
        {
            throw run.Timeout(e);
        }
        catch (ChalkException e)
        {
            DataLog.Refused(run.Source.Log, e.Code, e.SqlState);
            throw;
        }
    }

    /// <summary>The statement's parameters, each as the statement uses it, without values for any.</summary>
    internal async Task<IReadOnlyList<Client.ParameterDescriptor>> DescribeParametersAsync(CancellationToken cancellationToken)
    {
        using var run = Start(cancellationToken);
        try
        {
            return (await StatementAsync(run).ConfigureAwait(false)).Statement.Parameters;
        }
        catch (OperationCanceledException e) when (run.TimedOut)
        {
            throw run.Timeout(e);
        }
        catch (ChalkException e)
        {
            DataLog.Refused(run.Source.Log, e.Code, e.SqlState);
            throw;
        }
    }

    public new ChalkDataReader ExecuteReader() => (ChalkDataReader)base.ExecuteReader();

    public new ChalkDataReader ExecuteReader(CommandBehavior behavior) => (ChalkDataReader)base.ExecuteReader(behavior);

    public new Task<ChalkDataReader> ExecuteReaderAsync() => ExecuteReaderAsync(CommandBehavior.Default, CancellationToken.None);

    public new Task<ChalkDataReader> ExecuteReaderAsync(CancellationToken cancellationToken) =>
        ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);

    public new Task<ChalkDataReader> ExecuteReaderAsync(CommandBehavior behavior) =>
        ExecuteReaderAsync(behavior, CancellationToken.None);

    public new async Task<ChalkDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
        await ExecuteCoreAsync(behavior, cancellationToken).ConfigureAwait(false);

    /// <summary>The first column of the first row, <see cref="DBNull.Value"/> when it is NULL, or null with no rows.</summary>
    public override object? ExecuteScalar() => Blocking.Run(() => new ValueTask<object?>(ExecuteScalarAsync(CancellationToken.None)));

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        await using var reader = await ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0
            ? reader.GetValue(0)
            : null;
    }

    /// <summary>Refused: ChalkQL has no statements that change data.</summary>
    public override int ExecuteNonQuery() => throw NoNonQuery();

    /// <summary>Refused: ChalkQL has no statements that change data.</summary>
    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) => Task.FromException<int>(NoNonQuery());

    /// <summary>Cancels the command's run, if it has one; does nothing otherwise.</summary>
    public override void Cancel() => Volatile.Read(ref _running)?.Cancel();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        Blocking.Run(() => ExecuteCoreAsync(behavior, CancellationToken.None));

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior, CancellationToken cancellationToken) =>
        await ExecuteCoreAsync(behavior, cancellationToken).ConfigureAwait(false);

    protected override void Dispose(bool disposing)
    {
        if (disposing && OwnsConnection)
        {
            _connection?.Dispose();
        }

        base.Dispose(disposing);
    }

    private async ValueTask<ChalkDataReader> ExecuteCoreAsync(CommandBehavior behavior, CancellationToken ct)
    {
        var run = Start(ct);
        try
        {
            PreparedQuery statement;
            StatementOutcome outcome;
            QueryExecution execution;
            var again = false;
            while (true)
            {
                var epoch = run.Source.Host.Engine.Catalog.Epoch;
                (statement, var key, outcome) = await StatementAsync(run, again).ConfigureAwait(false);
                if (behavior.HasFlag(CommandBehavior.SchemaOnly))
                {
                    return ChalkDataReader.SchemaOnly(this, statement, behavior, run);
                }

                try
                {
                    execution = await RunAsync(statement, run).ConfigureAwait(false);
                    break;
                }
                catch (StalePlanException)
                {
                    if (again && !await run.Source.Host.Engine.MovedPastAsync(epoch, ct).ConfigureAwait(false))
                    {
                        throw;
                    }

                    // A policy changed, or a table the statement reads changed shape, after it was found or
                    // prepared: prepare it again, once for each such change.
                    run.Source.Statements.Drop(key, statement);
                    again = true;
                }
            }

            execution.Activity?.SetTag("chalkql.statement_cache.hit", outcome == StatementOutcome.Held);
            return new ChalkDataReader(this, statement, execution, behavior, run);
        }
        catch (OperationCanceledException e) when (run.TimedOut)
        {
            run.Dispose();
            throw run.Timeout(e);
        }
        catch (ChalkException e)
        {
            DataLog.Refused(run.Source.Log, e.Code, e.SqlState);
            run.Dispose();
            throw;
        }
        catch
        {
            run.Dispose();
            throw;
        }
    }

    private CommandRun Start(CancellationToken ct)
    {
        var connection = _connection
            ?? throw new InvalidOperationException("The command has no connection. Set Connection first.");
        var source = connection.OpenDataSource;
        if (string.IsNullOrWhiteSpace(_text))
        {
            throw new InvalidOperationException("The command has no text. Set CommandText first.");
        }

        foreach (ChalkParameter parameter in Parameters)
        {
            if (parameter.Direction != ParameterDirection.Input)
            {
                throw new NotSupportedException(
                    $"Parameter '{parameter.ParameterName}' is {parameter.Direction}, and a ChalkQL "
                    + "statement takes only input parameters: it returns its rows, nothing else.");
            }
        }

        var run = new CommandRun(this, connection, source, _timeout, ct);
        Volatile.Write(ref _running, run);
        return run;
    }

    internal void Finished(CommandRun run) => Interlocked.CompareExchange(ref _running, null, run);

    private async ValueTask<(PreparedQuery Statement, StatementKey Key, StatementOutcome Outcome)> StatementAsync(
        CommandRun run, bool stale = false)
    {
        var declared = DeclaredTypes.For(_text, Parameters, run.Source.Options.Prepare.Dialect);
        var preparedFor = run.PreparedFor;
        var key = new StatementKey(_text, DeclaredTypes.Describe(declared), preparedFor?.PlanKey ?? string.Empty, Database);
        var options = run.Source.Options.Prepare;
        if (Database is not null)
        {
            options = options with { Database = Database };
        }

        if (declared is not null)
        {
            options = options with { ParameterTypes = declared };
        }

        var text = _text;
        var (statement, outcome) = KeepsStatement
            ? await run.Source.Statements
                .GetAsync(key, token => run.Source.Host.PrepareAsync(text, preparedFor, options, token), run.Token)
                .ConfigureAwait(false)
            : (await run.Source.Host.PrepareAsync(text, preparedFor, options, run.Token).ConfigureAwait(false), StatementOutcome.Prepared);
        if (stale && outcome == StatementOutcome.Prepared)
        {
            outcome = StatementOutcome.PreparedAgain;
        }

        switch (outcome)
        {
            case StatementOutcome.Prepared:
                DataLog.Prepared(run.Source.Log, statement.PlanDigest);
                break;
            case StatementOutcome.PreparedAgain:
                DataLog.PreparedAgain(run.Source.Log, statement.PlanDigest);
                break;
        }

        // Once per statement, when it was prepared rather than found (D385).
        if (outcome != StatementOutcome.Held && statement.TotalOrdering is { IsTotal: false } open)
        {
            DataLog.NotTotallyOrdered(
                run.Source.Log,
                statement.PlanDigest,
                string.Join("; ", open.Reasons.Select(r => $"{r.Kind} at {r.Operator}")));
        }

        Volatile.Write(ref _totalOrdering, statement.TotalOrdering);
        return (statement, key, outcome);
    }

    private ValueTask<QueryExecution> RunAsync(PreparedQuery statement, CommandRun run)
    {
        var engine = run.Source.Host.Engine;
        switch (statement.ParameterStyle)
        {
            case ParameterStyle.None:
                return engine.ExecutePositionalAsync(statement, run.Context, null, run.Token, run.Request);
            case ParameterStyle.Named:
                var named = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (ChalkParameter parameter in Parameters)
                {
                    named[ChalkParameterCollection.Bare(parameter.ParameterName)] = parameter.Bound;
                }

                return engine.ExecuteNamedAsync(statement, run.Context, named, run.Token, run.Request);
            default:
                var values = new object?[Parameters.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = Parameters[i].Bound;
                }

                return engine.ExecutePositionalAsync(statement, run.Context, values, run.Token, run.Request);
        }
    }

    private static NotSupportedException NoNonQuery() =>
        new("ChalkQL has no statements that change data, so ExecuteNonQuery has nothing to run. Run a "
            + "query with ExecuteReader or ExecuteScalar, and change data through its source.");
}

/// <summary>
/// One run of a command: its connection and data source, and the token that cancels it, on the
/// caller's token, <see cref="ChalkCommand.Cancel"/> or the command's timeout. A reader takes it over
/// and disposes it when closed, since reading counts against the timeout too.
/// </summary>
internal sealed class CommandRun : IDisposable
{
    private readonly ChalkCommand _command;
    private readonly CancellationTokenSource _cancel;
    private readonly int _timeout;
    private int _disposed;

    public CommandRun(ChalkCommand command, ChalkConnection connection, ChalkDataSource source, int timeout, CancellationToken ct)
    {
        _command = command;
        Connection = connection;
        Source = source;

        // A plan prepared for the values carries them, and is run with no context but for whom it runs; one
        // prepared for a shape, all of it or the names left open, is run with the values the connection holds.
        (PreparedFor, Context, Request) = connection.Contexts();
        _timeout = timeout;
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Caller = ct;
        if (timeout > 0)
        {
            _cancel.CancelAfter(TimeSpan.FromSeconds(timeout));
        }
    }

    public ChalkConnection Connection { get; }

    public ChalkDataSource Source { get; }

    /// <summary>The context the statement is prepared for, as the connection held it when the run started.</summary>
    public RequestContext? PreparedFor { get; }

    /// <summary>The context the run binds, or null when the plan carries its values.</summary>
    public RequestContext? Context { get; }

    /// <summary>Whose run it is, when the plan carries its values and may have been made for another's request; null otherwise.</summary>
    public RequestContext? Request { get; }

    public CancellationToken Token => _cancel.Token;

    public CancellationToken Caller { get; }

    /// <summary>True when the timeout, and not the caller or <see cref="ChalkCommand.Cancel"/>, cancelled the run.</summary>
    public bool TimedOut => _cancel.IsCancellationRequested && !Caller.IsCancellationRequested && !Cancelled;

    private bool Cancelled { get; set; }

    public void Cancel()
    {
        Cancelled = true;
        try
        {
            _cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run finished as it was cancelled.
        }
    }

    public CommandTimeoutException Timeout(Exception inner)
    {
        DataMetrics.Timeouts.Add(1);
        DataLog.TimedOut(Source.Log, _timeout);
        return new(TimeSpan.FromSeconds(_timeout), inner);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _command.Finished(this);
            _cancel.Dispose();
        }
    }
}
