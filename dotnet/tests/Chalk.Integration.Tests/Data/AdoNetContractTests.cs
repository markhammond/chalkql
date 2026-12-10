using System.Data;
using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;

namespace Chalk.Integration.Tests.Data;

// The ADO.NET contract of ChalkQL's provider (design 83 §5, D379), one class per family.
//
// Provenance. The facts are grafted from ikvmnet/calcite-dotnet (Apache-2.0),
// src/Apache.Calcite.Data.Tests: CalciteCommandTests, CalciteConnectionTests, CalciteDataReaderTests,
// CalciteParameterTests, CalciteParameterBindingTests, CalciteConnectionGetSchemaTests,
// CalciteProviderFactoryTests, CalciteDataSourceTests, CalciteTransactionTests,
// StatementCancellationTests, CalciteExceptionTests, CalciteConnectionStringBuilderTests,
// CalciteBatchTests and CalciteTypeIntrospectionTests. What a fact asks is taken; what it expects
// is ChalkQL's, from design 83, and differs where ChalkQL does: ExecuteNonQuery, Prepare,
// transactions, batches, a connection string that only names a data source, and a CHAR type ChalkQL
// does not have. Families that test Calcite alone are left out: its connection-string model,
// sessions and root schemas, DDL, ANY, VARIANT, MULTISET, MAP, spatial and JSON functions, the CLR
// cursor and the IKVM type conversions.

/// <summary>Commands: text, timeout, kind, scalar, non-query, cancel and prepare.</summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetCommandContractTests(SharedSidecar sidecar)
{
    private async Task<AdoNetDesk> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar);
    }

    [Fact]
    public async Task ExecuteScalar_returns_a_literal()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand("SELECT 1", connection);
        Assert.Equal(1, command.ExecuteScalar());
    }

    [Fact]
    public async Task ExecuteScalarAsync_returns_a_literal()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT 1", connection);
        Assert.Equal(1, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Executing_without_a_connection_is_refused()
    {
        using var command = new ChalkCommand("SELECT 1");
        Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
    }

    [Fact]
    public async Task Executing_on_a_closed_connection_is_refused()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.CreateConnection();
        using var command = new ChalkCommand("SELECT 1", connection);
        Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
    }

    [Fact]
    public void CommandText_defaults_to_empty()
    {
        using var command = new ChalkCommand();
        Assert.Equal(string.Empty, command.CommandText);
    }

    [Fact]
    public void CommandText_normalises_null_to_empty()
    {
        using var command = new ChalkCommand("SELECT 1") { CommandText = null };
        Assert.Equal(string.Empty, command.CommandText);
    }

    [Fact]
    public async Task Executing_empty_text_is_refused()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand(" ", connection);
        Assert.Throws<InvalidOperationException>(() => command.ExecuteReader());
    }

    [Fact]
    public void CommandTimeout_refuses_a_negative()
    {
        using var command = new ChalkCommand();
        Assert.Throws<ArgumentOutOfRangeException>(() => command.CommandTimeout = -1);
        Assert.Equal(30, command.CommandTimeout);
        command.CommandTimeout = 0;
        Assert.Equal(0, command.CommandTimeout);
    }

    [Fact]
    public void CommandType_refuses_anything_but_text()
    {
        using var command = new ChalkCommand();
        Assert.Throws<NotSupportedException>(() => command.CommandType = CommandType.StoredProcedure);
        Assert.Throws<NotSupportedException>(() => command.CommandType = CommandType.TableDirect);
    }

    [Fact]
    public void CommandType_accepts_text()
    {
        using var command = new ChalkCommand { CommandType = CommandType.Text };
        Assert.Equal(CommandType.Text, command.CommandType);
    }

    [Fact]
    public void CreateParameter_returns_a_ChalkParameter()
    {
        using var command = new ChalkCommand();
        Assert.IsType<ChalkParameter>(((DbCommand)command).CreateParameter());
    }

    [Fact]
    public async Task ExecuteScalar_over_many_rows_and_columns_returns_the_first_column_of_the_first_row()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand("SELECT Symbol, Id FROM trades ORDER BY Id DESC", connection);
        Assert.Equal("EUR", command.ExecuteScalar());
    }

    [Fact]
    public async Task ExecuteScalarAsync_over_many_rows_and_columns_returns_the_first_column_of_the_first_row()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id, Symbol FROM trades ORDER BY Id", connection);
        Assert.Equal(1, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExecuteNonQuery_is_refused_since_no_statement_changes_data()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand("SELECT Id FROM trades", connection);
        Assert.Throws<NotSupportedException>(() => command.ExecuteNonQuery());
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_is_refused_since_no_statement_changes_data()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades", connection);
        await Assert.ThrowsAsync<NotSupportedException>(
            () => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Cancel_does_nothing_on_an_idle_command()
    {
        using var command = new ChalkCommand("SELECT 1");
        command.Cancel();
    }

    [Fact]
    public async Task Prepare_prepares_the_statement_now()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand("SELECT Id FROM trades WHERE Symbol = @s ORDER BY Id", connection);
        command.Parameters.AddWithValue("s", "EUR");

        command.Prepare();
        Assert.Equal(1, desk.DataSource.CachedStatements);
        Assert.Equal(3, command.ExecuteScalar());
        Assert.Equal(1, desk.DataSource.Statements.Hits);
    }
}

