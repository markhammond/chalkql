using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// SQL Server's catalog procedures, called as any of its clients may: by name, or in a statement; each answered
/// from ChalkQL's catalog.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SystemProcedureTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_procedure_is_called_by_name_or_in_a_statement()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var byName = new SqlCommand("sys.sp_tables", connection) { CommandType = CommandType.StoredProcedure };
        byName.Parameters.AddWithValue("@table_owner", "main");
        byName.Parameters.AddWithValue("@table_name", "tr%");

        List<object?[]> answers =
        [
            .. await TdsHost.QueryAsync(connection, byName),
            .. await TdsHost.QueryAsync(connection, "EXEC sp_tables 'tr%', N'main'"),
            .. await TdsHost.QueryAsync(connection, "exec [sys].[sp_tables] @table_owner = @P1, @table_name = @P0;", ("@P0", "tr%"), ("@P1", "main")),
            .. await TdsHost.QueryAsync(connection, "sp_tables 'TRADES'"),
        ];

        Assert.Equal<object?[]>(Enumerable.Repeat<object?[]>(["chalk", "main", "trades", "TABLE", null], 4), answers);
        Assert.Equal(4, host.Requests.Count(r => r == ("answered", "sp_tables")));
    }

    [Theory]
    [InlineData("EXEC sp_tables", "main.currencies, main.fills, main.trades, ref.venues")]
    [InlineData("EXEC sp_tables '%', '%', 'chalk'", "main.currencies, main.fills, main.trades, ref.venues")]
    [InlineData("EXEC sp_tables '%s', 'main'", "main.currencies, main.fills, main.trades")]
    [InlineData("EXEC sp_tables @table_type = '''TABLE'',''VIEW'''", "main.currencies, main.fills, main.trades, ref.venues")]
    [InlineData("EXEC sp_tables @table_type = '''VIEW'''", "")]
    [InlineData("EXEC sp_tables '%', @fUsePattern = 0", "")]
    [InlineData("EXEC sp_tables 'trades', @fUsePattern = 0", "main.trades")]
    [InlineData("EXEC sp_tables 'none'", "")]
    public async Task The_tables_asked_for_are_listed(string sql, string expected)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        Assert.Equal(expected, string.Join(", ", (await host.QueryAsync(sql)).Select(r => $"{r[1]}.{r[2]}")));
    }

    [Theory]
    [InlineData("EXEC sp_tables @table_qualifier = 'other'", "to the database chalk")]
    [InlineData("EXEC sp_pkeys @table_owner = 'main'", "give @table_name")]
    [InlineData("EXEC sp_tables @tabel_name = 'trades'", "has no parameter @tabel_name")]
    [InlineData("EXEC sp_tables 'trades', @table_name = 'trades'", "@table_name twice")]
    [InlineData("EXEC sp_pkeys 'trades', 'main', 'chalk', 'more'", "takes 3 values")]
    [InlineData("EXEC sp_columns_100 'trades', @ODBCVer = 'three'", "a whole number for @ODBCVer")]
    [InlineData("EXEC sp_fkeys", "give @pktable_name, @fktable_name or both")]
    [InlineData("EXEC sp_who", "sp_who is not one this server has")]
    [InlineData("EXEC sp_tables; SELECT 1", "one to a statement")]
    public async Task A_call_it_does_not_take_is_refused_and_the_connection_goes_on(string sql, string says)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql));

        Assert.Equal(50_000, refused.Number);
        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
        Assert.Equal([1], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Id = 1")));
    }

    [Fact]
    public async Task A_name_longer_than_any_is_refused()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var refused = await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync("EXEC sp_tables @P0", ("@P0", new string('[', 385))));

        Assert.Contains("at most 384 characters", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A table's columns are described as they are sent: the client is given the same type, size and scale with a result.</summary>
    [Fact]
    public async Task Each_column_is_described_as_the_type_it_is_sent_as()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var listed = await TdsHost.QueryAsync(connection, "EXEC sp_columns_100 'trades', 'main', @ODBCVer = 3");
        await using var command = new SqlCommand("SELECT * FROM main.trades", connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.Default, Ct);
        var sent = await reader.GetColumnSchemaAsync(Ct);

        Assert.Equal(sent.Select(c => c.ColumnName), listed.Select(r => (string)r[3]!));
        Assert.Equal(sent.Select(c => c.DataTypeName), listed.Select(r => (string)r[5]!));
        // A result says of every column that it may be NULL. The listing says which may be, as the catalog has it.
        var declared = engine.Catalog.Schemas.First(s => s.Name == "main").Tables.First(t => t.Name == "trades").Columns;
        Assert.Equal(declared.Select(c => c.Type.Nullable ? "YES" : "NO"), listed.Select(r => (string)r[17]!));
        Assert.Equal(Enumerable.Range(1, listed.Count), listed.Select(r => (int)r[16]!));
        foreach (var (column, row) in sent.Zip(listed))
        {
            switch (column.DataTypeName)
            {
                case "decimal":
                    Assert.Equal((column.NumericPrecision, column.NumericScale), ((int)row[6]!, (short)row[8]!));
                    break;
                case "datetime2" or "datetimeoffset" or "time":
                    Assert.Equal((short)column.NumericScale!, (short)row[8]!);
                    break;
                case "nvarchar" or "varbinary":
                    Assert.Equal(int.MaxValue, column.ColumnSize);
                    Assert.Equal(int.MaxValue / (column.DataTypeName == "nvarchar" ? 2 : 1), (int)row[6]!);
                    break;
                case "date":
                    // Three bytes as it is sent, and six as a client of ODBC's holds one.
                    Assert.Equal((10, 6), ((int)row[6]!, (int)row[7]!));
                    break;
                default:
                    Assert.Equal(column.ColumnSize, (int)row[7]!);
                    break;
            }
        }
    }

    /// <summary>A date has one code to a client of ODBC's version 3 and another to an older one, which is what a client that names no version is.</summary>
    [Fact]
    public async Task A_type_has_the_code_of_the_version_the_client_speaks()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        async Task<object?[]> CodesAsync(string more) =>
            [.. (await TdsHost.QueryAsync(connection, $"EXEC sp_columns_100 'trades', @column_name = '[DA]%t%'{more}")).Select(r => r[4])];

        Assert.Equal([(short)11], await CodesAsync(string.Empty));
        Assert.Equal([(short)93], await CodesAsync(", @ODBCVer = 3"));
    }

    /// <summary>
    /// Every type listed is one the server sends, and a constant of it written as the listing says finds the row
    /// that holds the value.
    /// </summary>
    [Fact]
    public async Task A_constant_is_written_as_the_types_listed_say()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        var fifth = TradeOf(5);
        var values = new Dictionary<string, (string Column, string Text, string? Also)>
        {
            ["bit"] = ("Live", "0", "Id = 5"),
            ["smallint"] = ("Lots", "-5", null),
            ["int"] = ("Id", "5", null),
            ["bigint"] = ("Qty", "500", null),
            ["real"] = ("Ratio", "0.625", null),
            ["float"] = ("Score", "1.25", null),
            ["decimal"] = ("Price", "6.25", null),
            ["nvarchar"] = ("Note", fifth.Note!, null),
            ["varbinary"] = ("Blob", "0500FF", null),
            ["date"] = ("Day", fifth.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "Id = 5"),
            ["time"] = ("Clock", "09:30:05.25", null),
            ["datetime2"] = ("At", fifth.At.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture), null),
            ["datetimeoffset"] = ("Stamped", fifth.Stamped.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture), null),
            ["uniqueidentifier"] = ("Ref", fifth.Ref.ToString(), null),
        };

        var types = await TdsHost.QueryAsync(connection, "sp_datatype_info_100 @ODBCVer=3");

        Assert.Equal(values.Keys.Order(StringComparer.Ordinal), types.Select(r => (string)r[0]!).Order(StringComparer.Ordinal));
        Assert.Equal(types.Select(r => (short)r[1]!).Order(), types.Select(r => (short)r[1]!));
        var wrong = new List<string>();
        foreach (var type in types)
        {
            var (column, text, also) = values[(string)type[0]!];
            var sql = $"SELECT Id FROM main.trades WHERE {column} = {type[3]}{text}{type[4]}{(also is null ? null : " AND " + also)}";
            try
            {
                var found = await TdsHost.QueryAsync(connection, sql);
                if (found is not [[5]])
                {
                    wrong.Add($"{sql}: {found.Count} rows");
                }
            }
            catch (SqlException e)
            {
                wrong.Add($"{sql}: {e.Message}");
            }
        }

        Assert.Empty(wrong);
        Assert.Equal(["date"], (await TdsHost.QueryAsync(connection, "sp_datatype_info_100 91, 3")).Select(r => r[0]));
    }

    [Fact]
    public async Task A_tables_key_is_listed_in_its_order()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        Assert.Equal<object?[]>(
            [
                ["chalk", "main", "fills", "TradeId", (short)1, "PK_fills"],
                ["chalk", "main", "fills", "Number", (short)2, "PK_fills"],
            ],
            await TdsHost.QueryAsync(connection, "EXEC sp_pkeys 'fills'"));

        // What tells one row from another is its key, and no column changes by itself.
        Assert.Equal(["TradeId", "Number"], (await TdsHost.QueryAsync(connection, "EXEC sp_special_columns_100 'fills', 'main', 'chalk', 'R', 'T', 'O', 3")).Select(r => r[1]));
        Assert.Empty(await TdsHost.QueryAsync(connection, "EXEC sp_special_columns_100 'fills', 'main', 'chalk', 'V', 'T', 'U', 3"));
    }

    [Theory]
    [InlineData("@fktable_name = 'fills'", "fills.Venue > venues.Code FK_fills_venues, fills.TradeId > trades.Id fk_fills_trades_0")]
    [InlineData("@fktable_name = 'trades'", "trades.Symbol > currencies.Code fk_trades_currencies_0")]
    [InlineData("@pktable_name = 'trades'", "fills.TradeId > trades.Id fk_fills_trades_0")]
    [InlineData("@pktable_name = 'venues', @pktable_owner = 'ref'", "fills.Venue > venues.Code FK_fills_venues")]
    [InlineData("@pktable_name = 'venues', @pktable_owner = 'main'", "")]
    [InlineData("@pktable_name = 'currencies', @fktable_name = 'trades'", "trades.Symbol > currencies.Code fk_trades_currencies_0")]
    [InlineData("@pktable_name = 'currencies', @fktable_name = 'fills'", "")]
    [InlineData("@pktable_name = '%'", "")]
    public async Task The_relations_asked_for_are_listed(string arguments, string expected)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync("EXEC sp_fkeys " + arguments);

        // The one to another schema has no name in the catalog, and is named for its tables.
        Assert.Equal(expected, string.Join(", ", rows.Select(r => $"{r[6]}.{r[7]} > {r[2]}.{r[3]} {r[11]}")));
        Assert.All(rows, r => Assert.Equal([(short)1, (short)1, (short)1, $"PK_{r[2]}", (short)7], [r[8], r[9], r[10], r[12], r[13]]));
    }

    [Fact]
    public async Task A_tables_indexes_are_listed_after_its_row_count()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        async Task<string[]> IndexesAsync(string arguments) =>
        [
            .. (await TdsHost.QueryAsync(connection, "EXEC sp_statistics_100 " + arguments))
                .Select(r => (short)r[6]! == 0 ? $"{r[2]}: {r[10]} rows" : $"{r[5]} {r[3]} {r[6]} {r[7]} {r[8]} {r[9]}"),
        ];

        Assert.Equal(["trades: 12 rows", "PK_trades 0 3 1 Id A", "by_day 1 3 1 Day D", "by_day 1 3 2 Symbol A"], await IndexesAsync("'trades', 'main'"));
        Assert.Equal(["trades: 12 rows", "PK_trades 0 3 1 Id A"], await IndexesAsync("'trades', 'main', 'chalk', '%', 'Y', 'Q'"));
        Assert.Equal(["fills: 3 rows", "by_venue 1 2 1 Venue "], await IndexesAsync("'fills', @index_name = 'by%'"));
        Assert.Empty(await IndexesAsync("'none'"));
    }

    /// <summary>The caller is named as the host's login decided who they are, whatever user name they typed.</summary>
    [Fact]
    public async Task What_a_caller_may_do_with_a_table_is_read_it()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        Assert.Equal<object?[]>(
            [["chalk", "ref", "venues", "ref", "alice", "SELECT", "NO"]],
            await TdsHost.QueryAsync(connection, "EXEC sp_table_privileges 'ven%'"));
        Assert.Equal<object?[]>(
            [
                ["chalk", "ref", "venues", "Code", "ref", "alice", "SELECT", "NO"],
                ["chalk", "ref", "venues", "Country", "ref", "alice", "SELECT", "NO"],
            ],
            await TdsHost.QueryAsync(connection, "EXEC sp_column_privileges 'venues'"));
    }

    [Theory]
    [InlineData("EXEC sp_stored_procedures '%', '%', 'chalk'", 8)]
    [InlineData("EXEC sp_sproc_columns_100 '%', '%', 'chalk', '%', 3", 19)]
    public async Task There_are_no_procedures_of_a_users_own(string sql, int columns)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(sql, connection);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal(columns, reader.FieldCount);
        Assert.False(await reader.ReadAsync(Ct));
    }
}
