using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Sql;
using Apache.Arrow.Types;
using Arrow.Flight.Protocol.Sql;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using static Chalk.FlightSql.Tests.Calls;
using Field = Apache.Arrow.Field;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// Prepared statements (design 92 §3.1): the parameter schema from the statement's parameter types, one row
/// of values bound with <c>DoPut</c>, and a handle that is sealed, self-describing and bound to the
/// connection it was issued to.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PreparedStatementTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_prepared_statement_runs_and_closes()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var state = (EndpointState)host.Services.GetService(typeof(EndpointState))!;

        var prepared = await host.Sql().PrepareAsync("SELECT Id, Symbol FROM trades WHERE Live ORDER BY Id", cancellationToken: Ct);
        Assert.Equal(["Id", "Symbol"], prepared.DatasetSchema.FieldsList.Select(f => f.Name));
        Assert.Empty(prepared.ParameterSchema.FieldsList);
        Assert.Equal(1, state.Prepared.Count);

        var (_, batches) = await ReadAsync(host.Flight(), await prepared.ExecuteAsync(cancellationToken: Ct));
        Assert.Equal([2, 4, 6, 8, 10, 12], Column(batches, "Id"));

        await prepared.CloseAsync(cancellationToken: Ct);
        Assert.Equal(0, state.Prepared.Count);
    }

    [Fact]
    public async Task Positional_parameters_bind_one_row()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var prepared = await host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Symbol = ? AND Qty > ? ORDER BY Id", cancellationToken: Ct);
        Assert.Equal(2, prepared.ParameterSchema.FieldsList.Count);
        Assert.IsType<StringType>(prepared.ParameterSchema.GetFieldByIndex(0).DataType);
        Assert.IsType<Int64Type>(prepared.ParameterSchema.GetFieldByIndex(1).DataType);

        prepared.SetParameters(Row(("p1", "EUR"), ("p2", 300L)));
        var (_, first) = await ReadAsync(host.Flight(), await prepared.ExecuteAsync(cancellationToken: Ct));
        Assert.Equal([6, 9, 12], Column(first, "Id"));

        prepared.SetParameters(Row(("p1", "JPY"), ("p2", 0L)));
        var (_, second) = await ReadAsync(host.Flight(), await prepared.ExecuteAsync(cancellationToken: Ct));
        Assert.Equal([1, 4, 7, 10], Column(second, "Id"));
    }

    [Fact]
    public async Task Named_parameters_bind_by_their_names()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var prepared = await host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Desk = @desk AND Id <= @upto ORDER BY Id", cancellationToken: Ct);
        Assert.Equal(["desk", "upto"], prepared.ParameterSchema.FieldsList.Select(f => f.Name));

        prepared.SetParameters(Row(("desk", 1), ("upto", 6)));
        var (_, batches) = await ReadAsync(host.Flight(), await prepared.ExecuteAsync(cancellationToken: Ct));
        Assert.Equal([1, 3, 5], Column(batches, "Id"));
    }

    [Fact]
    public async Task A_result_is_refused_until_its_parameters_are_bound()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var prepared = await host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Id = ?", cancellationToken: Ct);

        var refused = await FailsAsync(() => prepared.ExecuteAsync(cancellationToken: Ct));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("none are bound", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task More_than_one_row_of_values_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var prepared = await host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Id = ?", cancellationToken: Ct);
        var ids = new Int32Array.Builder().Append(1).Append(2).Build();
        prepared.SetParameters(new RecordBatch(new Schema([new Field("p1", Int32Type.Default, true)], null), [ids], 2));

        var refused = await FailsAsync(() => prepared.ExecuteAsync(cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Contains("binds one row", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_number_of_values_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var prepared = await host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Id = ? OR Id = ?", cancellationToken: Ct);
        prepared.SetParameters(Row(("p1", 1)));

        var refused = await FailsAsync(() => prepared.ExecuteAsync(cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Contains("takes 2 parameters, and 1 were bound", refused.Status.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// A ticket asked for with one binding is refused once the values are bound again: the result would
    /// otherwise run with values the client did not ask it with.
    /// </summary>
    [Fact]
    public async Task A_ticket_is_refused_once_its_parameters_are_bound_again()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var prepared = await host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Id = ?", cancellationToken: Ct);
        prepared.SetParameters(Row(("p1", 1)));
        var first = await prepared.ExecuteAsync(cancellationToken: Ct);
        prepared.SetParameters(Row(("p1", 2)));
        var second = await prepared.ExecuteAsync(cancellationToken: Ct);

        var refused = await FailsAsync(() => ReadAsync(host.Flight(), first));
        var (_, rows) = await ReadAsync(host.Flight(), second);

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Equal([2], Column(rows, "Id"));
    }

    [Fact]
    public async Task A_handle_presented_by_another_subject_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var handle = await HandleAsync(host, "alice", "SELECT Id FROM trades");

        var refused = await FailsAsync(() => host.Flight("mallory").GetInfo(Prepared(handle)).ResponseAsync);

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Equal("The prepared statement handle was issued to another connection.", refused.Status.Detail);
    }

    [Fact]
    public async Task A_ticket_presented_by_another_subject_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var info = await host.Sql("alice").ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct);

        var refused = await FailsAsync(() => ReadAsync(host.Flight("mallory"), info));

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
    }

    [Fact]
    public async Task An_altered_handle_is_refused_without_saying_what_it_held()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var handle = (await HandleAsync(host, "alice", "SELECT Id FROM trades")).ToByteArray();
        handle[handle.Length / 2] = (byte)(handle[handle.Length / 2] == 'A' ? 'B' : 'A');

        var refused = await FailsAsync(() => host.Flight().GetInfo(Prepared(ByteString.CopyFrom(handle))).ResponseAsync);

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.DoesNotContain("trades", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handle_past_its_lifetime_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine, new ChalkFlightSqlOptions { HandleLifetime = TimeSpan.FromHours(1) });
        var handle = await HandleAsync(host, "alice", "SELECT Id FROM trades");

        host.Clock.Advance(TimeSpan.FromMinutes(59));
        await host.Flight().GetInfo(Prepared(handle)).ResponseAsync;
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var refused = await FailsAsync(() => host.Flight().GetInfo(Prepared(handle)).ResponseAsync);

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("expired", refused.Status.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// The server's table of prepared statements is a cache over the handles: another instance sharing the
    /// key ring, or the same one after a restart, prepares the statement again from its handle. Bound values
    /// are held in the table only, so they must be bound again.
    /// </summary>
    [Fact]
    public async Task Another_instance_prepares_a_handle_again_and_asks_for_its_values()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var first = await EndpointHost.StartAsync(engine);
        var prepared = await first.Sql().PrepareAsync("SELECT Id FROM trades WHERE Id = ?", cancellationToken: Ct);
        prepared.SetParameters(Row(("p1", 3)));
        await prepared.ExecuteAsync(cancellationToken: Ct);
        var handle = await HandleAsync(first, "alice", "SELECT Id FROM trades WHERE Id = ?");
        await using var second = await EndpointHost.StartAsync(engine, sharedKeys: first.Protection, clock: first.Clock);

        var unbound = await FailsAsync(() => second.Flight().GetInfo(Prepared(handle)).ResponseAsync);
        Assert.Equal(StatusCode.FailedPrecondition, unbound.StatusCode);

        await BindAsync(second, handle, Row(("p1", 3)));
        var (_, rows) = await ReadAsync(second.Flight(), await second.Flight().GetInfo(Prepared(handle)).ResponseAsync);
        Assert.Equal([3], Column(rows, "Id"));
    }

    [Fact]
    public async Task A_connection_holds_at_most_MaxPreparedStatements()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine, new ChalkFlightSqlOptions { MaxPreparedStatements = 2 });
        var sql = host.Sql();
        var one = await sql.PrepareAsync("SELECT Id FROM trades", cancellationToken: Ct);
        await sql.PrepareAsync("SELECT Symbol FROM trades", cancellationToken: Ct);

        var refused = await FailsAsync(() => sql.PrepareAsync("SELECT Qty FROM trades", cancellationToken: Ct));
        Assert.Equal(StatusCode.ResourceExhausted, refused.StatusCode);
        Assert.Contains("MaxPreparedStatements", refused.Status.Detail, StringComparison.Ordinal);

        // Another connection has its own allowance, and closing one frees a place.
        await host.Sql("bob").PrepareAsync("SELECT Qty FROM trades", cancellationToken: Ct);
        await one.CloseAsync(cancellationToken: Ct);
        await sql.PrepareAsync("SELECT Qty FROM trades", cancellationToken: Ct);
    }

    [Fact]
    public async Task The_reply_and_the_result_declare_one_schema()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var prepared = await host.Sql().PrepareAsync("SELECT Id, Ref, Tags FROM trades", cancellationToken: Ct);

        var (schema, _) = await ReadAsync(host.Flight(), await prepared.ExecuteAsync(cancellationToken: Ct));

        Assert.Equal(
            prepared.DatasetSchema.FieldsList.Select(f => (f.Name, f.DataType.Name)),
            schema.FieldsList.Select(f => (f.Name, f.DataType.Name)));
        Assert.IsType<StringType>(schema.GetFieldByName("Ref").DataType);
    }

    // ------------------------------------------------------------------

    internal static RecordBatch Row(params (string Name, object Value)[] values)
    {
        var fields = new List<Field>();
        var arrays = new List<IArrowArray>();
        foreach (var (name, value) in values)
        {
            switch (value)
            {
                case string s:
                    fields.Add(new Field(name, StringType.Default, true));
                    arrays.Add(new StringArray.Builder().Append(s).Build());
                    break;
                case long l:
                    fields.Add(new Field(name, Int64Type.Default, true));
                    arrays.Add(new Int64Array.Builder().Append(l).Build());
                    break;
                case int i:
                    fields.Add(new Field(name, Int32Type.Default, true));
                    arrays.Add(new Int32Array.Builder().Append(i).Build());
                    break;
                default:
                    throw new ArgumentException($"no test column for {value.GetType().Name}");
            }
        }

        return new RecordBatch(new Schema(fields, null), arrays, 1);
    }

    internal static async Task<ByteString> HandleAsync(EndpointHost host, string subject, string sql)
    {
        var request = new ActionCreatePreparedStatementRequest { Query = sql };
        var call = host.Flight(subject).DoAction(new FlightAction(SqlAction.CreateRequest, Any.Pack(request).ToByteArray()));
        Assert.True(await call.ResponseStream.MoveNext(Ct));
        return Any.Parser.ParseFrom(call.ResponseStream.Current.Body).Unpack<ActionCreatePreparedStatementResult>().PreparedStatementHandle;
    }

    internal static FlightDescriptor Prepared(ByteString handle) =>
        FlightDescriptor.CreateCommandDescriptor(Any.Pack(new CommandPreparedStatementQuery { PreparedStatementHandle = handle }).ToByteArray());

    private static async Task BindAsync(EndpointHost host, ByteString handle, RecordBatch row)
    {
        var put = host.Flight().StartPut(Prepared(handle));
        await put.RequestStream.WriteAsync(row);
        await put.RequestStream.CompleteAsync();
        while (await put.ResponseStream.MoveNext(Ct))
        {
        }
    }
}
