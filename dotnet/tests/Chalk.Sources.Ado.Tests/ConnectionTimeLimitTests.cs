using System.Globalization;
using Chalk.Catalog;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// D397: a source leaves its time limit to the connection unless it is given one, and names the limit
/// that stopped a query, recognised by its code rather than its message. The fake provider stands in
/// for a driver: each command starts with its connection's own <c>CommandTimeout</c>, as a provider's
/// does from its connection string, and it raises what a driver raises — a SQLSTATE where the
/// provider sets one, as Npgsql's does, or only an error number of its own, as MySqlConnector's.
/// </summary>
public sealed class ConnectionTimeLimitTests
{
    private static readonly IReadOnlyList<ColumnDescriptor> Columns =
    [
        new() { Name = "id", Type = ChalkType.Int64() },
        new() { Name = "v", Type = ChalkType.Int64(nullable: true) },
    ];

    /// <summary>
    /// Unset, the default, ChalkQL sets no <c>CommandTimeout</c>, so the connection's own governs, in a
    /// scan and in a pushed query alike. Before D397, ChalkQL set thirty seconds over whatever the
    /// connection string said (F383).
    /// </summary>
    [Fact]
    public async Task An_unset_QueryTimeout_leaves_each_command_its_connections_own()
    {
        var provider = new FakeProvider { Rows = Rows(10), ConnectionCommandTimeout = 7 };
        var source = Build(provider);
        using var arena = new ExecutionArena();

        Assert.Null(SourceOptions.Default.QueryTimeout);
        Assert.Equal(10, await ScanAsync(source, arena, TestContext.Current.CancellationToken));
        Assert.Equal(10, await PushAsync(source, arena, Request(), TestContext.Current.CancellationToken));

        Assert.Equal([7, 7], provider.CommandTimeouts);
    }

    /// <summary>A limit ChalkQL is given goes on the command: in whole seconds, and 0 for none at all.</summary>
    [Fact]
    public async Task A_QueryTimeout_goes_on_each_command()
    {
        var limited = new FakeProvider { Rows = Rows(10), ConnectionCommandTimeout = 7 };
        var unlimited = new FakeProvider { Rows = Rows(10), ConnectionCommandTimeout = 7 };
        using var arena = new ExecutionArena();

        await ScanAsync(
            Build(limited, new SourceOptions { QueryTimeout = TimeSpan.FromSeconds(4.2) }),
            arena,
            TestContext.Current.CancellationToken);
        await ScanAsync(
            Build(unlimited, new SourceOptions { QueryTimeout = Timeout.InfiniteTimeSpan }),
            arena,
            TestContext.Current.CancellationToken);

        Assert.Equal([5], limited.CommandTimeouts);
        Assert.Equal([0], unlimited.CommandTimeouts);
    }

    /// <summary>
    /// A host's options for this engine can leave a source's limit to the connection over its builder's
    /// own (D397): no command timeout from ChalkQL, and no clock, so a query that waits longer than the
    /// builder's limit still answers.
    /// </summary>
    [Fact]
    public async Task A_host_can_leave_a_sources_limit_to_its_connection()
    {
        var provider = new FakeProvider
        {
            Rows = Rows(10),
            ConnectionCommandTimeout = 7,
            BeforeRow = (row, ct) => row == 3 ? Task.Delay(50, ct) : Task.CompletedTask,
        };
        var source = Build(provider, new SourceOptions { QueryTimeout = TimeSpan.FromMilliseconds(1) });
        using var arena = new ExecutionArena();

        var rows = await PushAsync(
            source, arena, Request(leftToConnection: true), TestContext.Current.CancellationToken);

        Assert.Equal(10, rows);
        Assert.Equal([7], provider.CommandTimeouts);
    }

