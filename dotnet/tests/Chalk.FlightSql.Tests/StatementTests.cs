using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Types;
using Arrow.Flight.Protocol.Sql;
using Google.Protobuf;
using Grpc.Core;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// Statements by <c>CommandStatementQuery</c> (design 92 §3.1, §3.2): the reply carries the result's
/// schema and one ticket, and the ticket's stream carries the rows ChalkQL produced, batch by batch, each
/// column in a type Apache's ODBC driver reads.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class StatementTests(SharedSidecar sidecar)
{
    private const string Every = "SELECT Id, Symbol, Qty, Price, Score, Live, Day, At, Stamped, Ref, Note, Span, Tags FROM trades WHERE Id = 1";

    [Fact]
    public async Task A_statement_returns_the_rows_the_engine_returns()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (schema, batches) = await QueryAsync(host, "SELECT Id, Symbol FROM trades WHERE Qty > 500 ORDER BY Id");

        Assert.Equal(["Id", "Symbol"], schema.FieldsList.Select(f => f.Name));
        Assert.Equal([6, 7, 8, 9, 10, 11, 12], Column(batches, "Id"));
        Assert.Equal(["EUR", "JPY", "GBP", "EUR", "JPY", "GBP", "EUR"], Column(batches, "Symbol"));
    }

    /// <summary>
    /// Each column crosses in a type the driver has a reader for: strings in the classic layout, and a
    /// UUID, an interval and a list as text, in the forms the endpoint documents.
    /// </summary>
    [Fact]
    public async Task Every_column_crosses_in_a_type_the_driver_reads()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (schema, batches) = await QueryAsync(host, Every);

        Assert.IsType<Int32Type>(schema.GetFieldByName("Id").DataType);
        Assert.IsType<StringType>(schema.GetFieldByName("Symbol").DataType);
        Assert.IsType<Int64Type>(schema.GetFieldByName("Qty").DataType);
        Assert.IsType<Decimal128Type>(schema.GetFieldByName("Price").DataType);
        Assert.IsType<DoubleType>(schema.GetFieldByName("Score").DataType);
        Assert.IsType<BooleanType>(schema.GetFieldByName("Live").DataType);
        Assert.IsType<Date32Type>(schema.GetFieldByName("Day").DataType);
        Assert.True(string.IsNullOrEmpty(Assert.IsType<TimestampType>(schema.GetFieldByName("At").DataType).Timezone));
        Assert.Equal("UTC", Assert.IsType<TimestampType>(schema.GetFieldByName("Stamped").DataType).Timezone);
        foreach (var text in new[] { "Ref", "Note", "Span", "Tags" })
        {
            Assert.IsType<StringType>(schema.GetFieldByName(text).DataType);
        }

        var row = Assert.Single(batches);
        Assert.Equal(["00000001-0000-0000-0000-000000000001"], Column(batches, "Ref"));
        Assert.Equal(["+1 01:01:01.500000"], Column(batches, "Span"));
        Assert.Equal(["[1,10]"], Column(batches, "Tags"));
        Assert.Equal(["n1"], Column(batches, "Note"));
        Assert.Equal([2.25m], Column(batches, "Price"));
        Assert.IsType<StringArray>(row.Column(row.Schema.GetFieldIndex("Symbol")));
    }

    /// <summary>
    /// Every field carries Flight SQL's type name, because the driver reads it without checking a field has
    /// metadata at all; a decimal carries its precision and scale; a converted column says VARCHAR.
    /// </summary>
    [Fact]
    public async Task Every_field_carries_its_type_name()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (schema, _) = await QueryAsync(host, Every);

        foreach (var field in schema.FieldsList)
        {
            Assert.True(field.HasMetadata, field.Name);
            Assert.True(field.Metadata.ContainsKey("ARROW:FLIGHT:SQL:TYPE_NAME"), field.Name);
        }

        string TypeName(string column) => schema.GetFieldByName(column).Metadata["ARROW:FLIGHT:SQL:TYPE_NAME"];
        Assert.Equal("INTEGER", TypeName("Id"));
        Assert.Equal("VARCHAR", TypeName("Symbol"));
        Assert.Equal("DECIMAL", TypeName("Price"));
        Assert.Equal("TIMESTAMP WITH TIME ZONE", TypeName("Stamped"));
        Assert.Equal("VARCHAR", TypeName("Ref"));
        Assert.Equal("VARCHAR", TypeName("Tags"));
        var price = (Decimal128Type)schema.GetFieldByName("Price").DataType;
        Assert.Equal(price.Precision.ToString(System.Globalization.CultureInfo.InvariantCulture), schema.GetFieldByName("Price").Metadata["ARROW:FLIGHT:SQL:PRECISION"]);
        Assert.Equal(price.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture), schema.GetFieldByName("Price").Metadata["ARROW:FLIGHT:SQL:SCALE"]);
    }

    /// <summary>A client that reads Arrow itself asks for ChalkQL's own types with the request header.</summary>
    [Fact]
    public async Task The_native_header_keeps_ChalkQLs_own_types()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var native = new Dictionary<string, string> { ["chalkql-arrow-types"] = "unchanged" };

        var (schema, batches) = await QueryAsync(host, Every, headers: native);

        Assert.Equal(16, Assert.IsType<FixedSizeBinaryType>(schema.GetFieldByName("Ref").DataType).ByteWidth);
        Assert.IsType<DurationType>(schema.GetFieldByName("Span").DataType);
        Assert.IsType<Int32Type>(Assert.IsType<ListType>(schema.GetFieldByName("Tags").DataType).ValueDataType);
        // Strings stay in the classic layout, so a call's schema never depends on the layout a batch took.
        Assert.IsType<StringType>(schema.GetFieldByName("Symbol").DataType);
        var row = Assert.Single(batches);
        Assert.Equal(TimeSpan.FromSeconds(90_061.5), ((DurationArray)row.Column(row.Schema.GetFieldIndex("Span"))).GetTimeSpan(0));
    }

    [Fact]
    public async Task A_result_with_no_rows_still_carries_its_schema()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (schema, batches) = await QueryAsync(host, "SELECT Id, Symbol FROM trades WHERE Id < 0");

        Assert.Equal(["Id", "Symbol"], schema.FieldsList.Select(f => f.Name));
        Assert.Equal(0, Rows(batches));
    }

    /// <summary>Batches go to the wire as ChalkQL produced them, one at a time.</summary>
    [Fact]
    public async Task A_result_streams_batch_by_batch()
    {
        await using var engine = await Desk.EngineAsync(sidecar, count: 40, batchSize: 4);
        await using var host = await EndpointHost.StartAsync(engine);

        var (_, batches) = await QueryAsync(host, "SELECT Id, Symbol FROM trades");

        Assert.Equal(40, Rows(batches));
        Assert.True(batches.Count > 1, $"one batch of {Rows(batches)} rows");
    }

    [Fact]
    public async Task The_info_and_the_stream_declare_one_schema()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var info = await host.Sql().ExecuteAsync(Every, cancellationToken: Ct);
        var (schema, _) = await ReadAsync(host.Flight(), info);
        var described = await host.Flight().GetSchema(info.Descriptor).ResponseAsync;

        Assert.Equal(Describe(info.Schema), Describe(schema));
        Assert.Equal(Describe(info.Schema), Describe(described));
    }

    /// <summary>
    /// Excel's ODBC connector folds <c>Table.FirstN</c> by the row reduction clause its options name: ChalkQL
    /// reads <c>LIMIT</c>, <c>LIMIT</c> with <c>OFFSET</c>, and the ANSI form, and not <c>TOP</c>.
    /// </summary>
    [Theory]
    [InlineData("SELECT Id FROM trades ORDER BY Id LIMIT 3", new[] { 1, 2, 3 })]
    [InlineData("SELECT Id FROM trades ORDER BY Id LIMIT 3 OFFSET 2", new[] { 3, 4, 5 })]
    [InlineData("SELECT Id FROM trades ORDER BY Id OFFSET 2 ROWS FETCH NEXT 3 ROWS ONLY", new[] { 3, 4, 5 })]
    [InlineData("SELECT Id FROM trades ORDER BY Id FETCH FIRST 3 ROWS ONLY", new[] { 1, 2, 3 })]
    public async Task The_row_reduction_clauses_ChalkQL_reads(string sql, int[] ids)
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (_, batches) = await QueryAsync(host, sql);

        Assert.Equal(ids.Cast<object?>(), Column(batches, "Id"));
    }

    [Fact]
    public async Task TOP_is_not_read()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql().ExecuteAsync("SELECT TOP 3 Id FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
    }

    [Fact]
    public async Task A_statement_in_a_transaction_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var command = new CommandStatementQuery { Query = "SELECT Id FROM trades", TransactionId = ByteString.CopyFromUtf8("t1") };

        var refused = await FailsAsync(() => host.Flight().GetInfo(
            FlightDescriptor.CreateCommandDescriptor(Google.Protobuf.WellKnownTypes.Any.Pack(command).ToByteArray())).ResponseAsync);

        Assert.Equal(StatusCode.Unimplemented, refused.StatusCode);
        Assert.Contains("no transactions", refused.Status.Detail, StringComparison.Ordinal);
    }

    private static string Describe(Schema schema) =>
        string.Join("; ", schema.FieldsList.Select(f =>
            $"{f.Name}:{f.DataType.Name}:{f.IsNullable}:{string.Join(",", (f.Metadata ?? new Dictionary<string, string>()).OrderBy(m => m.Key).Select(m => m.Key + "=" + m.Value))}"));
}
