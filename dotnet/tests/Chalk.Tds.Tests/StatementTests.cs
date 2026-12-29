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

    /// <summary>
    /// A Java program sends a <c>uniqueidentifier</c> as text, with <c>setString</c>. In its standard form, in either
    /// case, it is that value, wherever the statement compares one, prepared or not.
    /// </summary>
    [Fact]
    public async Task Text_is_a_uuid_where_one_is_wanted()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        var seven = TradeOf(7).Ref.ToString("D");
        var nine = TradeOf(9).Ref.ToString("D").ToUpperInvariant();

        Assert.Equal([7], Ids(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Ref = @ref", ("@ref", seven))));
        Assert.Equal([7], Ids(await TdsHost.QueryAsync(connection, $"SELECT Id FROM trades WHERE Ref = '{seven}'")));
        Assert.Equal([7, 9], Ids(await TdsHost.QueryAsync(
            connection, "SELECT Id FROM trades WHERE Ref IN (@a, @b) ORDER BY Id", ("@a", seven), ("@b", nine))));
        Assert.Equal([9], Ids(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Ref = @ref OR Note = @ref", ("@ref", nine))));
        Assert.Empty(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Ref = @ref", ("@ref", "ffffffff-ffff-ffff-ffff-ffffffffffff")));

        await using var prepared = new SqlCommand("SELECT Id FROM trades WHERE Ref = @ref", connection);
        prepared.Parameters.Add("@ref", System.Data.SqlDbType.NVarChar, 4000).Value = seven;
        await prepared.PrepareAsync(Ct);
        foreach (var (text, id) in new[] { (seven, 7), (nine, 9) })
        {
            prepared.Parameters[0].Value = text;
            Assert.Equal([id], Ids(await TdsHost.QueryAsync(connection, prepared)));
        }
    }

    /// <summary>Text in any other form is refused, and the refusal does not repeat it.</summary>
    [Theory]
    [InlineData("{00000007-0002-0003-0405-060708090a07}")]
    [InlineData("00000007000200030405060708090a07")]
    [InlineData("00000007-0002-0003-0405-060708090a07 ")]
    [InlineData("0x000007-0002-0003-0405-060708090a07")]
    [InlineData("+0000007-0002-0003-0405-060708090a07")]
    [InlineData("0000000g-0002-0003-0405-060708090a07")]
    [InlineData("\uFF100000007-0002-0003-0405-060708090a0")]
    [InlineData("' OR 1=1 --")]
    [InlineData("")]
    public async Task Text_in_another_form_is_no_uuid(string text)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var refused = await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Ref = @ref", ("@ref", text)));

        Assert.Contains("Parameter @ref is UUID", refused.Message, StringComparison.Ordinal);
        Assert.Contains("32 hexadecimal digits in groups of 8, 4, 4, 4 and 12", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(text.Length == 0 ? "\"\"" : text, refused.Message, StringComparison.Ordinal);
        Assert.Equal([7], Ids(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 7")));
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
    /// <summary>
    /// The endpoint answers questions and changes nothing. A database tool edits rows and tables by writing
    /// statements such as these: each is refused, so an edit never looks as if it had been made.
    /// </summary>
    [Theory]
    [InlineData("UPDATE chalk.main.trades SET Qty = @value WHERE Id = @id", "The UPDATE statement is not supported")]
    [InlineData("DELETE FROM chalk.main.trades WHERE Id = @id", "The DELETE statement is not supported")]
    [InlineData("INSERT INTO chalk.main.trades (Id, Qty) VALUES (@id, @value)", "The INSERT statement is not supported")]
    [InlineData("MERGE INTO trades AS t USING trades AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Qty = 1", "The MERGE statement is not supported")]
    [InlineData("SET ROWCOUNT 0; UPDATE trades SET Qty = 1", "The UPDATE statement is not supported")]
    [InlineData("TRUNCATE TABLE trades", "The TRUNCATE statement is not supported")]
    [InlineData("DROP TABLE chalk.main.trades", "The DROP statement is not supported")]
    [InlineData("ALTER TABLE chalk.main.trades ADD Extra int NULL", "The ALTER statement is not supported")]
    [InlineData("ALTER TABLE chalk.main.trades DROP COLUMN Qty", "The ALTER statement is not supported")]
    [InlineData("CREATE TABLE chalk.main.copies (Id int NOT NULL)", "The CREATE statement is not supported")]
    [InlineData("CREATE INDEX by_qty ON chalk.main.trades (Qty)", "The CREATE statement is not supported")]
    [InlineData("SELECT * INTO copies FROM trades", "never changes data")]
    [InlineData("EXEC sp_rename 'main.trades.Qty', 'Quantity', 'COLUMN'", "The procedure sp_rename is not one this server has")]
    [InlineData("EXEC sp_addextendedproperty 'MS_Description', 'text', 'schema', 'main', 'table', 'trades'", "The procedure sp_addextendedproperty is not one this server has")]
    public async Task An_edit_is_refused(string sql, string refusal)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in new[] { ("@id", 3), ("@value", 7) }.Where(p => sql.Contains(p.Item1, StringComparison.Ordinal)))
        {
            command.Parameters.AddWithValue(name, value);
        }

        var refused = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(Ct));

        Assert.Contains(refusal, refused.Message, StringComparison.Ordinal);
        Assert.Equal([TradeOf(3).Qty], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Qty FROM trades WHERE Id = 3")));
        Assert.Equal([12L], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT COUNT(*) FROM trades")));
    }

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

    /// <summary>
    /// A parameter the client sent no value for is named, and the connection goes on. What is wrong with the
    /// statement itself is said first.
    /// </summary>
    [Theory]
    [InlineData("SELECT Id FROM trades WHERE Id = @id", "The statement uses the parameter @id and is given no value for it.")]
    [InlineData("SELECT Id FROM trades WHERE Id IN (@sent, @Other)", "The statement uses the parameter @Other and is given no value for it.")]
    [InlineData("SELECT TOP (@most) Id FROM trades ORDER BY Id", "The statement uses the parameter @most and is given no value for it.")]
    [InlineData("SELECT Id FROM trades WHERE Id = ? OR Id = ?", "this statement has 2, and the call gives ")]
    [InlineData("UPDATE trades SET Qty = @qty", "The UPDATE statement is not supported")]
    [InlineData("SELECT Id FRM trades WHERE Id = @id", "SQL parse error")]
    [InlineData("SELECT Nothing FROM trades WHERE Id = @id", "Column 'Nothing' not found")]
    public async Task A_parameter_that_was_sent_no_value_is_named(string sql, string message)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var alone = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql));
        var beside = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql, ("@sent", 3)));

        Assert.Contains(sql.Contains("@sent", StringComparison.Ordinal) ? "@sent" : message, alone.Message, StringComparison.Ordinal);
        Assert.Contains(message, beside.Message, StringComparison.Ordinal);
        Assert.Equal([3], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = @id", ("@ID", 3))));
    }

    /// <summary>SQL Server takes a value for a parameter the statement does not use, and so does the endpoint.</summary>
    [Theory]
    [InlineData("SELECT Id FROM trades WHERE Id = @id")]
    [InlineData("SELECT Id FROM trades WHERE Id = 3")]
    [InlineData("SELECT Id FROM trades WHERE Id = 3 AND '@spare' <> Symbol")]
    [InlineData("SELECT CAST(Id AS int) FROM trades WHERE Id = CAST(@id AS int)")]
    public async Task A_value_the_statement_does_not_use_is_left_out(string sql)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        Assert.Equal([3], Assert.Single(await host.QueryAsync(sql, ("@spare", "x"), ("@id", 3), ("@other", null))));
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
