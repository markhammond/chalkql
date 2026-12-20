using System.Diagnostics;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// D397 over PostgreSQL, set up as a host sets up its pool: the time limits are in the connection
/// string, out of band, and ChalkQL leaves them to the connection unless it is given one of its own. A
/// view whose first row takes two and a half seconds stands in for a slow statement: one wait, since
/// Npgsql's command timeout is counted per wait for data. The limit that stops it is named: the
/// connection's, ChalkQL's, or the host's own token.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConnectionTimeLimitTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private readonly List<NpgsqlDataSource> _dataSources = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var dataSource in _dataSources)
        {
            await dataSource.DisposeAsync();
        }
    }

    /// <summary>
    /// PostgreSQL's <c>statement_timeout</c>, set as a startup option in the connection string, which
    /// survives the pool handing the connection out again: the server stops the statement, and ChalkQL
    /// reports the connection's limit, with none of its own.
    /// </summary>
    [Fact]
    public async Task A_statement_timeout_in_the_connection_string_stops_a_query_as_the_connections()
    {
        var ct = Skip();
        await using var engine = await EngineAsync(await SourceAsync("Options=-c statement_timeout=300"));
        var watch = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(() => ReadAsync(engine, ct));

        Assert.Equal(SourceTimeLimit.Connection, failure.Limit);
        Assert.Null(failure.Timeout);
        Assert.Contains(Chain(failure), e => e is PostgresException { SqlState: "57014" });
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"the database was waited out: {watch.Elapsed}");
    }

    /// <summary>
    /// Npgsql's own <c>Command Timeout</c>, from the connection string, governs when ChalkQL has no limit
    /// of its own (F383: ChalkQL used to set thirty seconds over it). It is the connection's limit too.
    /// </summary>
    [Fact]
    public async Task The_drivers_command_timeout_applies_when_ChalkQL_has_no_limit()
    {
        var ct = Skip();
        await using var engine = await EngineAsync(await SourceAsync("Command Timeout=1"));
        var watch = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(() => ReadAsync(engine, ct));

        Assert.Equal(SourceTimeLimit.Connection, failure.Limit);
        Assert.Contains(Chain(failure), e => e is TimeoutException);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2.5), $"the database was waited out: {watch.Elapsed}");
    }

    /// <summary>A <c>QueryTimeout</c> a source is given goes on the command, over the connection string's.</summary>
    [Fact]
    public async Task A_QueryTimeout_takes_over_from_the_drivers_command_timeout()
    {
        var ct = Skip();
        await using var engine = await EngineAsync(
            await SourceAsync("Command Timeout=1", new SourceOptions { QueryTimeout = TimeSpan.FromSeconds(30) }));

        Assert.Equal(2, await ReadAsync(engine, ct));
    }

    /// <summary>
    /// The deadline of an interactive request is the host's own token, shorter than the connection's
    /// backstop: the host sees its own cancellation, not a source failure and not a time limit.
    /// </summary>
    [Fact]
    public async Task A_hosts_token_shorter_than_the_connections_limit_is_the_hosts()
    {
        Skip();
        await using var engine = await EngineAsync(await SourceAsync("Options=-c statement_timeout=30000"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(engine, deadline.Token));

        Assert.True(deadline.IsCancellationRequested);
        Assert.DoesNotContain(Chain(cancelled), e => e is SourceTimeoutException or SourceExecutionException);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"the database was waited out: {watch.Elapsed}");
    }

    /// <summary>
    /// A host's options for this engine leave a source's limit to its connection over the builder's
    /// own: the builder's 100 ms never runs, and the connection's 300 ms is what stops the query.
    /// </summary>
    [Fact]
    public async Task A_host_can_leave_a_sources_limit_to_its_connection()
    {
        var ct = Skip();
        var source = await SourceAsync(
            "Options=-c statement_timeout=300", new SourceOptions { QueryTimeout = TimeSpan.FromMilliseconds(100) });
        await using var engine = await EngineAsync(source, new Dictionary<string, SourceOptions> { ["db"] = new() });

        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(() => ReadAsync(engine, ct));

        Assert.Equal(SourceTimeLimit.Connection, failure.Limit);
        Assert.Contains(Chain(failure), e => e is PostgresException { SqlState: "57014" });
    }

    private CancellationToken Skip()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        return TestContext.Current.CancellationToken;
    }

    private static async Task<long> ReadAsync(ChalkEngine engine, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync("SELECT id FROM waits", ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = 0L;
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        return rows;
    }

    private static IEnumerable<Exception> Chain(Exception failure)
    {
        for (var at = failure; at is not null; at = at.InnerException)
        {
            yield return at;
        }
    }

    private async Task<ChalkEngine> EngineAsync(
        ISourceRuntime source, IReadOnlyDictionary<string, SourceOptions>? hosts = null) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "connection-time-limit",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions
            {
                SourceOptions = hosts ?? new Dictionary<string, SourceOptions>(),
            },
        });

    private static int _databases;

    /// <summary>
    /// A database whose view <c>waits</c> answers two rows, the first after two and a half seconds,
    /// read through a data source whose connection string carries <paramref name="limits"/>.
    /// </summary>
    private async Task<ISourceRuntime> SourceAsync(string limits, SourceOptions? options = null)
    {
        var connection = postgres.Fixture.CreateDatabase(
            "connection_time_limit_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases));
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var create = new NpgsqlCommand(
                "CREATE TABLE items AS SELECT i::integer AS id FROM generate_series(1, 10) AS i;"
                + " ALTER TABLE items ALTER COLUMN id SET NOT NULL;"
                + " CREATE VIEW waits AS SELECT i.id FROM items AS i CROSS JOIN LATERAL (SELECT pg_sleep(CASE WHEN i.id = 1 THEN 2.5 ELSE 0 END)) AS s WHERE i.id < 3;",
                db);
            await create.ExecuteNonQueryAsync();
        }

        var limited = NpgsqlDataSource.Create(connection + ";" + limits);
        _dataSources.Add(limited);
        var builder = new AdoSourceBuilder("db", limited.CreateConnection, "public")
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .AddTable("waits", [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }]);
        if (options is not null)
        {
            builder.Options(options);
        }

        return builder.Build();
    }
}