/// <summary>Connections: open, close, dispose, the connection string, the version and transactions.</summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetConnectionContractTests(SharedSidecar sidecar)
{
    private async Task<AdoNetDesk> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar);
    }

    [Fact]
    public async Task A_connection_starts_closed()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.CreateConnection();
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task A_connection_opens_and_closes()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.CreateConnection();
        var changes = new List<ConnectionState>();
        connection.StateChange += (_, e) => changes.Add(e.CurrentState);
        connection.Open();
        Assert.Equal(ConnectionState.Open, connection.State);
        connection.Close();
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal([ConnectionState.Open, ConnectionState.Closed], changes);
    }

    [Fact]
    public async Task The_connection_string_of_an_open_connection_cannot_change()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        Assert.Throws<InvalidOperationException>(() => connection.ConnectionString = "Data Source=other");
    }

    [Fact]
    public async Task Opening_an_open_connection_is_refused()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        Assert.Throws<InvalidOperationException>(connection.Open);
    }

    [Fact]
    public async Task Closing_a_closed_connection_does_nothing()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.CreateConnection();
        connection.Close();
        connection.Close();
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task Disposing_closes_an_open_connection()
    {
        await using var desk = await DeskAsync();
        var connection = desk.DataSource.OpenConnection();
        connection.Dispose();
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task DataSource_names_the_registered_data_source()
    {
        await using var desk = await DeskAsync();
        using var unnamed = desk.DataSource.CreateConnection();
        Assert.Equal(string.Empty, unnamed.DataSource);

        var name = "contract-" + Guid.NewGuid().ToString("n");
        ChalkDataSource.Register(name, desk.DataSource);
        using var named = new ChalkConnection($"Data Source={name}");
        Assert.Equal(name, named.DataSource);
        Assert.True(ChalkDataSource.Unregister(name));
        Assert.False(ChalkDataSource.Unregister(name));
    }

    [Fact]
    public void ServerVersion_is_not_empty()
    {
        using var connection = new ChalkConnection();
        Assert.False(string.IsNullOrEmpty(connection.ServerVersion));
        Assert.Equal(string.Empty, connection.Database);
    }

    [Fact]
    public async Task CreateCommand_returns_a_command_on_the_connection()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        using var command = connection.CreateCommand();
        Assert.Same(connection, command.Connection);
        Assert.Same(connection, ((DbConnection)connection).CreateCommand().Connection);
    }

    [Fact]
    public async Task BeginTransaction_is_refused_since_no_version_is_held_across_commands()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        Assert.Throws<NotSupportedException>(() => connection.BeginTransaction());
        Assert.Throws<NotSupportedException>(() => connection.BeginTransaction(IsolationLevel.Snapshot));
    }

    [Fact]
    public async Task The_context_survives_a_close_and_a_reopen()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        var context = RequestContext.Empty.With("desk", 1);
        connection.Context = context;
        connection.Close();
        connection.Open();
        Assert.Same(context, connection.Context);
        Assert.True(connection.PreparedFor!.ShapeOnly);
    }

    [Fact]
    public void The_connection_string_can_be_set_while_closed()
    {
        using var connection = new ChalkConnection { ConnectionString = "Data Source=one" };
        Assert.Equal("one", connection.DataSource);
        connection.ConnectionString = "Data Source=two";
        Assert.Equal("two", connection.DataSource);
        connection.ConnectionString = null;
        Assert.Equal(string.Empty, connection.ConnectionString);
    }

    [Fact]
    public async Task A_connection_reopens_after_a_close()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        connection.Close();
        connection.Open();
        using var command = new ChalkCommand("SELECT COUNT(*) FROM trades", connection);
        Assert.Equal(12L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Opening_a_disposed_connection_is_refused()
    {
        await using var desk = await DeskAsync();
        var connection = desk.DataSource.CreateConnection();
        connection.Dispose();
        Assert.Throws<ObjectDisposedException>(connection.Open);
    }

    [Fact]
    public void Setting_the_connection_string_of_a_disposed_connection_is_refused()
    {
        var connection = new ChalkConnection();
        connection.Dispose();
        Assert.Throws<ObjectDisposedException>(() => connection.ConnectionString = "Data Source=x");
    }

    [Fact]
    public async Task A_command_on_a_disposed_connection_is_refused_when_it_runs()
    {
        await using var desk = await DeskAsync();
        var connection = desk.DataSource.OpenConnection();
        connection.Dispose();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
    }

    [Fact]
    public void A_connection_with_no_data_source_is_refused_when_it_opens()
    {
        using var connection = new ChalkConnection();
        Assert.Contains("no data source", Assert.Throws<InvalidOperationException>(connection.Open).Message);
    }

    [Fact]
    public async Task Batches_are_not_offered()
    {
        await using var desk = await DeskAsync();
        using var connection = desk.DataSource.OpenConnection();
        Assert.False(connection.CanCreateBatch);
        Assert.False(ChalkProviderFactory.Instance.CanCreateBatch);
        Assert.Throws<NotSupportedException>(() => connection.CreateBatch());
    }
}

