using System.Data;
using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Statements as Microsoft's SQL Server client sends them: a batch of text, or a call to
/// <c>sp_executesql</c> when the statement has parameters. The rows are the engine's, each column in the
/// SQL Server type its ChalkQL type maps to.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class StatementTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_statement_returns_the_rows_the_engine_returns()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync("SELECT Id, Symbol FROM trades WHERE Qty > 500 ORDER BY Id");

        Assert.Equal([6, 7, 8, 9, 10, 11, 12], rows.Select(r => r[0]));
        Assert.Equal(["EUR", "JPY", "GBP", "EUR", "JPY", "GBP", "EUR"], rows.Select(r => r[1]));
    }

    /// <summary>Each ChalkQL type arrives as the SQL Server type the endpoint documents, with its value exact.</summary>
    [Fact]
    public async Task Every_type_arrives_as_its_sql_server_type()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT Id, Symbol, Qty, Price, Score, Live, Day, At, Stamped, Ref, Note, Blob, Clock, Lots, Ratio FROM trades WHERE Id = 3",
            connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var expected = TradeOf(3);

        Assert.Equal(
            ["int", "nvarchar", "bigint", "decimal", "float", "bit", "date", "datetime2", "datetimeoffset", "uniqueidentifier", "nvarchar", "varbinary", "time", "smallint", "real"],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName));
        Assert.Equal(
            ["Id", "Symbol", "Qty", "Price", "Score", "Live", "Day", "At", "Stamped", "Ref", "Note", "Blob", "Clock", "Lots", "Ratio"],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        Assert.Equal(expected.Id, reader.GetInt32(0));
        Assert.Equal(expected.Symbol, reader.GetString(1));
        Assert.Equal(expected.Qty, reader.GetInt64(2));
        Assert.Equal(expected.Price, reader.GetDecimal(3));
        Assert.Equal(expected.Score, reader.GetDouble(4));
        Assert.Equal(expected.Live, reader.GetBoolean(5));
        Assert.Equal(expected.Day.ToDateTime(TimeOnly.MinValue), reader.GetDateTime(6));
        Assert.Equal(expected.At, reader.GetDateTime(7));
        Assert.Equal(expected.Stamped, reader.GetDateTimeOffset(8));
        Assert.Equal(expected.Ref, reader.GetGuid(9));
        Assert.Equal(expected.Note, reader.GetString(10));
        Assert.Equal(expected.Blob, reader.GetFieldValue<byte[]>(11));
        Assert.Equal(expected.Clock.ToTimeSpan(), reader.GetTimeSpan(12));
        Assert.Equal(expected.Lots, reader.GetInt16(13));
        Assert.Equal(expected.Ratio, reader.GetFloat(14));
        Assert.False(await reader.ReadAsync(Ct));
    }

    [Fact]
    public async Task A_null_arrives_as_null_in_every_type()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var row = Assert.Single(await host.QueryAsync(
            """
            SELECT NULLIF(Id, 4), Note, NULLIF(Qty, 400), NULLIF(Price, 5.25), NULLIF(Score, 1.0), NULLIF(Live, TRUE),
                   NULLIF(Day, Day), NULLIF(At, At), NULLIF(Stamped, Stamped), NULLIF(Ref, Ref), NULLIF(Blob, Blob), NULLIF(Clock, Clock)
            FROM trades WHERE Id = 4
            """));

        Assert.All(row, Assert.Null);
    }

    /// <summary>SQL Server has no interval, list or composite: each goes as text, in the form the endpoint documents.</summary>
    [Fact]
    public async Task An_interval_and_a_list_arrive_as_text()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var row = Assert.Single(await host.QueryAsync("SELECT Span, Tags FROM trades WHERE Id = 1"));

        Assert.Equal("+1 01:01:01.500000", row[0]);
        Assert.Equal("[1,10]", row[1]);
    }

    /// <summary>A decimal past .NET's 28 digits arrives with every digit, as SQL Server's own decimal carries it.</summary>
    [Fact]
    public async Task A_wide_decimal_arrives_with_every_digit()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT CAST('-12345678901234567890123456789012.345678' AS DECIMAL(38, 6)), CAST(7 AS DECIMAL(9, 2)), CAST('-0.5' AS DECIMAL(18, 4)) FROM trades WHERE Id = 1",
            connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        Assert.Equal(SqlDecimal.Parse("-12345678901234567890123456789012.345678"), reader.GetSqlDecimal(0));
        Assert.Equal(7.00m, reader.GetDecimal(1));
        Assert.Equal(-0.5m, reader.GetDecimal(2));
    }

    /// <summary>A result far longer than a packet arrives whole, in order.</summary>
    [Fact]
    public async Task A_long_result_arrives_whole()
    {
        await using var engine = await EngineAsync(sidecar, count: 20_000, batchSize: 512);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync("SELECT Id, Note, Price FROM trades ORDER BY Id");

        Assert.Equal(20_000, rows.Count);
        Assert.Equal(Enumerable.Range(1, 20_000), rows.Select(r => (int)r[0]!));
        Assert.Equal(TradeOf(19_999).Note, rows[19_998][1]);
        Assert.Null(rows[19_999][1]);
        Assert.Equal(TradeOf(20_000).Price, rows[19_999][2]);
    }

    [Fact]
    public async Task A_statement_without_rows_returns_its_columns()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("SELECT Id, Symbol FROM trades WHERE Id < 0", connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal(2, reader.FieldCount);
        Assert.False(reader.HasRows);
        Assert.False(await reader.ReadAsync(Ct));
    }

    /// <summary>Parameters travel as values, in their own types, and are never spliced into the text.</summary>
    [Fact]
    public async Task Parameters_travel_as_values()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        var seven = TradeOf(7);

        Assert.Equal([9, 12], Ids(await host.QueryAsync(
            "SELECT Id FROM trades WHERE Qty > @qty AND Symbol = @symbol ORDER BY Id", ("@qty", 600L), ("@symbol", "EUR"))));
        Assert.Equal([7], Ids(await host.QueryAsync("SELECT Id FROM trades WHERE Price = @price", ("@price", seven.Price))));
        Assert.Equal([7], Ids(await host.QueryAsync("SELECT Id FROM trades WHERE Ref = @ref", ("@ref", seven.Ref))));
        Assert.Equal([2, 7, 12], Ids(await host.QueryAsync("SELECT Id FROM trades WHERE Day = @day ORDER BY Id", ("@day", seven.Day))));
        Assert.Equal([11, 12], Ids(await host.QueryAsync("SELECT Id FROM trades WHERE Score > @score ORDER BY Id", ("@score", 2.5))));
        Assert.Equal([2, 4], Ids(await host.QueryAsync("SELECT Id FROM trades WHERE Live = @live AND Id < @most ORDER BY Id", ("@live", true), ("@most", 5))));
        Assert.Equal([12], Ids(await host.QueryAsync("SELECT Id FROM trades WHERE Stamped > @stamped", ("@stamped", TradeOf(11).Stamped))));
        Assert.Contains(host.Requests, r => r.Kind == "statement" && r.Text == "SELECT Id FROM trades WHERE Price = @price");
    }

    /// <summary>Text that would end a literal is a value like any other.</summary>
    [Fact]
    public async Task A_parameter_is_never_read_as_sql()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync("SELECT Id FROM trades WHERE Symbol = @symbol", ("@symbol", "EUR' OR '1'='1"));

        Assert.Empty(rows);
    }

    [Fact]
    public async Task A_null_parameter_and_a_long_one_arrive()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        var text = new string('x', 9_000) + "\u00e9";

        var row = Assert.Single(await host.QueryAsync(
            "SELECT CHAR_LENGTH(CAST(@long AS VARCHAR)), COALESCE(CAST(@none AS VARCHAR), 'was null') FROM trades WHERE Id = 1",
            ("@long", text), ("@none", null)));

        Assert.Equal(9_001, Convert.ToInt32(row[0], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("was null", row[1]);
    }

    /// <summary>A prepared statement is kept by the connection and run again by its handle.</summary>
    [Fact]
    public async Task A_prepared_statement_runs_again_by_its_handle()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("SELECT Symbol FROM trades WHERE Id = @id", connection);
        var id = command.Parameters.Add("@id", SqlDbType.Int);
        await command.PrepareAsync(Ct);

        var symbols = new List<object?>();
        foreach (var value in new[] { 1, 2, 3 })
        {
            id.Value = value;
            symbols.Add(await command.ExecuteScalarAsync(Ct));
        }

        Assert.Equal(["JPY", "GBP", "EUR"], symbols);
        Assert.Single(host.Requests, r => r.Kind == "prepare");
        Assert.Equal(3, host.Requests.Count(r => r.Kind == "statement"));
    }

    private static IEnumerable<int> Ids(List<object?[]> rows) => rows.Select(r => (int)r[0]!);
}
