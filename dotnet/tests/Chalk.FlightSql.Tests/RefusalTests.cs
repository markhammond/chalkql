using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Sql;
using Arrow.Flight.Protocol.Sql;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// What ChalkQL has nothing to run for is refused by name (design 92 §3.1): statements that change data,
/// bulk ingest, transactions and Substrait plans, and the Flight calls a Flight SQL client does not need.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class RefusalTests(SharedSidecar sidecar)
{
    private static readonly Apache.Arrow.Schema Empty = new([], null);

    /// <summary>
    /// <c>CommandStatementUpdate</c>, as JDBC's and ODBC's drivers send an update, is refused by name before
    /// anything is planned.
    /// </summary>
    [Fact]
    public async Task An_update_command_is_refused_by_name()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var descriptor = FlightDescriptor.CreateCommandDescriptor(Any.Pack(new CommandStatementUpdate { Query = "DELETE FROM trades" }).ToByteArray());

        var put = await host.Flight().StartPut(descriptor, Empty);
        await put.RequestStream.CompleteAsync();
        var refused = await FailsAsync(() => put.ResponseStream.MoveNext(Ct));

        Assert.True(refused.StatusCode == StatusCode.Unimplemented, $"{refused.StatusCode}: {refused.Status.Detail}");
        Assert.Contains("CommandStatementUpdate", refused.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("no statements that change data", refused.Status.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// A statement that changes data sent as a query's text is the planner's to refuse: the endpoint never
    /// reads SQL. (arrow-dotnet's <c>ExecuteUpdateAsync</c> sends an update this way.)
    /// </summary>
    [Fact]
    public async Task A_statement_that_changes_data_sent_as_a_query_is_refused_by_the_planner()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql().ExecuteAsync("DELETE FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.NotNull(Trailer(refused, "chalkql-code"));
    }

    [Theory]
    [InlineData(typeof(CommandPreparedStatementUpdate))]
    [InlineData(typeof(CommandStatementIngest))]
    [InlineData(typeof(CommandStatementSubstraitPlan))]
    public async Task Commands_that_change_data_or_are_not_SQL_are_refused_by_name(System.Type command)
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var message = (IMessage)Activator.CreateInstance(command)!;
        var descriptor = FlightDescriptor.CreateCommandDescriptor(Any.Pack(message).ToByteArray());

        var info = await FailsAsync(() => host.Flight().GetInfo(descriptor).ResponseAsync);
        var put = await host.Flight().StartPut(descriptor, Empty);
        await put.RequestStream.CompleteAsync();
        var putRefused = await FailsAsync(() => put.ResponseStream.MoveNext(Ct));

        Assert.True(info.StatusCode == StatusCode.Unimplemented, $"{info.StatusCode}: {info.Status.Detail}");
        Assert.Equal(StatusCode.Unimplemented, putRefused.StatusCode);
        Assert.Contains(message.Descriptor.Name == "CommandStatementIngest" ? "bulk ingest" : message.Descriptor.Name == "CommandStatementSubstraitPlan" ? "Substrait" : message.Descriptor.Name, info.Status.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SqlAction.BeginTransactionRequest)]
    [InlineData("EndTransaction")]
    [InlineData("BeginSavepoint")]
    [InlineData("EndSavepoint")]
    public async Task Transactions_are_refused_by_name(string action)
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var call = host.Flight().DoAction(new FlightAction(action, Any.Pack(new ActionBeginTransactionRequest()).ToByteArray()));
        var refused = await FailsAsync(() => call.ResponseStream.MoveNext(Ct));

        Assert.Equal(StatusCode.Unimplemented, refused.StatusCode);
        Assert.Contains(action, refused.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("no transactions", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CreatePreparedSubstraitPlan", "Substrait")]
    [InlineData(SqlAction.CancelFlightInfoRequest, "cancelling the call")]
    [InlineData("CancelQuery", "cancelling the call")]
    [InlineData("RenewFlightEndpoint", "not an action")]
    public async Task Other_actions_are_refused_saying_what_to_do(string action, string says)
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var call = host.Flight().DoAction(new FlightAction(action, ByteString.Empty));
        var refused = await FailsAsync(() => call.ResponseStream.MoveNext(Ct));

        Assert.Equal(StatusCode.Unimplemented, refused.StatusCode);
        Assert.Contains(says, refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_DoPut_with_no_descriptor_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var put = host.Flight().StartPut(FlightDescriptor.CreateCommandDescriptor(System.Array.Empty<byte>()));
        await put.RequestStream.CompleteAsync();
        var refused = await FailsAsync(() => put.ResponseStream.MoveNext(Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
    }

    [Fact]
    public async Task The_actions_listed_are_the_two_it_takes()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var call = host.Flight().ListActions();
        var actions = new List<string>();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            actions.Add(call.ResponseStream.Current.Type);
        }

        Assert.Equal([SqlAction.CreateRequest, SqlAction.CloseRequest], actions);
    }

    [Fact]
    public async Task ListFlights_and_DoExchange_are_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var flights = host.Flight().ListFlights();
        var listRefused = await FailsAsync(() => flights.ResponseStream.MoveNext(Ct));
        var exchange = host.Flight().DoExchange(FlightDescriptor.CreatePathDescriptor("x"));
        var exchangeRefused = await FailsAsync(() => exchange.ResponseStream.MoveNext(Ct));

        Assert.Equal(StatusCode.Unimplemented, listRefused.StatusCode);
        Assert.Equal(StatusCode.Unimplemented, exchangeRefused.StatusCode);
    }
}