/// <summary>Readers: rows, names, ordinals, values, nulls, the schema table and the reader's state.</summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetReaderContractTests(SharedSidecar sidecar)
{
    private async Task<(AdoNetDesk Desk, ChalkDataReader Reader)> ReadAsync(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = await AdoNetDesk.CreateAsync(sidecar);
        var connection = desk.DataSource.OpenConnection();
        var command = new ChalkCommand(sql, connection);
        return (desk, command.ExecuteReader());
    }

    [Fact]
    public async Task A_reader_enumerates_every_row()
    {
        var (desk, reader) = await ReadAsync("SELECT Id FROM trades");
        await using var _ = desk;
        using var __ = reader;
        var count = 0;
        while (reader.Read())
        {
            count++;
        }

        Assert.Equal(12, count);
        Assert.False(reader.Read());
    }

    [Fact]
    public async Task A_reader_gives_its_field_count_and_names()
    {
        var (desk, reader) = await ReadAsync("SELECT Id, Symbol AS sym FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Equal(2, reader.FieldCount);
        Assert.Equal(2, reader.VisibleFieldCount);
        Assert.Equal("Id", reader.GetName(0));
        Assert.Equal("sym", reader.GetName(1));
    }

    [Fact]
    public async Task GetOrdinal_finds_a_name_regardless_of_case()
    {
        var (desk, reader) = await ReadAsync("SELECT Id, Symbol FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Equal(1, reader.GetOrdinal("symbol"));
        Assert.Equal(0, reader.GetOrdinal("ID"));
    }

    [Fact]
    public async Task GetOrdinal_refuses_an_unknown_name()
    {
        var (desk, reader) = await ReadAsync("SELECT Id FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("nope"));
    }

    [Fact]
    public async Task The_indexer_by_name_returns_the_value()
    {
        var (desk, reader) = await ReadAsync("SELECT Id, Symbol FROM trades WHERE Id = 1");
        await using var _ = desk;
        using var __ = reader;
        Assert.True(reader.Read());
        Assert.Equal("JPY", reader["Symbol"]);
        Assert.Equal(1, reader[0]);
    }

    [Fact]
    public async Task GetValues_fills_the_array()
    {
        var (desk, reader) = await ReadAsync("SELECT Id, Symbol, Note FROM trades WHERE Id = 4");
        await using var _ = desk;
        using var __ = reader;
        Assert.True(reader.Read());
        var values = new object[3];
        Assert.Equal(3, reader.GetValues(values));
        Assert.Equal([4, "JPY", DBNull.Value], values);
        Assert.Equal(2, reader.GetValues(new object[2]));
    }

    [Fact]
    public async Task IsDBNull_is_true_for_a_NULL()
    {
        var (desk, reader) = await ReadAsync("SELECT Note FROM trades WHERE Id IN (3, 4) ORDER BY Id");
        await using var _ = desk;
        using var __ = reader;
        Assert.True(reader.Read());
        Assert.False(reader.IsDBNull(0));
        Assert.True(reader.Read());
        Assert.True(reader.IsDBNull(0));
    }

    [Fact]
    public async Task GetSchemaTable_describes_the_columns()
    {
        var (desk, reader) = await ReadAsync("SELECT Id, Note FROM trades");
        await using var _ = desk;
        using var __ = reader;
        var schema = reader.GetSchemaTable();
        Assert.Equal(2, schema.Rows.Count);
        Assert.Equal("Id", schema.Rows[0][SchemaTableColumn.ColumnName]);
        Assert.Equal(0, schema.Rows[0][SchemaTableColumn.ColumnOrdinal]);
        Assert.Equal(typeof(int), schema.Rows[0][SchemaTableColumn.DataType]);
        Assert.Equal(false, schema.Rows[0][SchemaTableColumn.AllowDBNull]);
        Assert.Equal(true, schema.Rows[1][SchemaTableColumn.AllowDBNull]);
        Assert.Equal("VARCHAR", schema.Rows[1]["DataTypeName"]);
    }

    [Fact]
    public async Task NextResult_is_false()
    {
        var (desk, reader) = await ReadAsync("SELECT Id FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.False(reader.NextResult());
        Assert.False(await reader.NextResultAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Reading_after_a_close_is_refused()
    {
        var (desk, reader) = await ReadAsync("SELECT Id FROM trades");
        await using var _ = desk;
        using var __ = reader;
        reader.Close();
        Assert.True(reader.IsClosed);
        Assert.Throws<InvalidOperationException>(() => reader.Read());
        reader.Close();
    }

    [Fact]
    public async Task GetValue_before_Read_is_refused()
    {
        var (desk, reader) = await ReadAsync("SELECT Id FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Throws<InvalidOperationException>(() => reader.GetValue(0));
    }

    [Fact]
    public async Task GetFieldType_gives_the_CLR_type()
    {
        var (desk, reader) = await ReadAsync("SELECT Id, Qty, Price, Score, Live, Day, At, Stamped, Ref, Symbol FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Equal(
            [typeof(int), typeof(long), typeof(decimal), typeof(double), typeof(bool), typeof(DateOnly),
             typeof(DateTime), typeof(DateTimeOffset), typeof(Guid), typeof(string)],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldType));
    }

    [Fact]
    public async Task GetChar_reads_a_one_character_string_and_refuses_a_longer_one()
    {
        var (desk, reader) = await ReadAsync("SELECT SUBSTRING(Symbol FROM 1 FOR 1), Symbol FROM trades WHERE Id = 1");
        await using var _ = desk;
        using var __ = reader;
        Assert.True(reader.Read());
        Assert.Equal('J', reader.GetChar(0));
        Assert.Throws<InvalidCastException>(() => reader.GetChar(1));
    }

    [Fact]
    public async Task GetChars_and_GetBytes_copy_in_chunks()
    {
        var (desk, reader) = await ReadAsync("SELECT Symbol FROM trades WHERE Id = 1");
        await using var _ = desk;
        using var __ = reader;
        Assert.True(reader.Read());
        Assert.Equal(3, reader.GetChars(0, 0, null, 0, 0));
        var buffer = new char[2];
        Assert.Equal(2, reader.GetChars(0, 1, buffer, 0, 2));
        Assert.Equal("PY", new string(buffer));
        Assert.Equal(0, reader.GetChars(0, 9, buffer, 0, 2));
        Assert.Throws<InvalidCastException>(() => reader.GetBytes(0, 0, null, 0, 0));
    }

    [Fact]
    public async Task GetName_gives_the_alias()
    {
        var (desk, reader) = await ReadAsync("SELECT Id AS trade_id FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Equal("trade_id", reader.GetName(0));
    }

    [Fact]
    public async Task A_column_names_its_type_three_ways()
    {
        var (desk, reader) = await ReadAsync("SELECT Price FROM trades");
        await using var _ = desk;
        using var __ = reader;
        Assert.Equal(typeof(decimal), reader.GetFieldType(0));
        Assert.StartsWith("DECIMAL(", reader.GetDataTypeName(0));
        Assert.Equal(Chalk.Ir.TypeKind.Decimal, reader.GetChalkType(0).Kind);
    }

    [Fact]
    public async Task A_reader_enumerates_as_data_records()
    {
        var (desk, reader) = await ReadAsync("SELECT Id FROM trades ORDER BY Id");
        await using var _ = desk;
        using var __ = reader;
        var ids = reader.Cast<IDataRecord>().Select(r => r.GetInt32(0)).ToList();
        Assert.Equal(Enumerable.Range(1, 12), ids);
    }
}

/// <summary>Parameters and their collection.</summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetParameterContractTests(SharedSidecar sidecar)
{
    [Fact]
    public void A_new_parameter_is_an_input_of_type_Object()
    {
        var parameter = new ChalkParameter();
        Assert.Equal(ParameterDirection.Input, parameter.Direction);
        Assert.Equal(DbType.Object, parameter.DbType);
        Assert.False(parameter.IsDbTypeSet);
        Assert.Null(parameter.ChalkType);
    }

    [Fact]
    public void DbType_is_inferred_from_the_value_when_not_set()
    {
        Assert.Equal(DbType.Int32, new ChalkParameter("a", 1).DbType);
        Assert.Equal(DbType.Int64, new ChalkParameter("a", 1L).DbType);
        Assert.Equal(DbType.Decimal, new ChalkParameter("a", 1m).DbType);
        Assert.Equal(DbType.Date, new ChalkParameter("a", new DateOnly(2026, 1, 1)).DbType);
        Assert.Equal(DbType.Guid, new ChalkParameter("a", Guid.Empty).DbType);
    }

    [Fact]
    public void DbType_is_inferred_as_String_from_text()
    {
        Assert.Equal(DbType.String, new ChalkParameter("a", "text").DbType);
    }

    [Fact]
    public void DbType_is_explicit_once_set()
    {
        var parameter = new ChalkParameter("a", 1) { DbType = DbType.Int64 };
        Assert.True(parameter.IsDbTypeSet);
        parameter.Value = "text";
        Assert.Equal(DbType.Int64, parameter.DbType);
    }

    [Fact]
    public void ResetDbType_goes_back_to_inferring_from_the_value()
    {
        var parameter = new ChalkParameter("a", "text") { DbType = DbType.Int64 };
        parameter.ResetDbType();
        Assert.False(parameter.IsDbTypeSet);
        Assert.Equal(DbType.String, parameter.DbType);
    }

    [Fact]
    public void ParameterName_normalises_null_to_empty()
    {
        var parameter = new ChalkParameter { ParameterName = null };
        Assert.Equal(string.Empty, parameter.ParameterName);
        parameter.SourceColumn = null;
        Assert.Equal(string.Empty, parameter.SourceColumn);
    }

    [Fact]
    public void The_DbType_constructor_sets_an_explicit_type()
    {
        var parameter = new ChalkParameter("@at", DbType.DateTimeOffset);
        Assert.True(parameter.IsDbTypeSet);
        Assert.Equal(DbType.DateTimeOffset, parameter.DbType);
        Assert.Equal(TypeKindOf(parameter), Chalk.Ir.TypeKind.TimestampTz);
    }

    [Fact]
    public void Properties_round_trip()
    {
        var parameter = new ChalkParameter
        {
            ParameterName = "@p",
            Value = 5,
            Size = 10,
            Precision = 12,
            Scale = 2,
            IsNullable = true,
            SourceColumn = "col",
            SourceVersion = DataRowVersion.Original,
            SourceColumnNullMapping = true,
            ChalkType = ChalkType.Int64(),
        };
        Assert.Equal(5, parameter.Value);
        Assert.Equal(("@p", 10, (byte)12, (byte)2), (parameter.ParameterName, parameter.Size, parameter.Precision, parameter.Scale));
        Assert.True(parameter.IsNullable);
        Assert.Equal(("col", DataRowVersion.Original, true), (parameter.SourceColumn, parameter.SourceVersion, parameter.SourceColumnNullMapping));
        Assert.Equal(ChalkType.Int64(), parameter.ChalkType);
    }

    [Fact]
    public void Adding_increments_the_count()
    {
        using var command = new ChalkCommand();
        command.Parameters.AddWithValue("a", 1);
        command.Parameters.Add(new ChalkParameter("b", 2));
        Assert.Equal(1, ((DbParameterCollection)command.Parameters).Add(new ChalkParameter("c", 3)) - 1);
        Assert.Equal(3, command.Parameters.Count);
    }

    [Fact]
    public void Adding_another_kind_of_parameter_is_refused()
    {
        using var command = new ChalkCommand();
        Assert.Throws<InvalidCastException>(() => ((DbParameterCollection)command.Parameters).Add(new object()));
    }

    [Fact]
    public void Adding_null_is_refused()
    {
        using var command = new ChalkCommand();
        Assert.Throws<ArgumentNullException>(() => command.Parameters.Add(null!));
        Assert.Throws<ArgumentNullException>(() => ((DbParameterCollection)command.Parameters).Add(null!));
    }

    [Fact]
    public void IndexOf_matches_a_name_regardless_of_case_and_of_the_at_sign()
    {
        using var command = new ChalkCommand();
        command.Parameters.AddWithValue("@Since", 1);
        Assert.Equal(0, command.Parameters.IndexOf("since"));
        Assert.Equal(0, command.Parameters.IndexOf("@SINCE"));
    }

    [Fact]
    public void IndexOf_is_minus_one_for_an_unknown_name()
    {
        using var command = new ChalkCommand();
        Assert.Equal(-1, command.Parameters.IndexOf("nope"));
    }

    [Fact]
    public void Contains_by_name_is_case_insensitive()
    {
        using var command = new ChalkCommand();
        command.Parameters.AddWithValue("Name", 1);
        Assert.True(command.Parameters.Contains("name"));
        Assert.False(command.Parameters.Contains("other"));
    }

    [Fact]
    public void RemoveAt_by_name_removes_the_parameter()
    {
        using var command = new ChalkCommand();
        command.Parameters.AddWithValue("a", 1);
        command.Parameters.AddWithValue("b", 2);
        command.Parameters.RemoveAt("A");
        Assert.Equal("b", command.Parameters[0].ParameterName);
    }

    [Fact]
    public void Clear_removes_every_parameter()
    {
        using var command = new ChalkCommand();
        command.Parameters.AddWithValue("a", 1);
        command.Parameters.Clear();
        Assert.Equal(0, command.Parameters.Count);
    }

    [Fact]
    public void Insert_places_the_parameter_at_the_index()
    {
        using var command = new ChalkCommand();
        command.Parameters.AddWithValue("a", 1);
        command.Parameters.Insert(0, new ChalkParameter("z", 0));
        Assert.Equal("z", command.Parameters[0].ParameterName);
    }

    [Fact]
    public void The_indexer_by_name_sets_and_gets()
    {
        using var command = new ChalkCommand();
        command.Parameters["a"] = new ChalkParameter("a", 1);
        command.Parameters["a"] = new ChalkParameter("a", 2);
        Assert.Equal(1, command.Parameters.Count);
        Assert.Equal(2, command.Parameters["@a"].Value);
    }

    [Fact]
    public void Getting_an_unknown_name_is_refused()
    {
        using var command = new ChalkCommand();
        Assert.Throws<IndexOutOfRangeException>(() => command.Parameters["nope"]);
    }

    [Fact]
    public async Task Either_spelling_of_NULL_binds_as_NULL()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand("SELECT COUNT(*) FROM trades WHERE Note = @n", connection);
        command.Parameters.AddWithValue("n", "n1");
        Assert.Equal(1L, command.ExecuteScalar());
        command.Parameters["n"].Value = null;
        Assert.Equal(0L, command.ExecuteScalar());
        command.Parameters["n"].Value = DBNull.Value;
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task A_Guid_binds_as_a_UUID()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        using var connection = desk.DataSource.OpenConnection();
        using var command = new ChalkCommand("SELECT Id FROM trades WHERE Ref = @r", connection);
        command.Parameters.AddWithValue("r", new Guid(5, 0, 0, [0, 0, 0, 0, 0, 0, 0, 5]));
        Assert.Equal(5, command.ExecuteScalar());
    }

    private static Chalk.Ir.TypeKind? TypeKindOf(ChalkParameter parameter) => parameter.Declared?.Kind;
}

/// <summary>The metadata collections.</summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetSchemaContractTests(SharedSidecar sidecar)
{
    private async Task<(AdoNetDesk Desk, ChalkConnection Connection)> OpenAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = await AdoNetDesk.CreateAsync(sidecar);
        return (desk, desk.DataSource.OpenConnection());
    }

    [Fact]
    public async Task GetSchema_with_no_name_lists_the_collections()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var names = connection.GetSchema().Rows.Cast<DataRow>().Select(r => (string)r[DbMetaDataColumnNames.CollectionName]).ToList();
        Assert.Equal(["MetaDataCollections", "DataSourceInformation", "DataTypes", "Restrictions", "ReservedWords", "Tables", "Columns", "Indexes"], names);
    }

    [Fact]
    public async Task DataSourceInformation_says_how_ChalkQL_quotes_and_marks_parameters()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var row = connection.GetSchema(DbMetaDataCollectionNames.DataSourceInformation).Rows[0];
        Assert.Equal("ChalkQL", row[DbMetaDataColumnNames.DataSourceProductName]);
        Assert.Equal("@{0}", row[DbMetaDataColumnNames.ParameterMarkerFormat]);
        Assert.Equal((int)IdentifierCase.Insensitive, row[DbMetaDataColumnNames.IdentifierCase]);
        Assert.Equal((int)IdentifierCase.Sensitive, row[DbMetaDataColumnNames.QuotedIdentifierCase]);
    }

    [Fact]
    public async Task DataTypes_lists_each_ChalkQL_type_with_its_CLR_type()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var types = connection.GetSchema(DbMetaDataCollectionNames.DataTypes).Rows.Cast<DataRow>()
            .ToDictionary(r => (string)r[DbMetaDataColumnNames.TypeName], r => (string)r[DbMetaDataColumnNames.DataType]);
        Assert.Equal("System.Int32", types["INTEGER"]);
        Assert.Equal("System.DateOnly", types["DATE"]);
        Assert.Equal("System.DateTimeOffset", types["TIMESTAMP WITH TIME ZONE"]);
        Assert.Equal("System.Decimal", types["DECIMAL"]);
    }

    [Fact]
    public async Task ReservedWords_lists_what_the_parser_reserves()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var words = connection.GetSchema(DbMetaDataCollectionNames.ReservedWords).Rows.Cast<DataRow>().Select(r => (string)r[0]).ToHashSet();
        Assert.Contains("SELECT", words);
        Assert.Contains("VALUE", words);
    }

    [Fact]
    public async Task An_unknown_collection_is_refused()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        Assert.Throws<ArgumentException>(() => connection.GetSchema("Nope"));
        Assert.Throws<ArgumentException>(() => connection.GetSchema("Tables", ["main", "trades", "extra"]));
    }

    [Fact]
    public async Task A_null_collection_name_is_refused()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        Assert.Throws<ArgumentNullException>(() => connection.GetSchema(null!));
    }

    [Fact]
    public async Task Tables_lists_the_catalog_tables()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var table = connection.GetSchema("Tables");
        var row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal(("main", "trades", "TABLE", "desk"), ((string)row["TABLE_SCHEMA"], (string)row["TABLE_NAME"], (string)row["TABLE_TYPE"], (string)row["SOURCE_ID"]));
        Assert.Empty(connection.GetSchema("Tables", ["main", "nope"]).Rows);
    }

    [Fact]
    public async Task Tables_is_listed_among_the_collections()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        Assert.Contains(connection.GetSchema().Rows.Cast<DataRow>(), r => (string)r[0] == "Tables" && (int)r[1] == 2);
    }

    [Fact]
    public async Task Columns_lists_each_column_with_its_type_and_nullability()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var columns = connection.GetSchema("Columns", ["main", "trades"]).Rows.Cast<DataRow>().ToList();
        Assert.Equal(12, columns.Count);
        Assert.Equal(("Id", 1, "INTEGER", "NO"), ((string)columns[0]["COLUMN_NAME"], (int)columns[0]["ORDINAL_POSITION"], (string)columns[0]["DATA_TYPE"], (string)columns[0]["IS_NULLABLE"]));
        var note = Assert.Single(connection.GetSchema("Columns", [null, "trades", "note"]).Rows.Cast<DataRow>());
        Assert.Equal("YES", note["IS_NULLABLE"]);
    }

    [Fact]
    public async Task Columns_is_listed_among_the_collections()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        Assert.Contains(connection.GetSchema().Rows.Cast<DataRow>(), r => (string)r[0] == "Columns" && (int)r[1] == 3);
    }

    [Fact]
    public async Task Indexes_lists_the_unique_keys()
    {
        var (desk, connection) = await OpenAsync();
        await using var _ = desk;
        var key = Assert.Single(connection.GetSchema("Indexes").Rows.Cast<DataRow>());
        Assert.Equal(("trades", "Id", true), ((string)key["TABLE_NAME"], (string)key["COLUMN_NAME"], (bool)key["IS_UNIQUE"]));
    }
}

