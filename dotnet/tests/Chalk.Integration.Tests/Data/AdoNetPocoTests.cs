using System.Data;
using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// ChalkQL through ADO.NET over in-process tables (design 83 §2, D379): a data source over the engine,
/// its connections, commands, parameters and readers, as a host that speaks <c>System.Data</c> uses
/// them.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetPocoTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AdoNetDesk> DeskAsync(
        IReadOnlyList<Trade>? trades = null, ChalkDataSourceOptions? options = null, int batchSize = 4096)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar, trades, options, batchSize: batchSize);
    }

    /// <summary>A query with a named parameter reads its rows, each column as ChalkQL types it.</summary>
    [Fact]
    public async Task A_command_reads_rows_through_a_data_source()
    {
        await using var desk = await DeskAsync();
        await using var connection = await desk.DataSource.OpenConnectionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Symbol, Qty FROM trades WHERE Symbol = @symbol ORDER BY Id";
        command.Parameters.AddWithValue("@symbol", "EUR");

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.Equal(3, reader.FieldCount);
        Assert.Equal(["Id", "Symbol", "Qty"], Enumerable.Range(0, 3).Select(reader.GetName));
        Assert.Equal([typeof(int), typeof(string), typeof(long)], Enumerable.Range(0, 3).Select(reader.GetFieldType));
        Assert.Equal(["INTEGER", "VARCHAR", "BIGINT"], Enumerable.Range(0, 3).Select(reader.GetDataTypeName));
        var ids = new List<int>();
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetInt32(0));
            Assert.Equal("EUR", reader.GetString(1));
            Assert.Equal(reader.GetInt32(0) * 100L, reader.GetInt64(2));
        }

        Assert.Equal([3, 6, 9, 12], ids);
        Assert.Equal(-1, reader.RecordsAffected);
        Assert.False(reader.NextResult());
    }

    /// <summary>A NULL nothing gives a type is an INTEGER column, with every value NULL.</summary>
    [Fact]
    public async Task A_null_with_no_type_is_read_as_a_nullable_int()
    {
        await using var desk = await DeskAsync();
        await using var connection = await desk.DataSource.OpenConnectionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, NULL AS Note FROM trades WHERE Id = 1";

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.Equal("Note", reader.GetName(1));
        Assert.Equal(typeof(int), reader.GetFieldType(1));
        Assert.Equal("INTEGER", reader.GetDataTypeName(1));
        Assert.True(await reader.ReadAsync(Ct));
        Assert.True(await reader.IsDBNullAsync(1, Ct));
        Assert.Null(await reader.GetFieldValueAsync<int?>(1, Ct));
        Assert.False(await reader.ReadAsync(Ct));
    }

    /// <summary><c>?</c> and <c>$1</c> bind by position in the parameter collection; <c>$1</c> may recur.</summary>
    [Fact]
    public async Task Positional_and_ordinal_parameters_bind_in_collection_order()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();

        await using var positional = new ChalkCommand(
            "SELECT COUNT(*) FROM trades WHERE Id >= ? AND Id <= ?", connection);
        positional.Parameters.Add(new ChalkParameter(null, 3));
        positional.Parameters.Add(new ChalkParameter(null, 7));
        Assert.Equal(5L, positional.ExecuteScalar());

        await using var ordinal = new ChalkCommand(
            "SELECT COUNT(*) FROM trades WHERE Id >= $1 AND Qty >= $1 * 100", connection);
        ordinal.Parameters.Add(new ChalkParameter(null, 10));
        Assert.Equal(3L, ordinal.ExecuteScalar());
    }

    /// <summary>
    /// An optional filter, <c>@id IS NULL OR Id = @id</c>, takes a number or <see cref="DBNull"/>,
    /// which leaves it out (F447). The parameter states no type, and is one parameter written twice.
    /// </summary>
    [Fact]
    public async Task An_optional_filter_is_left_out_by_a_null()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT COUNT(*) FROM trades WHERE (@id IS NULL OR Id = @id) AND (@symbol IS NULL OR Symbol = @symbol)",
            connection);
        var id = command.Parameters.AddWithValue("@id", 3);
        var symbol = command.Parameters.AddWithValue("@symbol", DBNull.Value);

        Assert.Equal(1L, command.ExecuteScalar());
        id.Value = DBNull.Value;
        symbol.Value = "EUR";
        Assert.Equal(4L, command.ExecuteScalar());
    }

    /// <summary>A list bound to a parameter after <c>IN</c> expands into the list, as ChalkQL expands it.</summary>
    [Fact]
    public async Task A_list_after_IN_expands()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades WHERE Id IN @ids ORDER BY Id", connection);
        command.Parameters.AddWithValue("ids", new[] { 2, 5, 11 });

        Assert.Equal([2, 5, 11], await IntsAsync(command));
    }

    /// <summary>
    /// <c>ExecuteScalar</c> answers the first column of the first row, <see cref="DBNull.Value"/> when
    /// that is NULL, and null when there is no row.
    /// </summary>
    [Fact]
    public async Task ExecuteScalar_answers_the_first_value_DBNull_for_NULL_and_null_for_no_row()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT Symbol, Id FROM trades WHERE Id = 2";
        Assert.Equal("GBP", await command.ExecuteScalarAsync(Ct));
        command.CommandText = "SELECT Note FROM trades WHERE Id = 4";
        Assert.Same(DBNull.Value, command.ExecuteScalar());
        command.CommandText = "SELECT Id FROM trades WHERE Id = 99";
        Assert.Null(command.ExecuteScalar());
    }

    /// <summary>
    /// Commands with the same text share one prepared statement, across connections: the data source
    /// keeps it, and the second command plans nothing.
    /// </summary>
    [Fact]
    public async Task Commands_with_the_same_text_share_one_prepared_statement()
    {
        await using var desk = await DeskAsync();
        const string Sql = "SELECT Id FROM trades WHERE Symbol = @symbol ORDER BY Id";
        foreach (var symbol in new[] { "EUR", "JPY", "GBP" })
        {
            await using var connection = desk.DataSource.OpenConnection();
            await using var command = new ChalkCommand(Sql, connection);
            command.Parameters.AddWithValue("symbol", symbol);
            Assert.Equal(4, (await IntsAsync(command)).Count);
        }

        Assert.Equal(1, desk.DataSource.CachedStatements);
        Assert.Equal(1, desk.DataSource.Statements.Misses);
        Assert.Equal(2, desk.DataSource.Statements.Hits);
    }

    /// <summary>
    /// A statement whose table has drifted tenfold since it was planned is stale, and the next command
    /// prepares it again rather than run the plan made for the old numbers.
    /// </summary>
    [Fact]
    public async Task A_stale_statement_is_prepared_again()
    {
        await using var desk = await DeskAsync(AdoNetDesk.Trades(10));
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT COUNT(*) FROM trades", connection);
        Assert.Equal(10L, command.ExecuteScalar());

        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "trades", AdoNetDesk.Trades(400)), Ct);

        Assert.Equal(400L, command.ExecuteScalar());
        Assert.Equal(2, desk.DataSource.Statements.Misses);
        Assert.Equal(1, desk.DataSource.CachedStatements);
    }

    /// <summary>
    /// <see cref="CommandBehavior.SchemaOnly"/> prepares and reads nothing: the reader has the result's
    /// shape and no rows.
    /// </summary>
    [Fact]
    public async Task SchemaOnly_gives_the_shape_and_no_rows()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id, Price, Note FROM trades", connection);

        await using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        Assert.Null(reader.Stats);
        Assert.False(reader.HasRows);
        Assert.False(reader.Read());
        var schema = reader.GetSchemaTable();
        Assert.Equal(["Id", "Price", "Note"], schema.Rows.Cast<DataRow>().Select(r => (string)r[SchemaTableColumn.ColumnName]));
        Assert.Equal([false, false, true], schema.Rows.Cast<DataRow>().Select(r => (bool)r[SchemaTableColumn.AllowDBNull]));
        Assert.Equal(typeof(decimal), schema.Rows[1][SchemaTableColumn.DataType]);
    }

    /// <summary>
    /// <c>GetColumnSchema</c> describes each column by its CLR type, its SQL name and its ChalkQL type,
    /// with a <c>DECIMAL</c>'s precision and scale.
    /// </summary>
    [Fact]
    public async Task The_column_schema_names_each_type_three_ways()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Price, Stamped, Day FROM trades", connection);

        await using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        var columns = reader.GetColumnSchema().Cast<ChalkDbColumn>().ToArray();
        Assert.Equal([typeof(decimal), typeof(DateTimeOffset), typeof(DateOnly)], columns.Select(c => c.DataType));
        Assert.StartsWith("DECIMAL(", columns[0].DataTypeName);
        Assert.Equal(columns[0].ChalkType.Precision, columns[0].NumericPrecision);
        Assert.Equal("TIMESTAMP WITH TIME ZONE", columns[1].DataTypeName);
        Assert.Equal(TypeKind.Date, columns[2].ChalkType.Kind);
        Assert.Equal(TypeKind.Date, reader.GetChalkType(2).Kind);
    }

    /// <summary>
    /// A getter reads what a parameter of the column's type would bind from: wider integers, a value
    /// that fits a narrower one, a <c>DECIMAL</c> at the nearest double, the two timestamps as a wall
    /// clock and an instant. Anything else is refused, naming the column, its type and the getter.
    /// </summary>
    [Fact]
    public async Task A_getter_reads_what_a_parameter_of_the_column_type_would_bind_from()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT Id, Qty, Price, Score, At, Stamped, Day, Ref, Live FROM trades WHERE Id = 2", connection);
        await using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal(2L, reader.GetInt64(0));
        Assert.Equal((short)2, reader.GetInt16(0));
        Assert.Equal(2.0, reader.GetDouble(0));
        Assert.Equal(2m, reader.GetDecimal(0));
        Assert.Equal(200, reader.GetInt32(1));
        Assert.Equal(3.25, reader.GetDouble(2));
        Assert.Equal(3.25m, reader.GetDecimal(2));
        Assert.Equal(0.5m, reader.GetDecimal(3));
        Assert.Equal(DateTimeKind.Unspecified, reader.GetDateTime(4).Kind);
        Assert.Equal(AdoNetDesk.Open.AddMinutes(2), reader.GetDateTime(4));
        Assert.Equal(DateTimeKind.Utc, reader.GetDateTime(5).Kind);
        Assert.Equal(TimeSpan.Zero, reader.GetFieldValue<DateTimeOffset>(5).Offset);
        Assert.Equal(new DateOnly(2026, 12, 3), reader.GetFieldValue<DateOnly>(6));
        Assert.Equal(new DateTime(2026, 12, 3), reader.GetDateTime(6));
        Assert.Equal(new Guid(2, 0, 0, [0, 0, 0, 0, 0, 0, 0, 2]), reader.GetGuid(7));
        Assert.True(reader.GetBoolean(8));
        Assert.Equal(2, reader.GetFieldValue<int?>(0));

        var refused = Assert.Throws<InvalidCastException>(() => reader.GetString(0));
        Assert.Contains("Column 'Id' is INTEGER, which GetString does not read", refused.Message);
        Assert.Contains("GetInt32", refused.Message);
        Assert.Throws<InvalidCastException>(() => reader.GetInt32(3));
        Assert.Throws<InvalidCastException>(() => reader.GetInt64(2));
        Assert.Throws<InvalidCastException>(() => reader.GetBoolean(0));
        Assert.Equal((byte)200, reader.GetByte(1));
        Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<sbyte>(1));
    }

    /// <summary>A NULL is <see cref="DBNull"/> through <c>GetValue</c>, refused by a typed getter, and null as a nullable.</summary>
    [Fact]
    public async Task A_NULL_reads_as_DBNull_and_a_typed_getter_refuses_it()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Note FROM trades WHERE Id = 4", connection);
        await using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.True(reader.IsDBNull(0));
        Assert.Same(DBNull.Value, reader.GetValue(0));
        Assert.Same(DBNull.Value, reader["note"]);
        var refused = Assert.Throws<InvalidCastException>(() => reader.GetString(0));
        Assert.Contains("is NULL in this row", refused.Message);
    }

    /// <summary><c>HasRows</c> looks ahead without losing the first row; <c>SingleRow</c> stops after one.</summary>
    [Fact]
    public async Task HasRows_looks_ahead_and_SingleRow_stops_after_one()
    {
        await using var desk = await DeskAsync(batchSize: 2);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades ORDER BY Id", connection);

        await using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.HasRows);
            Assert.Throws<InvalidOperationException>(() => reader.GetInt32(0));
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
            var count = 1;
            while (reader.Read())
            {
                count++;
            }

            Assert.Equal(12, count);
            Assert.True(reader.Stats!.RowsScanned >= 12);
        }

        await using (var single = command.ExecuteReader(CommandBehavior.SingleRow))
        {
            Assert.True(single.Read());
            Assert.False(single.Read());
        }

        command.CommandText = "SELECT Id FROM trades WHERE Id > 100";
        await using var empty = command.ExecuteReader();
        Assert.False(empty.HasRows);
        Assert.False(empty.Read());
    }

    /// <summary>
    /// A parameter's <see cref="ChalkParameter.ChalkType"/> declares its type where the statement gives
    /// it none to infer; the parameters that state nothing are still typed from the statement.
    /// </summary>
    [Fact]
    public async Task A_stated_type_declares_a_parameter_and_the_rest_are_inferred()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT Id, @bump + 1 AS bumped FROM trades WHERE Symbol = @symbol AND Id < @below ORDER BY Id",
            connection);
        command.Parameters.Add(new ChalkParameter("bump", ChalkType.Int64()) { Value = 41L });
        command.Parameters.AddWithValue("symbol", "JPY");
        command.Parameters.AddWithValue("below", 8);

        await using var reader = command.ExecuteReader();
        Assert.Equal(typeof(long), reader.GetFieldType(1));
        var rows = new List<(int, long)>();
        while (reader.Read())
        {
            rows.Add((reader.GetInt32(0), reader.GetInt64(1)));
        }

        Assert.Equal([(1, 42L), (4, 42L), (7, 42L)], rows);
    }

    /// <summary>
    /// A parameter written twice is declared once, and a list after <c>IN</c> by its element type, which
    /// holds for every element: declared BIGINT, both bind a value no INTEGER holds.
    /// </summary>
    [Fact]
    public async Task A_repeated_parameter_and_a_list_are_each_declared_once()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var repeated = new ChalkCommand(
            "SELECT COUNT(*) FROM trades WHERE Id >= @low AND Qty >= @low * 100", connection);
        repeated.Parameters.Add(new ChalkParameter("low", ChalkType.Int64()) { Value = 10L });
        await using var listed = new ChalkCommand("SELECT Id FROM trades WHERE Id IN @ids ORDER BY Id", connection);
        listed.Parameters.Add(new ChalkParameter("ids", ChalkType.Int64()) { Value = new[] { 2L, 5_000_000_000L, 9L } });

        Assert.Equal(3L, repeated.ExecuteScalar());
        repeated.Parameters["low"].Value = 5_000_000_000L;
        Assert.Equal(0L, repeated.ExecuteScalar());
        Assert.Equal([2, 9], await IntsAsync(listed));
    }

    /// <summary>
    /// A list that may be left out: NULL keeps every row, an empty list none, and one value is a list of
    /// it, with the parameter's type declared and without.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_optional_list_is_left_out_by_a_null(bool declared)
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var all = new ChalkCommand("SELECT Id FROM trades ORDER BY Id", connection);
        await using var command = new ChalkCommand(
            "SELECT Id FROM trades WHERE @ids IS NULL OR Id IN @ids ORDER BY Id", connection);
        var ids = declared ? new ChalkParameter("ids", ChalkType.Int64()) : new ChalkParameter { ParameterName = "ids" };
        command.Parameters.Add(ids);

        foreach (var (value, expected) in new (object, int[])[]
        {
            (new[] { 9L, 2L }, [2, 9]), (DBNull.Value, [.. await IntsAsync(all)]), (Array.Empty<long>(), []), (5L, [5]),
        })
        {
            ids.Value = value;
            Assert.Equal(expected, await IntsAsync(command));
        }
    }

    /// <summary>
    /// <see cref="DbType.DateTime"/> declares nothing, since every tool writes it for any
    /// <see cref="DateTime"/>: a UTC instant compared with a <c>TIMESTAMP WITH TIME ZONE</c> binds,
    /// typed from the column.
    /// </summary>
    [Fact]
    public async Task DbType_DateTime_declares_nothing_so_a_UTC_instant_binds_to_an_instant_column()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT COUNT(*) FROM trades WHERE Stamped > @since", connection);
        command.Parameters.Add(new ChalkParameter("since", DbType.DateTime)
        {
            Value = DateTime.SpecifyKind(AdoNetDesk.Open.AddMinutes(9), DateTimeKind.Utc),
        });

        Assert.True(command.Parameters[0].IsDbTypeSet);
        Assert.Null(command.Parameters[0].Declared);
        Assert.Equal(3L, command.ExecuteScalar());
    }

    /// <summary>A value the parameter's type cannot hold is refused by name, as a <see cref="DbException"/>.</summary>
    [Fact]
    public async Task A_value_that_does_not_bind_is_refused_as_a_DbException()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT COUNT(*) FROM trades WHERE Id = @id", connection);
        command.Parameters.AddWithValue("id", "seven");

        var refused = Assert.Throws<ParameterBindingException>(() => command.ExecuteScalar());
        Assert.IsAssignableFrom<DbException>(refused);
        Assert.Equal(ChalkErrorCodes.ParameterBinding, refused.Code);
        Assert.False(refused.IsTransient);
        Assert.Contains("@id", refused.Message);
        Assert.DoesNotContain("seven", refused.Message);
    }

    /// <summary>
    /// What ChalkQL does not have is refused by name: statements that change data, transactions, a
    /// command that is not text, another database.
    /// </summary>
    [Fact]
    public async Task What_ChalkQL_does_not_have_is_refused_by_name()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT 1", connection);

        Assert.Contains("no statements that change data", Assert.Throws<NotSupportedException>(() => command.ExecuteNonQuery()).Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Contains("no transactions", Assert.Throws<NotSupportedException>(() => connection.BeginTransaction()).Message);
        Assert.Throws<NotSupportedException>(() => command.CommandType = CommandType.StoredProcedure);
        Assert.Throws<NotSupportedException>(() => connection.ChangeDatabase("other"));
        Assert.Throws<ArgumentException>(() => ((DbCommand)command).Transaction = new FakeTransaction(connection));
        command.Parameters.Add(new ChalkParameter("out", 1) { Direction = ParameterDirection.Output });
        command.CommandText = "SELECT @out";
        Assert.Throws<NotSupportedException>(() => command.ExecuteReader());
    }

    /// <summary>
    /// The synchronous calls run under a synchronization context without posting to it: the engine's
    /// work is started on the thread pool, so a UI thread that waits cannot deadlock it.
    /// </summary>
    [Fact]
    public async Task Synchronous_calls_post_nothing_to_the_callers_context()
    {
        await using var desk = await DeskAsync();
        var previous = SynchronizationContext.Current;
        var context = new RefusingContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            using var connection = desk.DataSource.OpenConnection();
            using var command = new ChalkCommand("SELECT Id FROM trades WHERE Id <= @n ORDER BY Id", connection);
            command.Parameters.AddWithValue("n", 3);
            using var reader = command.ExecuteReader();
            var ids = new List<int>();
            while (reader.Read())
            {
                ids.Add(reader.GetInt32(0));
            }

            Assert.Equal([1, 2, 3], ids);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Equal(0, context.Posts);
    }

    /// <summary>
    /// A command that runs past its <c>CommandTimeout</c>, reading included, is cancelled with a
    /// <see cref="CommandTimeoutException"/>, which is a <see cref="DbException"/>.
    /// </summary>
    [Fact]
    public async Task A_command_past_its_timeout_is_cancelled_with_a_CommandTimeoutException()
    {
        await using var desk = await DeskAsync(AdoNetDesk.Trades(400), batchSize: 2);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades", connection);

        // Planned first, under the default timeout: a busy planner must not spend the second the test
        // gives the reading.
        await command.PrepareAsync(Ct);
        command.CommandTimeout = 1;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        var timedOut = await Assert.ThrowsAsync<CommandTimeoutException>(async () =>
        {
            while (await reader.ReadAsync(Ct))
            {
            }
        });

        Assert.IsAssignableFrom<DbException>(timedOut);
        Assert.Equal(ChalkErrorCodes.CommandTimeout, timedOut.Code);
        Assert.Equal(TimeSpan.FromSeconds(1), timedOut.Timeout);
    }

    /// <summary><c>Cancel</c> stops a running command; on an idle one it does nothing.</summary>
    [Fact]
    public async Task Cancel_stops_a_running_command_and_does_nothing_when_idle()
    {
        await using var desk = await DeskAsync(AdoNetDesk.Trades(400), batchSize: 2);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades", connection);
        command.Cancel();

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        command.Cancel();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            while (await reader.ReadAsync(Ct))
            {
            }
        });
        Assert.IsNotType<CommandTimeoutException>(cancelled);
    }

    /// <summary>
    /// A data adapter fills a table, typed as ChalkQL reads each value. A name the statement repeats
    /// comes as the planner names it, <c>Id0</c>, so the adapter has nothing to number.
    /// </summary>
    [Fact]
    public async Task A_data_adapter_fills_a_table()
    {
        await using var desk = await DeskAsync();
        await using var connection = desk.DataSource.OpenConnection();
        using var adapter = new ChalkDataAdapter("SELECT t.Id, t.Day, t.Id FROM trades AS t WHERE t.Id <= 3 ORDER BY t.Id", connection);
        var table = new DataTable();

        Assert.Equal(3, adapter.Fill(table));
        Assert.Equal(["Id", "Day", "Id0"], table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(typeof(DateOnly), table.Columns[1].DataType);
        Assert.Equal(new DateOnly(2026, 12, 2), table.Rows[0][1]);
    }

    /// <summary>
    /// Closing a connection closes its readers; a reader opened with <c>CloseConnection</c> closes its
    /// connection.
    /// </summary>
    [Fact]
    public async Task Closing_a_connection_closes_its_readers_and_CloseConnection_closes_the_connection()
    {
        await using var desk = await DeskAsync();
        var connection = desk.DataSource.OpenConnection();
        var command = new ChalkCommand("SELECT Id FROM trades", connection);
        var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        connection.Close();
        Assert.True(reader.IsClosed);
        Assert.Throws<InvalidOperationException>(() => reader.Read());

        connection.Open();
        var closing = command.ExecuteReader(CommandBehavior.CloseConnection);
        closing.Close();
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    /// <summary>
    /// A registered data source opens from a connection string naming it; an unknown name is refused
    /// when the connection opens; disposing the data source frees its name.
    /// </summary>
    [Fact]
    public async Task A_registered_data_source_opens_from_its_connection_string()
    {
        await using var desk = await DeskAsync();
        var name = "trades-" + Guid.NewGuid().ToString("n");
        ChalkDataSource.Register(name, desk.DataSource);
        Assert.Equal($"Data Source={name}", desk.DataSource.ConnectionString);

        await using (var connection = new ChalkConnection($"Data Source={name}"))
        {
            await connection.OpenAsync(Ct);
            Assert.Equal(name, connection.DataSource);
            await using var command = new ChalkCommand("SELECT COUNT(*) FROM trades", connection);
            Assert.Equal(12L, command.ExecuteScalar());
        }

        var registered = (ChalkDataSource)ChalkProviderFactory.Instance.CreateDataSource($"Data Source={name}");
        Assert.Same(desk.DataSource, registered);
        Assert.Throws<InvalidOperationException>(() => ChalkDataSource.Register(name, desk.DataSource));

        await using var unknown = new ChalkConnection("Data Source=nobody-" + Guid.NewGuid().ToString("n"));
        Assert.Contains("No ChalkQL data source is registered", Assert.Throws<InvalidOperationException>(unknown.Open).Message);

        await desk.DataSource.DisposeAsync();
        Assert.Null(ChalkDataSource.Find(name));
    }

    /// <summary>A command made by the data source opens a connection of its own, and closes it when disposed.</summary>
    [Fact]
    public async Task A_data_source_command_owns_its_connection()
    {
        await using var desk = await DeskAsync();
        var command = desk.DataSource.CreateCommand("SELECT COUNT(*) FROM trades");
        var connection = command.Connection!;
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(12L, await command.ExecuteScalarAsync(Ct));

        await command.DisposeAsync();
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    private static async Task<List<int>> IntsAsync(ChalkCommand command)
    {
        var values = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetInt32(0));
        }

        return values;
    }

    /// <summary>A context that counts what is posted to it, and runs it on the pool so a test never hangs.</summary>
    private sealed class RefusingContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            d(state);
        }
    }

    private sealed class FakeTransaction(DbConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.Snapshot;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }
}