    /// <summary>
    /// PostgreSQL's <c>statement_timeout</c> raises SQLSTATE 57014 (measured on PostgreSQL 16.13 with
    /// Npgsql 10.0.1): the connection's limit, and not ChalkQL's, so the exception says so and does not
    /// advise raising <c>QueryTimeout</c>.
    /// </summary>
    [Fact]
    public async Task A_statement_limit_the_database_enforced_is_the_connections()
    {
        var statementTimeout = new FakeDbException("57014: canceling statement due to statement timeout", "57014");
        var failure = await FailAsync(new FakeProvider { FailOnExecute = statementTimeout });

        var timeout = Assert.IsType<SourceTimeoutException>(failure);
        Assert.Equal(SourceTimeLimit.Connection, timeout.Limit);
        Assert.Null(timeout.Timeout);
        Assert.False(timeout.WhileOpening);
        Assert.Same(statementTimeout, timeout.InnerException);
        Assert.Contains("a time limit of its connection", timeout.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Raise SourceOptions.QueryTimeout", timeout.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Npgsql's own command timeout is an exception with a <see cref="TimeoutException"/> inside it
    /// (measured): the connection's limit too.
    /// </summary>
    [Fact]
    public async Task A_drivers_own_command_timeout_is_the_connections()
    {
        var failure = await FailAsync(new FakeProvider
        {
            FailOnExecute = new FakeDbException(
                "Exception while reading from stream", inner: new TimeoutException("Timeout during reading attempt")),
        });

        Assert.Equal(SourceTimeLimit.Connection, Assert.IsType<SourceTimeoutException>(failure).Limit);
    }

    /// <summary>
    /// MySqlConnector's timeouts carry only its own error codes: 3024 for <c>max_execution_time</c>, with
    /// the generic SQLSTATE HY000 (measured on MySQL 8.4.13 with MySqlConnector 3.0.0). ChalkQL names
    /// no provider, so it is a provider failure until the host's classifier says otherwise, as an EF
    /// Core provider package says for its driver.
    /// </summary>
    [Fact]
    public async Task A_drivers_own_code_is_a_time_limit_when_the_host_says_so()
    {
        var maxExecutionTime = new FakeDbException(
            "Query execution was interrupted, maximum statement execution time exceeded", "HY000", 3024);

        var unclassified = await FailAsync(new FakeProvider { FailOnExecute = maxExecutionTime });
        var classified = await FailAsync(
            new FakeProvider { FailOnExecute = maxExecutionTime },
            new AdoProviderTraits { IsTimeout = e => e is FakeDbException { Number: 3024 } });

        Assert.IsType<SourceExecutionException>(unclassified);
        Assert.Equal(SourceTimeLimit.Connection, Assert.IsType<SourceTimeoutException>(classified).Limit);
    }

    /// <summary>
    /// Microsoft's ODBC provider leaves <c>SqlState</c> null and keeps the code in its list of errors. The
    /// host says where: the failure answers with it, and 57014 is a time limit as it is anywhere else.
    /// </summary>
    [Fact]
    public async Task A_sqlstate_the_host_reads_is_the_failures()
    {
        var traits = new AdoProviderTraits { SqlState = e => e is FakeDbException { Number: 57014 or 42501 } own ? own.Number.ToString(CultureInfo.InvariantCulture) : null };

        var denied = await FailAsync(new FakeProvider { FailOnExecute = new FakeDbException("permission denied", number: 42501) }, traits);
        var stopped = await FailAsync(new FakeProvider { FailOnExecute = new FakeDbException("canceling statement", number: 57014) }, traits);
        var unread = await FailAsync(new FakeProvider { FailOnExecute = new FakeDbException("permission denied", "42000") }, traits);

        Assert.Equal("42501", Assert.IsType<SourceExecutionException>(denied).SqlState);
        Assert.Equal(SourceTimeLimit.Connection, Assert.IsType<SourceTimeoutException>(stopped).Limit);
        Assert.Equal("42000", Assert.IsType<SourceExecutionException>(unread).SqlState);
    }

    /// <summary>
    /// A message is not a code: MySqlConnector's command timeout says "Timeout" in its message and
    /// carries neither a SQLSTATE nor a <see cref="TimeoutException"/> (measured), and a server's
    /// messages change with its language. Before D397 the message alone made a timeout (F384).
    /// </summary>
    [Fact]
    public async Task A_message_that_says_timeout_is_not_a_time_limit()
    {
        var failure = await FailAsync(new FakeProvider
        {
            FailOnExecute = new FakeDbException("The Command Timeout expired before the operation completed.", number: -1),
        });

        Assert.IsType<SourceExecutionException>(failure);
    }

    /// <summary>
    /// The caller's cancellation is the caller's, whatever the provider makes of it: a cancelled
    /// PostgreSQL statement comes back as 57014, "canceling statement due to user request" (measured),
    /// which must not read as a time limit, nor as a provider failure.
    /// </summary>
    [Fact]
    public async Task A_cancelled_caller_is_cancelled_whatever_the_provider_reports()
    {
        using var cancelling = new CancellationTokenSource();
        var reached = new TaskCompletionSource();
        var userRequest = new FakeDbException("57014: canceling statement due to user request", "57014");
        var provider = new FakeProvider
        {
            Rows = Rows(1000),
            BeforeRow = async (row, ct) =>
            {
                if (row == 3)
                {
                    reached.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw userRequest;
                    }
                }
            },
        };
        var source = Build(provider);
        using var arena = new ExecutionArena();

        var reading = Task.Run(() => ScanAsync(source, arena, cancelling.Token));
        await reached.Task;
        await cancelling.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        Assert.Same(userRequest, cancelled.InnerException);
    }

    /// <summary>
    /// ChalkQL's own limit is named as its own, and says when the time ran out opening a connection, as
    /// waiting on an exhausted pool does, rather than reading.
    /// </summary>
    [Fact]
    public async Task ChalkQLs_own_limit_says_whether_it_ran_out_opening_or_reading()
    {
        var opening = new FakeProvider
        {
            Rows = Rows(10),
            BeforeOpen = ct => Task.Delay(Timeout.Infinite, ct),
        };
        var reading = new FakeProvider
        {
            Rows = Rows(10),
            BeforeRow = (row, ct) => row == 3 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask,
        };
        var limit = new SourceOptions { QueryTimeout = TimeSpan.FromMilliseconds(20) };

        var whileOpening = Assert.IsType<SourceTimeoutException>(await FailAsync(opening, options: limit));
        var whileReading = Assert.IsType<SourceTimeoutException>(await FailAsync(reading, options: limit));

        Assert.Equal(SourceTimeLimit.QueryTimeout, whileOpening.Limit);
        Assert.True(whileOpening.WhileOpening);
        Assert.Contains("opening a connection", whileOpening.Message, StringComparison.Ordinal);
        Assert.Equal(SourceTimeLimit.QueryTimeout, whileReading.Limit);
        Assert.False(whileReading.WhileOpening);
        Assert.Equal(TimeSpan.FromMilliseconds(20), whileReading.Timeout);
        Assert.Contains("Raise SourceOptions.QueryTimeout", whileReading.Message, StringComparison.Ordinal);
    }

    private static async Task<Exception> FailAsync(
        FakeProvider provider, AdoProviderTraits? traits = null, SourceOptions? options = null)
    {
        var source = Build(provider, options, traits);
        using var arena = new ExecutionArena();
        try
        {
            await ScanAsync(source, arena, TestContext.Current.CancellationToken);
        }
        catch (Exception failure)
        {
            return failure;
        }

        throw new Xunit.Sdk.XunitException("the scan did not fail");
    }

    private static AdoSource Build(
        FakeProvider provider, SourceOptions? options = null, AdoProviderTraits? traits = null)
    {
        var builder = new AdoSourceBuilder("fake", provider.Connect, "main").Dialect(DialectProfiles.Ansi);
        if (options is not null)
        {
            builder.Options(options);
        }

        if (traits is not null)
        {
            builder.Provider(traits);
        }

        builder.AddTable("t", Columns);
        return builder.Build();
    }

    private static ScanContext Context(ExecutionArena arena) => new() { Stats = new ExecutionStats(), Arena = arena };

    private static async Task<int> ScanAsync(AdoSource source, ExecutionArena arena, CancellationToken ct)
    {
        var scan = new ScanRequest
        {
            Table = "t",
            Projection = [0, 1],
            OutputSchema = ArrowTypeMapping.ToArrowSchema(Columns),
            BatchSize = 4,
        };
        var rows = 0;
        await foreach (var batch in source.ScanAsync(scan, Context(arena), ct))
        {
            rows += batch.Length;
            batch.Dispose();
        }

        return rows;
    }

    private static RemoteQueryRequest Request(bool leftToConnection = false) => new()
    {
        TimeoutLeftToConnection = leftToConnection,
        QueryText = "SELECT id, v FROM t",
        PushedPlan = new Chalk.Ir.Rel(),
        Parameters = [],
        ParameterTypes = [],
        OutputSchema = ArrowTypeMapping.ToArrowSchema(Columns),
        BatchSize = 4,
    };

    private static async Task<int> PushAsync(
        AdoSource source, ExecutionArena arena, RemoteQueryRequest request, CancellationToken ct)
    {
        var rows = 0;
        await foreach (var batch in source.ExecuteQueryAsync(request, Context(arena), ct))
        {
            rows += batch.Length;
            batch.Dispose();
        }

        return rows;
    }

    private static List<object?[]> Rows(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new object?[] { (long)i, (long)(i * 10) })];
}