/// <summary>The provider factory, data sources, the connection string builder, exceptions and cancellation.</summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetFactoryContractTests(SharedSidecar sidecar)
{
    [Fact]
    public void The_factory_is_a_singleton()
    {
        Assert.Same(ChalkProviderFactory.Instance, ChalkProviderFactory.Instance);
        Assert.Same(ChalkProviderFactory.Instance, DbProviderFactories.GetFactory(new ChalkConnection()));
    }

    [Fact]
    public void The_factory_makes_a_ChalkConnection()
    {
        Assert.IsType<ChalkConnection>(ChalkProviderFactory.Instance.CreateConnection());
    }

    [Fact]
    public void The_factory_makes_a_ChalkCommand()
    {
        Assert.IsType<ChalkCommand>(ChalkProviderFactory.Instance.CreateCommand());
    }

    [Fact]
    public void The_factory_makes_a_ChalkParameter()
    {
        Assert.IsType<ChalkParameter>(ChalkProviderFactory.Instance.CreateParameter());
    }

    [Fact]
    public void The_factory_makes_a_ChalkConnectionStringBuilder_and_a_data_adapter()
    {
        Assert.IsType<ChalkConnectionStringBuilder>(ChalkProviderFactory.Instance.CreateConnectionStringBuilder());
        Assert.True(ChalkProviderFactory.Instance.CanCreateDataAdapter);
        Assert.IsType<ChalkDataAdapter>(ChalkProviderFactory.Instance.CreateDataAdapter());
        Assert.False(ChalkProviderFactory.Instance.CanCreateCommandBuilder);
    }

    [Fact]
    public async Task A_data_source_makes_a_closed_connection_with_its_connection_string()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        using var connection = desk.DataSource.CreateConnection();
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(desk.DataSource.ConnectionString, connection.ConnectionString);
    }

    [Fact]
    public async Task A_data_source_opens_a_connection()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        using var connection = desk.DataSource.OpenConnection();
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task A_data_source_opens_a_connection_asynchronously()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = await desk.DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task A_data_source_makes_a_command_on_a_connection_of_its_own()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var command = desk.DataSource.CreateCommand("SELECT 1");
        Assert.Equal(ConnectionState.Open, command.Connection!.State);
        Assert.Equal(1, command.ExecuteScalar());
    }

    [Fact]
    public async Task A_disposed_data_source_makes_no_connection()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        using var made = desk.DataSource.CreateConnection();
        await desk.DataSource.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => desk.DataSource.CreateConnection());
        Assert.Throws<ObjectDisposedException>(made.Open);
    }

    [Fact]
    public void Options_that_declare_parameter_types_are_refused()
    {
        Assert.Throws<ArgumentNullException>(() => ChalkDataSourceExtensions.AsDataSource((ChalkEngine)null!));
        var options = new ChalkDataSourceOptions
        {
            Prepare = new PrepareOptions { ParameterTypes = [ChalkType.Int32()] },
        };
        Assert.Throws<ArgumentException>(() => new ChalkDataSource(new NoHost(), options));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ChalkDataSource(new NoHost(), new ChalkDataSourceOptions { StatementCacheSize = -1 }));
    }

    [Fact]
    public void The_builder_round_trips_the_data_source_name()
    {
        var builder = new ChalkConnectionStringBuilder { DataSource = "trades" };
        Assert.Equal("Data Source=trades", builder.ConnectionString);
        Assert.Equal("trades", new ChalkConnectionStringBuilder(builder.ConnectionString).DataSource);
    }

    [Fact]
    public void The_builder_clears_the_name_when_set_to_null()
    {
        var builder = new ChalkConnectionStringBuilder { DataSource = "trades" };
        builder.DataSource = null;
        Assert.Equal(string.Empty, builder.DataSource);
    }

    [Fact]
    public void The_builder_refuses_a_key_it_does_not_have()
    {
        Assert.Throws<ArgumentException>(() => new ChalkConnectionStringBuilder("Data Source=a;Pooling=false"));
        Assert.Throws<ArgumentException>(() => new ChalkConnection("Model=inline:{}"));
    }

    [Fact]
    public void The_builder_reads_the_key_regardless_of_case_and_spelling()
    {
        Assert.Equal("a", new ChalkConnectionStringBuilder("data source=a").DataSource);
        Assert.Equal("b", new ChalkConnectionStringBuilder("DATASOURCE=b").DataSource);
        Assert.Equal("c", new ChalkConnectionStringBuilder("Server=c").DataSource);
    }

    [Fact]
    public void An_empty_builder_names_nothing_and_is_a_DbConnectionStringBuilder()
    {
        var builder = new ChalkConnectionStringBuilder();
        Assert.Equal(string.Empty, builder.DataSource);
        Assert.Empty(builder.Keys.Cast<string>());
        Assert.IsAssignableFrom<DbConnectionStringBuilder>(builder);
    }

    [Fact]
    public void A_ChalkQL_error_is_a_DbException()
    {
        var unavailable = new PlannerUnavailableException("unix:/tmp/none.sock", "refused");
        Assert.IsAssignableFrom<DbException>(unavailable);
        Assert.True(unavailable.IsTransient);
        Assert.Equal(ChalkErrorCodes.PlannerUnavailable, unavailable.Code);
    }

    [Fact]
    public void A_ChalkQL_error_keeps_its_message()
    {
        var error = new PlannerUnavailableException("unix:/tmp/none.sock", "refused");
        Assert.Contains("is unavailable: refused", error.Message);
        Assert.EndsWith("[PlannerUnavailable]", error.Message);
    }

    [Fact]
    public void A_ChalkQL_error_keeps_its_inner_exception()
    {
        var inner = new OperationCanceledException();
        var error = new CommandTimeoutException(TimeSpan.FromSeconds(3), inner);
        Assert.Same(inner, error.InnerException);
        Assert.False(error.IsTransient);
        Assert.Equal(ChalkErrorCodes.CommandTimeout, error.Code);
    }

    [Fact]
    public async Task The_callers_token_cancels_a_command()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades", connection);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteReaderAsync(cancelled.Token));
    }

    [Fact]
    public async Task A_per_read_token_cancels_reading()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, AdoNetDesk.Trades(200), batchSize: 2);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades", connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            while (await reader.ReadAsync(cancelled.Token))
            {
            }
        });
    }

    private sealed class NoHost : StatementHost
    {
        public override ChalkEngine Engine => throw new NotSupportedException();

        public override bool Entitled => false;

        public override ValueTask<PreparedQuery> PrepareAsync(
            string sql, RequestContext? preparedFor, PrepareOptions options, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
