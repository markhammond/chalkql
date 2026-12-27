using Chalk.Client;
using Chalk.Sources.Poco;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// What surrounds a statement: its failure in ChalkQL's words, a cancel, the pool's reset, and the requests
/// this server refuses by name because ChalkQL has nothing to run them with.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class RequestTests(SharedSidecar sidecar)
{
    private const int Total = Gauges.Total;

    [Fact]
    public async Task A_statement_that_fails_says_why_in_chalkqls_words()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var failure = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT nope FROM trades"));

        Assert.Equal(50_000, failure.Number);
        Assert.Equal(16, failure.Class);
        Assert.Contains("nope", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A failed statement costs the connection nothing: the next one runs.</summary>
    [Fact]
    public async Task The_connection_goes_on_after_a_failure()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT FROM WHERE"));
        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = @id", ("@id", "not a number")));
        var rows = await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 5");

        Assert.Equal([5], Assert.Single(rows));
        Assert.Single(host.Logins);
    }

    /// <summary>
    /// A source that fails is the server's problem, and its message may quote what the source said: the
    /// client is given a correlation id, and the detail goes to the log under that id. The rows already
    /// sent stand, and the connection goes on.
    /// </summary>
    [Fact]
    public async Task A_failing_sources_detail_is_only_logged()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var fuse = new Fuse();
        var source = new PocoSourceBuilder("brittle")
            .AddTable("items", new[] { new Brittle(1, fuse) }, t => t.Ignore(b => b.Fuse))
            .AddTable("sound", new[] { new Trade2(7) })
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        fuse.Armed = true;
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var failure = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT Id, Secret FROM items"));

        Assert.Equal(50_000, failure.Number);
        Assert.DoesNotContain(Brittle.Detail, failure.Message, StringComparison.Ordinal);
        var correlation = System.Text.RegularExpressions.Regex.Match(failure.Message, "correlation id ([0-9a-f-]{36})").Groups[1].Value;
        Assert.NotEmpty(correlation);
        Assert.Contains(host.Log.Lines, l => l.Text.Contains(correlation, StringComparison.Ordinal) && l.Text.Contains(Brittle.Detail, StringComparison.Ordinal));
        Assert.Equal([7], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM sound")));
    }

    /// <summary>
    /// The host is asked again before each request. When it no longer welcomes the caller, as when a sign-in
    /// has ended, the request fails in the host's words and nothing runs; the connection stays, and runs the
    /// next request once the caller is welcome again.
    /// </summary>
    [Fact]
    public async Task A_login_that_ends_takes_effect_on_the_next_request()
    {
        string? ended = null;
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(
            engine, _ => TdsLoginResult.Accept("alice", null, _ => ValueTask.FromResult(Volatile.Read(ref ended))));
        await using var connection = await host.OpenAsync();
        Assert.Equal([1], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 1")));

        Volatile.Write(ref ended, "Sign in at https://chalk.example/signin, then refresh.");
        var statement = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 2"));
        var call = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = @id", ("@id", 2)));
        var ran = host.Requests.Count(r => r.Kind is "batch" or "statement");
        Volatile.Write(ref ended, null);
        var again = await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 3");

        Assert.Contains("Sign in at https://chalk.example/signin, then refresh.", statement.Message, StringComparison.Ordinal);
        Assert.Contains("Sign in at https://chalk.example/signin, then refresh.", call.Message, StringComparison.Ordinal);
        Assert.Equal(1, ran);
        Assert.Equal([3], Assert.Single(again));
        Assert.Single(host.Logins);
        Assert.Contains("request refused for subject alice", host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>ChalkQL reads and never writes, so a transaction has nothing to hold: it is refused by name.</summary>
    [Fact]
    public async Task A_transaction_is_refused_by_name()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var failure = await Assert.ThrowsAsync<SqlException>(async () => await connection.BeginTransactionAsync(Ct));

        Assert.Contains("Transactions are not supported", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_procedure_is_refused_by_name()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("settle_trades", connection) { CommandType = System.Data.CommandType.StoredProcedure };

        var failure = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(Ct));

        Assert.Contains("settle_trades", failure.Message, StringComparison.Ordinal);
        Assert.Contains("is not one this server has", failure.Message, StringComparison.Ordinal);
        Assert.Equal([1], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 1")));
    }

    /// <summary>
    /// A cancel reaches the statement while it runs: the source stops being read, the client is told the
    /// statement was cancelled, and the connection goes on.
    /// </summary>
    [Fact]
    public async Task A_cancel_stops_the_statement_and_keeps_the_connection()
    {
        var valve = new Valve(pauseAt: 40);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("SELECT Id, Val FROM gauge", connection);

        var running = Task.Run(() => TdsHost.QueryAsync(connection, command), Ct);
        await valve.Paused.Task.WaitAsync(Ct);
        command.Cancel();
        await host.SeenAsync("attention");
        valve.Open();

        var failure = await Assert.ThrowsAsync<SqlException>(() => running);
        Assert.Contains("cancel", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(valve.Read < Total / 2, $"the source read {valve.Read} of {Total} rows after the cancel");
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        Assert.Equal(Total, Convert.ToInt32(
            Assert.Single(await TdsHost.QueryAsync(connection, "SELECT COUNT(*) FROM gauge"))[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The same with a reader that does not await, cancelled with rows already read: it fails, and never ends
    /// as though the rows it had were all there were.
    /// </summary>
    [Fact]
    public async Task A_cancel_part_way_through_a_result_is_never_its_end()
    {
        var valve = new Valve(pauseAt: 3_000);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("SELECT Id, Val FROM gauge", connection);
        var read = 0;

        var running = Task.Run(
            () =>
            {
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    read++;
                }
            },
            Ct);
        await valve.Paused.Task.WaitAsync(Ct);
        command.Cancel();
        await host.SeenAsync("attention");
        valve.Open();

        var failure = await Assert.ThrowsAsync<SqlException>(() => running);
        Assert.Contains("cancel", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(read, 1, Total - 1);
        Assert.Equal([7, 70], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id, Val FROM gauge WHERE Id = 7")));
    }

    /// <summary>
    /// A client that goes away while its statement runs, closed in order or killed, takes the statement
    /// with it: the source stops being read, and nothing runs on for nobody.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_goes_away_stops_its_statement(bool abruptly)
    {
        var valve = new Valve(pauseAt: 40);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = await TdsHost.StartAsync(engine);
        await using var client = await RawClient.ConnectAsync(host.Port);
        await client.LoginAsync();

        await client.SendBatchAsync("SELECT Id, Val FROM gauge");
        await valve.Paused.Task.WaitAsync(Ct);
        client.Drop(abruptly);
        await host.SeenAsync("dropped");
        valve.Open();
        await host.LoggedAsync("closed");

        Assert.True(valve.Read < Total / 2, $"the source read {valve.Read} of {Total} rows after its client went away");
    }

    /// <summary>The client's own time limit arrives as a cancel, and ends the statement the same way.</summary>
    [Fact]
    public async Task The_clients_time_limit_stops_the_statement()
    {
        var valve = new Valve(pauseAt: 40);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("SELECT Id, Val FROM gauge", connection) { CommandTimeout = 1 };

        var running = Task.Run(() => TdsHost.QueryAsync(connection, command), Ct);
        await valve.Paused.Task.WaitAsync(Ct);
        await host.SeenAsync("attention");
        valve.Open();

        var failure = await Assert.ThrowsAsync<SqlException>(() => running);
        Assert.Equal(-2, failure.Number);
        Assert.True(valve.Read < Total / 2, $"the source read {valve.Read} of {Total} rows after the time limit");
    }

    /// <summary>A pooled connection is logged in once; handed out again, it is reset and runs the next statement.</summary>
    [Fact]
    public async Task A_pooled_connection_is_reset_and_used_again()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        for (var i = 1; i <= 3; i++)
        {
            await using var connection = await host.OpenAsync(pooling: true);
            Assert.Equal([i], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = @id", ("@id", i))));
        }

        Assert.Single(host.Logins);
    }

    /// <summary>Two connections run at once, each its own statements.</summary>
    [Fact]
    public async Task Connections_run_side_by_side()
    {
        await using var engine = await EngineAsync(sidecar, count: 2_000);
        await using var host = await TdsHost.StartAsync(engine);

        var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            var rows = await host.QueryAsync("SELECT Id FROM trades WHERE Id > @from ORDER BY Id", ("@from", i * 100));
            return rows.Count;
        }));

        Assert.Equal(Enumerable.Range(0, 8).Select(i => 2_000 - (i * 100)), counts);
    }

    /// <summary>
    /// A row whose second column fails when it is read, once armed, with a detail no client may see. The
    /// source reads every row when it is built, for its statistics, so it is armed after that.
    /// </summary>
    public sealed class Brittle(int id, Fuse fuse)
    {
        public const string Detail = "the vault code is 4711";

        public int Id { get; } = id;

        public Fuse Fuse { get; } = fuse;

        public string Secret => Fuse.Armed ? throw new InvalidOperationException(Detail) : "fine";
    }

    public sealed class Fuse
    {
        public volatile bool Armed;
    }

    public sealed record Trade2(int Id);
}
