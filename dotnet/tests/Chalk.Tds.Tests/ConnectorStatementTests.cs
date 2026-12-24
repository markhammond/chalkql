using Chalk.Entitlements;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The statements a client's SQL Server connector sends by itself, as they were recorded, each answered by
/// the endpoint; and a statement of SQL Server's own that was never recorded, which is refused.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConnectorStatementTests(SharedSidecar sidecar)
{
    /// <summary>Every recorded statement is answered, word for word as recorded and however its white space runs.</summary>
    [Fact]
    public async Task Each_recorded_statement_is_answered()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var recorded in ConnectorStatements.Recorded.Values)
        {
            await TdsHost.QueryAsync(connection, recorded);
            await TdsHost.QueryAsync(connection, recorded.ReplaceLineEndings("\n"));
            await TdsHost.QueryAsync(connection, "  " + recorded.ReplaceLineEndings(" \n\t") + "\n");
        }

        Assert.Equal(ConnectorStatements.Recorded.Count * 3, host.Requests.Count(r => r.Kind == "answered"));
    }

    /// <summary>Every statement kept in the assembly has an answer: none is recorded and then forgotten.</summary>
    [Fact]
    public void Each_statement_kept_has_an_answer() =>
        Assert.Equal(ConnectorStatements.Files, ConnectorStatements.Recorded.Keys.Order(StringComparer.Ordinal));

    /// <summary>
    /// What Power Query's SQL Server connector asks first: the server says it is ChalkQL, with the version
    /// number its options report in the place the connector reads it, on a machine of its own.
    /// </summary>
    [Fact]
    public async Task The_server_says_what_it_is()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(ConnectorStatements.ServerIdentity, connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        Assert.Equal(["_VERSION", "_EDITION", "_IS_SAAS", "_UTF8_COLLATION"], Enumerable.Range(0, 4).Select(reader.GetName));
        Assert.Equal("Microsoft SQL Server 2022 - 16.0.1000.0 (ChalkQL)", reader.GetString(0));
        Assert.Equal("3", reader.GetString(1));
        Assert.Equal(0, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));
        Assert.False(await reader.ReadAsync(Ct));
    }

    /// <summary>
    /// The connector's list of tables is ChalkQL's schemas and tables, under the database the connection
    /// named, with nothing where ChalkQL keeps nothing: no day a table was made, and no description.
    /// </summary>
    [Fact]
    public async Task The_tables_listed_are_the_catalogs()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(ConnectorStatements.Tables, connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal(
            ["TABLE_CATALOG", "TABLE_SCHEMA", "TABLE_NAME", "TABLE_TYPE", "CREATED_DATE", "MODIFIED_DATE", "DESCRIPTION"],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        Assert.Equal("datetime2", reader.GetDataTypeName(4));
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(["chalk", "main", "trades", "BASE TABLE"], Enumerable.Range(0, 4).Select(reader.GetString));
        Assert.True(reader.IsDBNull(4) && reader.IsDBNull(5) && reader.IsDBNull(6));
        Assert.False(await reader.ReadAsync(Ct));
    }

    /// <summary>
    /// The connector's list of columns names each type as it is sent, with the numbers SQL Server's catalog
    /// holds for that type, and says nothing is writable.
    /// </summary>
    [Fact]
    public async Task The_columns_listed_are_the_catalogs_with_the_types_they_are_sent_as()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync(ConnectorStatements.Columns);
        var byName = rows.ToDictionary(r => (string)r[2]!);

        Assert.All(rows, r => Assert.Equal(("main", "trades"), ((string)r[0]!, (string)r[1]!)));
        Assert.Equal(Enumerable.Range(1, rows.Count).Select(i => (long)i), rows.Select(r => (long)r[3]!));
        Assert.Equal(
            ["Id", "Symbol", "Qty", "Price", "Score", "Live", "Day", "At", "Stamped", "Ref", "Note", "Span", "Tags", "Blob", "Clock", "Lots", "Ratio"],
            rows.Select(r => (string)r[2]!));
        // DATA_TYPE, NUMERIC_PRECISION_RADIX, NUMERIC_PRECISION, NUMERIC_SCALE, DATETIME_PRECISION, CHARACTER_MAXIMUM_LENGTH
        Assert.Equal<object?[]>(["int", 10, 10, 0, null, null], byName["Id"][5..11]);
        Assert.Equal<object?[]>(["nvarchar", null, 0, 0, null, 0], byName["Symbol"][5..11]);
        Assert.Equal<object?[]>(["bigint", 10, 19, 0, null, null], byName["Qty"][5..11]);
        Assert.Equal("decimal", byName["Price"][5]);
        Assert.Equal<object?[]>(["float", 2, 53, null, null, null], byName["Score"][5..11]);
        Assert.Equal<object?[]>(["bit", 10, 1, 0, null, null], byName["Live"][5..11]);
        Assert.Equal<object?[]>(["date", null, 10, 0, 0, null], byName["Day"][5..11]);
        Assert.Equal<object?[]>(["datetime2", null, 27, 7, 7, null], byName["At"][5..11]);
        Assert.Equal<object?[]>(["datetimeoffset", null, 34, 7, 7, null], byName["Stamped"][5..11]);
        Assert.Equal("uniqueidentifier", byName["Ref"][5]);
        Assert.Equal("nvarchar", byName["Span"][5]);
        Assert.Equal("nvarchar", byName["Tags"][5]);
        Assert.Equal<object?[]>(["varbinary", null, 0, 0, null, -1], byName["Blob"][5..11]);
        Assert.Equal<object?[]>(["time", null, 16, 7, 7, null], byName["Clock"][5..11]);
        Assert.Equal("smallint", byName["Lots"][5]);
        Assert.Equal<object?[]>(["real", 2, 24, null, null, null], byName["Ratio"][5..11]);
        Assert.True((bool)byName["Note"][4]!);
        Assert.All(rows, r => Assert.Equal(0, r[14]));
        Assert.All(rows, r => Assert.True(r[11] is null && r[12] is null && r[13] is null && r[15] is null));
    }

    [Fact]
    public async Task There_are_no_stored_routines()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(ConnectorStatements.Routines, connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal(
            ["ROUTINE_SCHEMA", "ROUTINE_NAME", "ROUTINE_TYPE", "CREATED_DATE", "MODIFIED_DATE", "DESCRIPTION"],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        Assert.False(await reader.ReadAsync(Ct));
    }

    /// <summary>A table's unique key is listed as its primary key, column by column, under a name made for it.</summary>
    [Fact]
    public async Task The_unique_keys_listed_are_the_catalogs()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync(ConnectorStatements.UniqueKeys);

        Assert.Equal<object?[]>([["main", "trades", "PK_trades", "Id", 1L, true]], rows);
    }

    /// <summary>The size asked for a table by name is its row count; a table this server does not have is refused, and not named back.</summary>
    [Fact]
    public async Task A_tables_size_is_its_row_count()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var rows = await TdsHost.QueryAsync(connection, ConnectorStatements.TableSize);
        var missing = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "sp_spaceused N'[main].[fills]';"));
        var other = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "sp_spaceused N'trades';"));

        Assert.Equal<object?[]>([["trades", "12", "0 KB", "0 KB", "0 KB", "0 KB"]], rows);
        Assert.Contains("is not one this server has", missing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fills", missing.Message, StringComparison.Ordinal);
        Assert.Equal(50_000, other.Number);
    }

    [Fact]
    public async Task There_are_no_foreign_keys()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(ConnectorStatements.ForeignKeys, connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal(
            [
                "FK_NAME", "ORDINAL", "TABLE_SCHEMA_1", "TABLE_NAME_1", "PK_COLUMN_NAME_1", "TABLE_SCHEMA_2", "TABLE_NAME_2",
                "PK_COLUMN_NAME_2", "constraint_object_id", "constraint_column_id",
            ],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        Assert.False(await reader.ReadAsync(Ct));
    }

    [Fact]
    public async Task The_database_has_no_description()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(ConnectorStatements.DatabaseDescription, connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal("DESCRIPTION", reader.GetName(0));
        Assert.False(await reader.ReadAsync(Ct));
    }

    /// <summary>A statement of SQL Server's own that no client was recorded sending is refused, in ChalkQL's words.</summary>
    [Theory]
    [InlineData("SELECT @@version")]
    [InlineData("SELECT @@version _VERSION, CAST(SERVERPROPERTY('EngineEdition') as VARCHAR(4)) _EDITION")]
    [InlineData("SELECT name FROM sys.databases")]
    public async Task A_statement_that_was_not_recorded_is_refused(string sql)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var failure = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql));

        Assert.Equal(50_000, failure.Number);
        Assert.DoesNotContain(host.Requests, r => r.Kind == "answered");
    }

    [Fact]
    public void A_statements_form_counts_each_run_of_white_space_as_one()
    {
        Assert.Equal("SELECT a , 'b c' FROM t", ConnectorStatements.Form("  SELECT\r\n\ta ,   'b c'\nFROM t \n"));
        Assert.NotEqual(ConnectorStatements.Form("SELECT a"), ConnectorStatements.Form("select a"));
    }
}
