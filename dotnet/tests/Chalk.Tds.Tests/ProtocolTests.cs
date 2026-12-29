using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The protocol over a pair of streams in memory, driven by messages the tests build: no port is opened.
/// What Microsoft's client cannot be made to send is tested here, and the answers are read token by token.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ProtocolTests(SharedSidecar sidecar)
{
    private const ushort DoneFinal = 0x0000;
    private const ushort DoneError = 0x0002;
    private const ushort DoneCount = 0x0010;
    private const ushort DoneAttention = 0x0020;

    [Fact]
    public async Task A_client_logs_in_and_a_statement_answers_with_its_columns_rows_and_count()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.OpenAsync();
        Assert.Equal(PreLogin.EncryptOn, client.ServerEncryption);
        await client.LoginAsync();

        var answer = await client.BatchAsync("SELECT Id, Symbol, Live, Note FROM trades WHERE Id IN (2, 4) ORDER BY Id");

        Assert.Empty(answer.Errors);
        Assert.Equal(["Id", "Symbol", "Live", "Note"], answer.Columns);
        Assert.Equal<object?[]>([[2, "GBP", true, TradeOf(2).Note], [4, "JPY", true, null]], answer.Rows);
        Assert.Equal((DoneCount, 2L), Assert.Single(answer.Done));
        var login = Assert.Single(host.Logins);
        Assert.Equal("chalk.example", login.ServerName);
        Assert.Equal("203.0.113.7", login.Address!.ToString());
    }

    /// <summary>A client that cannot encrypt is told encryption is required, and the connection ends there.</summary>
    [Fact]
    public async Task A_client_that_cannot_encrypt_is_turned_away_before_it_logs_in()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);

        await using var client = await RawClient.OverAsync(host.Connect(), encryption: PreLogin.EncryptNotSupported);

        Assert.Equal(PreLogin.EncryptRequired, client.ServerEncryption);
        Assert.True(await client.ClosedAsync());
        Assert.Empty(host.Logins);
    }

    /// <summary>A login sent in the clear, where the TLS handshake belongs, is never read as a login.</summary>
    [Fact]
    public async Task A_login_sent_in_the_clear_is_not_read()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = RawClient.Bare(host.Connect());
        await client.SendAsync(TdsMessageType.PreLogin, [0x01, 0x00, 6, 0x00, 1, 0xFF, PreLogin.EncryptOff], status: 0);
        Assert.NotNull(await client.Transport.ReadMessageAsync(Ct));

        await client.SendAsync(TdsMessageType.Login, new byte[94], status: 0);

        Assert.True(await client.ClosedAsync());
        Assert.Empty(host.Logins);
        Assert.Contains("interrupted by a packet that does not carry it", host.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_that_does_not_begin_as_the_protocol_does_is_closed()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = RawClient.Bare(host.Connect());

        await client.SendBatchAsync("SELECT Id FROM trades");

        Assert.True(await client.ClosedAsync());
        Assert.Empty(host.Requests);
        Assert.Contains("did not begin with a pre-login message", host.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_the_host_refuses_fails_in_its_words_and_ends_the_connection()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.OpenAsync();

        var (number, message) = await client.LoginRefusedAsync(password: "not-the-key");

        Assert.Equal(18456, number);
        Assert.Equal("The user name or connection key was not accepted.", message);
        Assert.True(await client.ClosedAsync());
    }

    /// <summary>
    /// A login of a kind no module reads is told so: the operating system's sign-in, where the host has no
    /// module for it, or a Microsoft account. No module decides it, and the connection ends.
    /// </summary>
    [Theory]
    [InlineData(true, false, "does not take that kind of sign-in")]
    [InlineData(false, true, "does not take a Microsoft account")]
    public async Task A_login_no_module_reads_is_told_to_choose_another_kind(bool integrated, bool federated, string says)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.OpenAsync();

        var (number, message) = await client.LoginRefusedAsync(integrated, federated);

        Assert.Equal(18456, number);
        Assert.Contains(says, message, StringComparison.Ordinal);
        Assert.True(await client.ClosedAsync());
        Assert.Empty(host.Logins);
    }

    /// <summary>A connection that says nothing is closed when its time to log in is up.</summary>
    [Fact]
    public async Task A_connection_that_does_not_log_in_is_closed()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine, loginTimeout: TimeSpan.FromMilliseconds(300));
        await using var client = await host.OpenAsync();

        Assert.True(await client.ClosedAsync());
        Assert.Contains("did not log in in time", host.Log.All, StringComparison.Ordinal);
        Assert.Empty(host.Logins);
    }

    /// <summary>Before it has logged in, a client may send only a little: a long message ends the connection.</summary>
    [Fact]
    public async Task A_long_message_before_login_is_not_read()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.OpenAsync();

        try
        {
            await client.SendAsync(TdsMessageType.Login, new byte[TdsTransport.BeforeLogin + 1], status: 0);
        }
        catch (IOException)
        {
            // The server may close before the whole message is written.
        }

        Assert.True(await client.ClosedAsync());
        Assert.Contains("is longer than", host.Log.All, StringComparison.Ordinal);
        Assert.Empty(host.Logins);
    }

    [Fact]
    public async Task A_statement_that_fails_is_an_error_and_a_done_that_says_so()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        var answer = await client.BatchAsync("SELECT nope FROM trades");

        var (number, message) = Assert.Single(answer.Errors);
        Assert.Equal(50_000, number);
        Assert.Contains("nope", message, StringComparison.Ordinal);
        Assert.Equal(DoneError, Assert.Single(answer.Done).Status);
        Assert.Equal<object?[]>([[5]], (await client.BatchAsync("SELECT Id FROM trades WHERE Id = 5")).Rows);
    }

    /// <summary>A cancel that arrives when nothing runs is acknowledged all the same, as a client that cancels late expects.</summary>
    [Fact]
    public async Task An_attention_when_nothing_runs_is_acknowledged()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        await client.AttentionAsync();
        var answer = await client.ReadAsync();

        Assert.Equal(DoneAttention, Assert.Single(answer.Done).Status);
    }

    /// <summary>
    /// A cancel stops the statement, and is answered in two messages, as SQL Server answers it: what there was
    /// of the statement's answer, then the acknowledgement. Microsoft's JDBC driver waits for both.
    /// </summary>
    [Fact]
    public async Task An_attention_stops_the_statement_and_is_acknowledged()
    {
        var valve = new Valve(pauseAt: 40);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        await client.SendBatchAsync("SELECT Id, Val FROM gauge");
        await valve.Paused.Task.WaitAsync(Ct);
        await client.AttentionAsync();
        await host.SeenAsync("attention");
        valve.Open();
        var answer = await client.ReadAsync();
        var acknowledged = await client.ReadAsync();

        Assert.Empty(answer.Errors);
        Assert.Equal(DoneFinal, Assert.Single(answer.Done).Status);
        Assert.Empty(acknowledged.Rows);
        Assert.Equal(DoneAttention, Assert.Single(acknowledged.Done).Status);
        Assert.True(valve.Read < Gauges.Total / 2, $"the source read {valve.Read} of {Gauges.Total} rows after the cancel");
        Assert.Equal<object?[]>([[7, 70]], (await client.BatchAsync("SELECT Id, Val FROM gauge WHERE Id = 7")).Rows);
    }

    /// <summary>One statement runs at a time. A second request sent while one runs ends the connection, and the first with it.</summary>
    [Fact]
    public async Task A_second_request_while_one_runs_ends_the_connection()
    {
        var valve = new Valve(pauseAt: 40);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        await client.SendBatchAsync("SELECT Id, Val FROM gauge");
        await valve.Paused.Task.WaitAsync(Ct);
        await client.SendBatchAsync("SELECT Id FROM gauge WHERE Id = 1");
        await host.SeenAsync("dropped");
        valve.Open();
        await host.EndedAsync();

        Assert.True(valve.Read < Gauges.Total / 2, $"the source read {valve.Read} of {Gauges.Total} rows");
        Assert.Contains("a second request while one was running", host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>
    /// A value that arrives without a name, as Microsoft's JDBC driver sends every one, is for the parameter
    /// declared in its place: when the statement runs once, when it is prepared, and when it runs again.
    /// </summary>
    [Fact]
    public async Task A_value_without_a_name_is_for_the_parameter_declared_in_its_place()
    {
        const string Sql = "SELECT Id FROM trades WHERE Id > @P0 AND Id < @P1 ORDER BY Id";
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        var once = await client.CallAsync(TdsRpc.ExecuteSql, Sql, "@P0 int,@P1 int", 2, 5);
        var prepared = await client.CallAsync(TdsRpc.PrepareAndExecute, Sql, "@P0 int, @P1 decimal(38, 2)", 5, 8);
        var again = await client.CallAsync(TdsRpc.Execute, null, null, Assert.Single(prepared.Returned), 7, 10);
        var tooMany = await client.CallAsync(TdsRpc.ExecuteSql, Sql, "@P0 int", 2, 5);
        var tooFew = await client.CallAsync(TdsRpc.ExecuteSql, Sql, "@P0 int,@P1 int", 2);
        var fewerAgain = await client.CallAsync(TdsRpc.Execute, null, null, Assert.Single(prepared.Returned), 7);

        Assert.Equal<object?[]>([[3], [4]], once.Rows);
        Assert.Equal<object?[]>([[6], [7]], prepared.Rows);
        Assert.Equal<object?[]>([[8], [9]], again.Rows);
        Assert.Contains("value 2 without a name", Assert.Single(tooMany.Errors).Message, StringComparison.Ordinal);
        Assert.Contains("uses the parameter @P1", Assert.Single(tooFew.Errors).Message, StringComparison.Ordinal);
        Assert.Contains("uses the parameter @P1", Assert.Single(fewerAgain.Errors).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("@P0 int", "@P0")]
    [InlineData(" @P0 decimal(38, 2) , @P1\tnvarchar(4000),@P2 int OUTPUT", "@P0 @P1 @P2")]
    public void Declared_names_are_read_in_order(string? declarations, string names) =>
        Assert.Equal(names, string.Join(' ', TdsRequests.DeclaredNames(declarations)));

    /// <summary>A call with its parameter runs; two calls in one request are refused by name, and the connection goes on.</summary>
    [Fact]
    public async Task One_call_runs_and_two_in_one_request_are_refused()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        var two = await client.ExecuteSqlAsync("SELECT Id FROM trades WHERE Id = @id", "@id", 3, twice: true);
        var one = await client.ExecuteSqlAsync("SELECT Id FROM trades WHERE Id = @id", "@id", 3);

        Assert.Contains("Several procedure calls in one request", Assert.Single(two.Errors).Message, StringComparison.Ordinal);
        Assert.Empty(two.Rows);
        Assert.Empty(one.Errors);
        Assert.Equal<object?[]>([[3]], one.Rows);
        Assert.Equal(2, one.Done.Count);
    }

    /// <summary>The reset a pooled connection asks for with its next request is acknowledged, and the request answered.</summary>
    [Fact]
    public async Task A_reset_is_acknowledged_with_the_request_it_came_on()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        var plain = await client.BatchAsync("SELECT Id FROM trades WHERE Id = 1");
        var reset = await client.BatchAsync("SELECT Id FROM trades WHERE Id = 1", status: 0x08);

        Assert.DoesNotContain((byte)18, plain.EnvironmentChanges);
        Assert.Contains((byte)18, reset.EnvironmentChanges);
        Assert.Equal<object?[]>([[1]], reset.Rows);
    }

    [Fact]
    public async Task A_message_of_no_known_type_ends_the_connection()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = MemoryHost.Start(engine);
        await using var client = await host.LoggedInAsync();

        await client.SendAsync(0x55, [1, 2, 3], status: 0);

        Assert.True(await client.ClosedAsync());
        Assert.Contains("is not one this server reads", host.Log.All, StringComparison.Ordinal);
    }
}
