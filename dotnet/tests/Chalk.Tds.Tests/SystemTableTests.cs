using System.Data;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sources.Poco;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// SQL Server's own tables, for a host that asks for them: which there are, what each has in it, how a program's
/// statements about them are answered, and what is refused. Who may be told what is in <see cref="SystemTablePolicyTests"/>.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SystemTableTests(SharedSidecar sidecar)
{
    // ------------------------------------------------------------------ asked for, or not

    /// <summary>A host that does not ask has none of it: each statement is refused as it was, and nothing is made.</summary>
    [Theory]
    [InlineData("SELECT * FROM sys.types")]
    [InlineData("SELECT name FROM chalk.sys.tables")]
    [InlineData("SELECT @@VERSION")]
    [InlineData("SELECT DB_NAME()")]
    [InlineData("SELECT OBJECT_ID('trades')")]
    [InlineData("SELECT * FROM fn_listextendedproperty(default, default, default, default, default, default, default)")]
    public async Task A_host_that_does_not_ask_has_none(string sql)
    {
        Assert.SkipWhen(TdsHost.SystemTablesEverywhere, "Every host of this run asks.");
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var asking = await TdsHost.StartWithSystemTablesAsync(engine);

        await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync(sql));
        await asking.QueryAsync(sql);

        Assert.Null(host.SystemTables);
        Assert.NotNull(asking.SystemTables);
    }

    /// <summary>What Excel and the JDBC driver ask, and what the host's own tables answer, is the same with these tables and without.</summary>
    [Fact]
    public async Task What_was_answered_before_is_answered_the_same()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var without = await TdsHost.StartAsync(engine);
        await using var with = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var one = await without.OpenAsync();
        await using var other = await with.OpenAsync();

        foreach (var sql in new[]
        {
            ExcelConnector.ServerIdentity, ExcelConnector.Tables, ExcelConnector.Routines, ExcelConnector.DatabaseDescription, ExcelConnector.Columns,
            ExcelConnector.ForeignKeys, ExcelConnector.UniqueKeys, ExcelConnector.TableSize,
            "SELECT @@TRANCOUNT", "SELECT SCHEMA_NAME()", "EXEC sp_tables", "EXEC sp_columns_100 '%'", "EXEC sp_fkeys 'currencies'", "EXEC sp_statistics_100 'trades'",
            "SELECT * FROM trades ORDER BY Id", "SELECT Symbol, COUNT(*) FROM trades WHERE Symbol <> 'sys.tables' GROUP BY Symbol",
        })
        {
            Assert.Equal(await AnswerAsync(one, sql), await AnswerAsync(other, sql));
        }

        Assert.Equal(0, with.SystemTables!.Count);
        Assert.DoesNotContain(with.Requests, r => r.Kind == "system");
    }

    /// <summary>A host with a schema of its own named <c>sys</c> keeps it, and is told in its log that it gets no other.</summary>
    [Fact]
    public async Task A_host_with_its_own_sys_keeps_it()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var own = new PocoSourceBuilder("own", "sys").AddTable("tables", [new Venue("XLON", "GB")], t => t.UniqueKey(x => x.Code)).Build();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [own], Planner = sidecar.CreatePlanner() }, Ct);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        Assert.Equal(["XLON|GB"], Texts(await host.QueryAsync("SELECT * FROM sys.tables")));
        await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync("SELECT * FROM sys.columns"));
        await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync("SELECT DB_NAME()"));

        Assert.Equal(0, host.SystemTables!.Count);
        Assert.Contains("schema named sys", host.Log.All, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the tables

    /// <summary>
    /// Each table has the columns it lists for itself, of the types it lists, and each can be named without a table before
    /// it, as programs do, though some are words of SQL's own.
    /// </summary>
    [Fact]
    public async Task Each_table_has_the_columns_it_lists()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        var listed = (await TdsHost.QueryAsync(
                connection,
                "SELECT o.name, c.name, TYPE_NAME(c.system_type_id) FROM sys.system_columns c JOIN sys.system_objects o ON o.object_id = c.object_id ORDER BY o.name, c.column_id"))
            .GroupBy(r => (string)r[0]!, r => (Name: (string)r[1]!, Type: (string)r[2]!))
            .ToList();
        Assert.Equal(SystemTables.All.Count, listed.Count);

        foreach (var table in listed)
        {
            foreach (var columns in new[] { "*", string.Join(", ", table.Select(c => c.Name)), string.Join(", ", table.Select(c => $"[t].[{c.Name}]")) })
            {
                await using var command = new SqlCommand($"SELECT {columns} FROM sys.{table.Key} t", connection);
                await using var reader = await command.ExecuteReaderAsync(Ct);
                Assert.Equal(table.Select(c => $"{c.Name} {Sent(c.Type)}"), Enumerable.Range(0, reader.FieldCount).Select(i => $"{reader.GetName(i)} {reader.GetDataTypeName(i)}"));
                while (await reader.ReadAsync(Ct))
                {
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        _ = reader.GetValue(i);
                    }
                }
            }
        }

        // Every text is sent as nvarchar, and a time as the one type the endpoint sends times in.
        static string Sent(string type) => type switch
        {
            "char" or "varchar" or "nchar" or "sysname" or "sql_variant" => "nvarchar",
            "datetime" => "datetime2",
            "numeric" => "decimal",
            "binary" or "image" => "varbinary",
            _ => type,
        };
    }

    /// <summary>A flag is a <c>bool</c>, a small number a <c>byte</c> and a number an <c>int</c>, as a program that reads each as its documented type needs.</summary>
    [Fact]
    public async Task A_value_is_read_as_its_documented_type()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT i.fill_factor, i.is_unique, i.index_id, i.name, p.rows, c.max_length, c.precision FROM sys.indexes i JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id "
            + "JOIN sys.columns c ON c.object_id = i.object_id WHERE i.name = 'PK_trades' AND c.name = 'Price'", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((byte)0, reader.GetFieldValue<byte>(0));
        Assert.True(reader.GetBoolean(1));
        Assert.Equal(2, reader.GetInt32(2));
        Assert.Equal("PK_trades", reader.GetString(3));
        Assert.Equal(12L, reader.GetInt64(4));
        Assert.Equal(13, reader.GetInt16(5));
        Assert.Equal((byte)28, reader.GetByte(6));
    }

    private static TheoryData<string, string, string[]> Contents() => new()
    {
        { "SELECT name, schema_id FROM sys.schemas ORDER BY name", "name", ["main", "ref", "sys"] },
        { "SELECT * FROM sys.tables ORDER BY name", "name, type, type_desc, is_ms_shipped, create_date, is_memory_optimized, temporal_type",
            ["currencies|U|USER_TABLE|False|NULL|False|0", "fills|U|USER_TABLE|False|NULL|False|0", "trades|U|USER_TABLE|False|NULL|False|0", "venues|U|USER_TABLE|False|NULL|False|0"] },
        { "SELECT o.name, p.name AS of_table, o.type FROM sys.objects o LEFT JOIN sys.objects p ON p.object_id = o.parent_object_id ORDER BY o.type, o.name", "name, of_table, type",
            [
                "FK_fills_venues|fills|F", "fk_fills_trades_0|fills|F", "fk_trades_currencies_0|trades|F", "PK_currencies|currencies|PK", "PK_fills|fills|PK", "PK_trades|trades|PK",
                "PK_venues|venues|PK", "currencies|NULL|U", "fills|NULL|U", "trades|NULL|U", "venues|NULL|U",
            ] },
        { "SELECT c.name, TYPE_NAME(c.user_type_id) AS type, c.* FROM sys.columns c WHERE c.object_id = OBJECT_ID('trades') ORDER BY c.column_id",
            "column_id, name, type, max_length, precision, scale, is_nullable, is_identity, is_computed, default_object_id",
            [
                "1|Id|int|4|10|0|False|False|False|0", "2|Symbol|nvarchar|-1|0|0|False|False|False|0", "3|Qty|bigint|8|19|0|False|False|False|0",
                "4|Price|decimal|13|28|10|False|False|False|0", "5|Score|float|8|53|0|False|False|False|0", "6|Live|bit|1|1|0|False|False|False|0",
                "7|Day|date|3|10|0|False|False|False|0", "8|At|datetime2|8|27|7|False|False|False|0", "9|Stamped|datetimeoffset|10|34|7|False|False|False|0",
                "10|Ref|uniqueidentifier|16|0|0|False|False|False|0", "11|Note|nvarchar|-1|0|0|True|False|False|0", "12|Span|nvarchar|-1|0|0|False|False|False|0",
                "13|Tags|nvarchar|-1|0|0|True|False|False|0", "14|Blob|varbinary|-1|0|0|False|False|False|0", "15|Clock|time|5|16|7|False|False|False|0",
                "16|Lots|smallint|2|5|0|False|False|False|0", "17|Ratio|real|4|24|0|False|False|False|0",
            ] },
        { "SELECT OBJECT_NAME(object_id) AS of_table, i.* FROM sys.indexes i WHERE object_id IN (OBJECT_ID('trades'), OBJECT_ID('fills')) ORDER BY 1, index_id",
            "of_table, index_id, name, type, type_desc, is_unique, is_primary_key, is_unique_constraint, is_disabled, filter_definition",
            [
                "fills|0|NULL|0|HEAP|False|False|False|False|NULL", "fills|2|PK_fills|2|NONCLUSTERED|True|True|False|False|NULL", "fills|3|by_venue|7|NONCLUSTERED HASH|False|False|False|False|NULL",
                "trades|0|NULL|0|HEAP|False|False|False|False|NULL", "trades|2|PK_trades|2|NONCLUSTERED|True|True|False|False|NULL", "trades|3|by_day|2|NONCLUSTERED|False|False|False|False|NULL",
            ] },
        { "SELECT i.name, COL_NAME(ic.object_id, ic.column_id) AS of_column, ic.* FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id ORDER BY i.name, ic.key_ordinal",
            "name, of_column, index_column_id, key_ordinal, is_descending_key, is_included_column",
            [
                "PK_currencies|Code|1|1|False|False", "PK_fills|TradeId|1|1|False|False", "PK_fills|Number|2|2|False|False", "PK_trades|Id|1|1|False|False", "PK_venues|Code|1|1|False|False",
                "by_day|Day|1|1|True|False", "by_day|Symbol|2|2|False|False", "by_venue|Venue|1|1|False|False",
            ] },
        { "SELECT name, OBJECT_NAME(parent_object_id) AS of_table, type, unique_index_id, is_system_named FROM sys.key_constraints ORDER BY name", "name, of_table, type, unique_index_id",
            ["PK_currencies|currencies|PK|2", "PK_fills|fills|PK|2", "PK_trades|trades|PK|2", "PK_venues|venues|PK|2"] },
        { "SELECT f.name, OBJECT_SCHEMA_NAME(f.referenced_object_id) + '.' + OBJECT_NAME(f.referenced_object_id) AS refers_to, COL_NAME(c.parent_object_id, c.parent_column_id) AS from_column, "
            + "COL_NAME(c.referenced_object_id, c.referenced_column_id) AS to_column, f.delete_referential_action_desc, f.is_disabled "
            + "FROM sys.foreign_keys f JOIN sys.foreign_key_columns c ON c.constraint_object_id = f.object_id ORDER BY f.name",
            "name, refers_to, from_column, to_column, delete_referential_action_desc, is_disabled",
            ["FK_fills_venues|ref.venues|Venue|Code|NO_ACTION|False", "fk_fills_trades_0|main.trades|TradeId|Id|NO_ACTION|False", "fk_trades_currencies_0|main.currencies|Symbol|Code|NO_ACTION|False"] },
        { "SELECT OBJECT_NAME(p.object_id) AS of_table, SUM(p.rows) AS n FROM sys.partitions p WHERE p.index_id < 2 GROUP BY p.object_id ORDER BY 1", "of_table, n", ["currencies|3", "fills|3", "trades|12", "venues|2"] },
        { "SELECT OBJECT_NAME(object_id) AS of_table, SUM(row_count) AS n, SUM(used_page_count) AS pages FROM sys.dm_db_partition_stats WHERE index_id IN (0, 1) GROUP BY object_id ORDER BY 1", "of_table, n",
            ["currencies|3", "fills|3", "trades|12", "venues|2"] },
        { "SELECT * FROM sys.databases", "name, database_id, compatibility_level, collation_name, is_read_only, state_desc, create_date, owner_sid", ["chalk|5|160|NULL|True|ONLINE|NULL|NULL"] },
        { "SELECT * FROM sys.server_principals", "name, type, type_desc, sid, create_date", ["alice|S|SQL_LOGIN|NULL|NULL"] },
        { "SELECT * FROM sys.database_principals", "name, type, type_desc, sid, create_date", ["alice|S|SQL_USER|NULL|NULL"] },
        { "SELECT o.name, c.name AS of_column, t.name AS type, i.name AS key_name FROM sys.sysobjects o JOIN sys.syscolumns c ON c.id = o.id JOIN sys.systypes t ON t.xusertype = c.xusertype "
            + "JOIN sys.sysindexkeys k ON k.id = o.id AND k.colid = c.colid JOIN sys.sysindexes i ON i.id = k.id AND i.indid = k.indid WHERE o.xtype = 'U' AND o.name = 'fills' ORDER BY k.indid, k.keyno",
            "name, of_column, type, key_name", ["fills|TradeId|int|PK_fills", "fills|Number|int|PK_fills", "fills|Venue|nvarchar|by_venue"] },
        { "SELECT name FROM sys.system_views WHERE name IN ('tables', 'dm_exec_sessions', 'types') ORDER BY name", "name", ["tables", "types"] },
        { "SELECT COUNT(*) AS n FROM sys.all_objects WHERE schema_id = SCHEMA_ID('sys') AND is_ms_shipped = 0", "n", ["0"] },
    };

    [Fact]
    public async Task A_table_has_what_the_catalog_has()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var (sql, columns, expected) in Contents().Select(c => c.Data))
        {
            var rows = await RowsAsync(connection, sql, columns);
            Assert.Equal(expected.Prepend(sql), rows.Prepend(sql));
        }
    }

    /// <summary>What ChalkQL has none of is a table with its columns and no rows.</summary>
    [Fact]
    public async Task What_there_is_none_of_is_empty()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var table in new[]
        {
            "views", "procedures", "parameters", "sql_modules", "check_constraints", "default_constraints", "computed_columns", "identity_columns", "sequences",
            "synonyms", "triggers", "table_types", "syscomments",
        })
        {
            Assert.Empty(await TdsHost.QueryAsync(connection, $"SELECT * FROM sys.{table}"));
        }
    }

    // ------------------------------------------------------------------ the functions

    private static readonly (string Call, object? Answer)[] Calls =
    [
        ("DB_NAME()", "chalk"),
        ("DB_NAME(DB_ID())", "chalk"),
        ("DB_NAME(1)", null),
        ("DB_ID('CHALK')", 5),
        ("DB_ID('master')", null),
        ("SCHEMA_NAME(SCHEMA_ID('REF'))", "ref"),
        ("SCHEMA_NAME(SCHEMA_ID())", "main"),
        ("SCHEMA_NAME(4)", "sys"),
        ("SCHEMA_ID('nothing')", null),
        ("OBJECT_NAME(OBJECT_ID('trades'))", "trades"),
        ("OBJECT_NAME(OBJECT_ID('chalk..TRADES', 'U'))", "trades"),
        ("OBJECT_NAME(OBJECT_ID('[chalk].[ref].\"venues\"'))", "venues"),
        ("OBJECT_ID('trades', 'V')", null),
        ("OBJECT_ID('venues')", null),
        ("OBJECT_ID('other.main.trades')", null),
        ("OBJECT_ID('main.PK_trades', 'PK') - OBJECT_ID('PK_trades')", 0),
        ("OBJECT_ID(NULL)", null),
        ("OBJECT_ID('[main')", null),
        ("OBJECT_NAME(OBJECT_ID('sys.tables'))", "tables"),
        ("OBJECT_NAME(OBJECT_ID('trades'), 5)", "trades"),
        ("OBJECT_NAME(OBJECT_ID('trades'), 1)", null),
        ("OBJECT_SCHEMA_NAME(OBJECT_ID('ref.venues'))", "ref"),
        ("COL_NAME(OBJECT_ID('trades'), 2)", "Symbol"),
        ("COL_NAME(OBJECT_ID('trades'), 99)", null),
        ("COLUMNPROPERTY(OBJECT_ID('trades'), 'note', 'AllowsNull')", 1),
        ("COLUMNPROPERTY(OBJECT_ID('trades'), 'Price', 'Precision')", 28),
        ("COLUMNPROPERTY(OBJECT_ID('trades'), 'Id', 'IsIdentity')", 0),
        ("COLUMNPROPERTY(OBJECT_ID('trades'), 'none', 'AllowsNull')", null),
        ("COLUMNPROPERTY(0, NULL, NULL)", null),
        ("TYPE_ID('nvarchar')", 231),
        ("TYPE_ID('sys.int')", 56),
        ("TYPE_ID('money2')", null),
        ("TYPE_NAME(231)", "nvarchar"),
        ("TYPE_NAME(256)", "sysname"),
        ("ORIGINAL_LOGIN()", "alice"),
        ("SERVERPROPERTY('ProductVersion')", "16.0.1000.0"),
        ("SERVERPROPERTY('ProductMajorVersion')", "16"),
        ("CAST(SERVERPROPERTY('EngineEdition') AS INT)", 3),
        ("SERVERPROPERTY('Collation')", null),
        ("SERVERPROPERTY('MachineName')", null),
        ("SQL_VARIANT_PROPERTY('text', 'BaseType')", "nvarchar"),
        ("HAS_PERMS_BY_NAME('main.trades', 'OBJECT', 'SELECT')", 1),
        ("HAS_PERMS_BY_NAME('main.trades', 'OBJECT', 'UPDATE')", 0),
        ("HAS_PERMS_BY_NAME('main.nothing', 'OBJECT', 'SELECT')", null),
        ("HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION')", 0),
        ("QUOTENAME('a]b')", "[a]]b]"),
        ("QUOTENAME('a', '''')", "'a'"),
        ("@@TRANCOUNT + 0", 0),
        ("LEFT(@@VERSION, 25)", "Microsoft SQL Server 2022"),
    ];

    [Fact]
    public async Task A_function_answers_from_the_catalog()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var (call, expected) in Calls)
        {
            Assert.Equal((call, expected), (call, Assert.Single(await TdsHost.QueryAsync(connection, $"SELECT {call} AS answer"))[0]));
            // And over rows, where each is asked again for the same.
            Assert.Equal([(call, expected)], (await TdsHost.QueryAsync(connection, $"SELECT {call} AS answer, name FROM sys.types")).Select(r => (call, r[0])).Distinct());
        }
    }

    // ------------------------------------------------------------------ programs

    /// <summary>
    /// What DBeaver's own connection to SQL Server asked, as it was recorded, about a table of each kind it has a page for.
    /// A name after <c>#</c> stands for its number, in a parameter and in a row.
    /// </summary>
    private static TheoryData<string, string[], string, string[]> DBeaver() => new()
    {
        { "SELECT db_name(), schema_name(), original_login()", [], "0, 1, 2", ["chalk|main|alice"] },
        { "SELECT CAST(SERVERPROPERTY('EngineEdition') as INT)", [], "0", ["3"] },
        { "SELECT COLUMNPROPERTY(0, NULL, NULL)", [], "0", ["NULL"] },
        { "SELECT name AS TABLE_CAT FROM sys.databases order by name", [], "TABLE_CAT", ["chalk"] },
        { "SELECT db.* FROM sys.databases db\nORDER BY db.name", [], "name, database_id, is_read_only", ["chalk|5|True"] },
        { "SELECT database_id, SUM(size) FROM sys.master_files WITH(NOWAIT) GROUP BY database_id", [], "database_id", [] },
        { "SELECT * FROM sys.server_principals", [], "name", ["alice"] },
        { "SELECT TOP 1 is_external from sys.tables where 1<>1", [], "is_external", [] },
        { "SELECT * FROM sys.types WHERE is_user_defined = 0 order by name", [], "name, user_type_id",
            [.. SystemType.All.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => $"{t.Name}|{t.UserId}")] },
        { "SELECT DISTINCT s.*,ep.value as description FROM chalk.sys.schemas s\nLEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=3 AND ep.major_id=s.schema_id AND ep.minor_id=0 AND ep.name='MS_Description'\nINNER JOIN chalk.sys.all_objects o ON s.schema_id=o.schema_id",
            [], "name, description", ["main|NULL", "ref|NULL", "sys|NULL"] },
        { "SELECT DISTINCT s.* FROM chalk.sys.schemas s, chalk.sys.sysobjects o\nWHERE s.schema_id=o.uid ORDER BY 1", [], "name", ["main", "ref", "sys"] },
        { "SELECT o.*,ep.value as description FROM chalk.sys.all_objects o\n LEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=o.object_id AND ep.minor_id=0 AND ep.name='MS_Description'\nWHERE o.type IN ('U','S','V','TT') AND o.schema_id = #main.",
            [], "name, type, object_id, description", ["currencies|U|#main.currencies|NULL", "fills|U|#main.fills|NULL", "trades|U|#main.trades|NULL"] },
        { "SELECT c.*,t.name as table_name,t.schema_id,cc.is_persisted,cc.definition as computed_definition, dc.definition as default_definition,dc.name as default_constraint_name,ep.value as description\nFROM chalk.sys.all_columns c\nJOIN chalk.sys.all_objects t ON t.object_id=c.object_id\nLEFT OUTER JOIN chalk.sys.default_constraints dc ON dc.parent_object_id=t.object_id AND dc.parent_column_id=c.column_id\nLEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=t.object_id AND ep.minor_id=c.column_id AND ep.name='MS_Description'\nLEFT OUTER JOIN chalk.sys.computed_columns cc ON cc.object_id=t.object_id AND cc.column_id=c.column_id\nWHERE t.object_id=@P0 ORDER BY c.object_id,c.column_id",
            ["#main.fills"], "column_id, name, user_type_id, is_nullable, table_name, schema_id, is_persisted, default_definition, description",
            ["1|TradeId|56|False|fills|#main.|NULL|NULL|NULL", "2|Number|56|False|fills|#main.|NULL|NULL|NULL", "3|Venue|231|True|fills|#main.|NULL|NULL|NULL", "4|Price|106|False|fills|#main.|NULL|NULL|NULL"] },
        { "SELECT kc.*,t.name as table_name FROM  chalk.sys.key_constraints kc,chalk.sys.all_objects t WHERE kc.parent_object_id=t.object_id AND kc.schema_id=@P0 AND kc.parent_object_id=@P1 ORDER BY kc.name",
            ["#main.", "#main.fills"], "name, type, parent_object_id, table_name, unique_index_id", ["PK_fills|PK|#main.fills|fills|2"] },
        { "SELECT i.*,ic.index_column_id,ic.column_id,ic.key_ordinal,ic.is_descending_key,ic.is_included_column,t.name as table_name\nFROM chalk.sys.indexes i, chalk.sys.index_columns ic, chalk.sys.all_objects t\nWHERE t.object_id = i.object_id AND ic.object_id=i.object_id AND ic.index_id=i.index_id AND t.object_id = @P0\nORDER BY i.object_id,i.index_id,ic.key_ordinal",
            ["#main.trades"], "name, index_id, type, is_unique, index_column_id, column_id, key_ordinal, is_descending_key, table_name",
            ["PK_trades|2|2|True|1|1|1|False|trades", "by_day|3|2|False|1|7|1|True|trades", "by_day|3|2|False|2|2|2|False|trades"] },
        { "SELECT t.name as table_name,fk.name,fk.key_index_id,fk.is_disabled,fk.delete_referential_action,fk.update_referential_action,fkc.*,tr.schema_id referenced_schema_id\nFROM chalk.sys.tables t,chalk.sys.foreign_keys fk,chalk.sys.foreign_key_columns fkc, chalk.sys.tables tr\nWHERE t.object_id = fk.parent_object_id AND fk.object_id=fkc.constraint_object_id AND tr.object_id=fk.referenced_object_id AND t.object_id=@P0\nORDER BY fkc.constraint_object_id, fkc.constraint_column_id",
            ["#main.trades"], "table_name, name, key_index_id, delete_referential_action, constraint_column_id, parent_column_id, referenced_object_id, referenced_column_id, referenced_schema_id",
            ["trades|fk_trades_currencies_0|2|0|1|2|#main.currencies|1|#main."] },
        { "SELECT t.schema_id as schema_id,t.name as table_name,fk.name as key_name FROM chalk.sys.tables t, chalk.sys.foreign_keys fk, chalk.sys.tables tr\nWHERE t.object_id = fk.parent_object_id AND tr.object_id=fk.referenced_object_id AND fk.referenced_object_id=@P0\nORDER BY 1,2,3",
            ["#ref.venues"], "schema_id, table_name, key_name", ["#main.|fills|FK_fills_venues"] },
        { "SELECT t.name, p.rows, SUM(a.total_pages) * 8 AS totalSize, SUM(a.used_pages) * 8 AS usedSize\nFROM chalk.sys.tables t\nINNER JOIN chalk.sys.indexes i ON t.OBJECT_ID = i.object_id\nINNER JOIN chalk.sys.partitions p ON i.object_id = p.OBJECT_ID AND i.index_id = p.index_id\nINNER JOIN chalk.sys.allocation_units a ON p.partition_id = a.container_id\nLEFT OUTER JOIN chalk.sys.schemas s ON t.schema_id = s.schema_id\nWHERE t.schema_id = @P0\nGROUP BY t.name, p.rows",
            ["#main."], "name, rows, totalSize, usedSize", ["currencies|3|0|0", "fills|3|0|0", "trades|12|0|0"] },
        { "SELECT ep.*, TYPE_ID(CAST(SQL_VARIANT_PROPERTY(value, 'BaseType') as nvarchar)) AS value_type FROM chalk.sys.extended_properties ep WHERE ep.major_id=@P0 AND ep.minor_id=@P1 AND ep.class=@P2 ORDER BY ep.minor_id",
            ["#main.trades", "0", "1"], "name", [] },
        { "SELECT ss.*, tt.type_table_object_id,tto.schema_id as type_table_schema_id FROM chalk.sys.types ss\nLEFT JOIN chalk.sys.table_types tt ON ss.name = tt.name AND ss.user_type_id = tt.user_type_id\nLEFT OUTER JOIN chalk.sys.objects tto ON tto.object_id = tt.type_table_object_id\nWHERE ss.is_user_defined = 1",
            [], "name", [] },
        { "SELECT p.*,ep.value as description FROM chalk.sys.all_objects p\nLEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=p.object_id AND ep.minor_id=0 AND ep.name='MS_Description'\nWHERE p.type IN ('P','PC','X','TF','FN','IF') AND p.schema_id=@P0\nORDER BY p.name",
            ["#main."], "name", [] },
        { "SELECT  t.*, (SELECT STRING_AGG(te.type_desc, ', ')\nFROM chalk.sys.trigger_events te\nWHERE t.object_id = te.object_id) as trigger_type\nFROM chalk.sys.triggers t,chalk.sys.all_objects o\nWHERE o.object_id=t.object_id AND o.schema_id=@P0\nORDER BY t.name",
            ["#main."], "name", [] },
        { "SELECT t.* FROM \nchalk.sys.triggers t WHERE t.parent_id=0\nORDER BY t.name", [], "name", [] },
        { "SELECT triggers.name as TRIGGER_NAME, triggers.*, tables.name as OWNER\nFROM chalk.sys.sysobjects triggers,chalk.sys.sysobjects tables\nWHERE triggers.type = 'TR' AND triggers.deltrig = tables.id\n", [], "TRIGGER_NAME", [] },
        { "SELECT s.* FROM  chalk.sys.sequences s WHERE s.schema_id=@P0 ORDER BY s.name", ["#main."], "name", [] },
        { "SELECT s.* FROM  chalk.sys.synonyms s WHERE s.schema_id=@P0 ORDER BY s.name", ["#main."], "name", [] },
        { "SELECT * FROM chalk.sys.synonyms WHERE schema_name(schema_id)=@P0", ["main"], "name", [] },
        { "SELECT c.* FROM chalk.sys.check_constraints c WHERE c.parent_object_id=@P0", ["#main.trades"], "name", [] },
        // What it asks where a page needs a whole schema, and for one of these tables named in its editor.
        { "SELECT o.*,ep.value as description,t.is_external FROM chalk.sys.all_objects o\n LEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=o.object_id AND ep.minor_id=0 AND ep.name='MS_Description'\n LEFT OUTER JOIN chalk.sys.tables t ON t.object_id=o.object_id\nWHERE o.type IN ('U','S','V','TT') AND o.schema_id = #main.",
            [], "name, type, is_external", ["currencies|U|False", "fills|U|False", "trades|U|False"] },
        { "SELECT o.*,ep.value as description,t.is_external FROM chalk.sys.all_objects o\n LEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=o.object_id AND ep.minor_id=0 AND ep.name='MS_Description'\n LEFT OUTER JOIN chalk.sys.tables t ON t.object_id=o.object_id\nWHERE o.type IN ('U','S','V','TT') AND o.schema_id = 4 AND o.name = N'tables'",
            [], "name, type, is_external", ["tables|V|NULL"] },
        { "SELECT c.*,t.name as table_name,t.schema_id,cc.is_persisted,cc.definition as computed_definition, COLUMNPROPERTY(c.object_id, c.name, 'charmaxlen') as char_max_length, dc.definition as default_definition,dc.name as default_constraint_name,ep.value as description\nFROM chalk.sys.all_columns c\nJOIN chalk.sys.all_objects t ON t.object_id=c.object_id\nLEFT OUTER JOIN chalk.sys.default_constraints dc ON dc.parent_object_id=t.object_id AND dc.parent_column_id=c.column_id\nLEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=t.object_id AND ep.minor_id=c.column_id AND ep.name='MS_Description'\nLEFT OUTER JOIN chalk.sys.computed_columns cc ON cc.object_id=t.object_id AND cc.column_id=c.column_id\nWHERE t.object_id=@P0\nORDER BY c.object_id,c.column_id",
            ["#main.fills"], "name, char_max_length", ["TradeId|NULL", "Number|NULL", "Venue|-1", "Price|NULL"] },
        { "SELECT c.*,t.name as table_name,t.schema_id,cc.is_persisted,cc.definition as computed_definition, COLUMNPROPERTY(c.object_id, c.name, 'charmaxlen') as char_max_length, dc.definition as default_definition,dc.name as default_constraint_name,ep.value as description\nFROM chalk.sys.all_columns c\nJOIN chalk.sys.all_objects t ON t.object_id=c.object_id\nLEFT OUTER JOIN chalk.sys.default_constraints dc ON dc.parent_object_id=t.object_id AND dc.parent_column_id=c.column_id\nLEFT OUTER JOIN chalk.sys.extended_properties ep ON ep.class=1 AND ep.major_id=t.object_id AND ep.minor_id=c.column_id AND ep.name='MS_Description'\nLEFT OUTER JOIN chalk.sys.computed_columns cc ON cc.object_id=t.object_id AND cc.column_id=c.column_id\nWHERE t.schema_id=@P0\nORDER BY c.object_id,c.column_id",
            ["#ref."], "table_name, column_id, name, char_max_length", ["venues|1|Code|-1", "venues|2|Country|-1"] },
        { "SELECT i.*,ic.index_column_id,ic.column_id,ic.key_ordinal,ic.is_descending_key,ic.is_included_column,t.name as table_name\nFROM chalk.sys.indexes i, chalk.sys.index_columns ic, chalk.sys.all_objects t\nWHERE t.object_id = i.object_id AND ic.object_id=i.object_id AND ic.index_id=i.index_id AND t.schema_id = @P0\nORDER BY i.object_id,i.index_id,ic.key_ordinal",
            ["#ref."], "table_name, name, index_id, column_id", ["venues|PK_venues|2|1"] },
        { "SELECT kc.*,t.name as table_name FROM \nchalk.sys.key_constraints kc,chalk.sys.all_objects t\nWHERE kc.parent_object_id=t.object_id AND kc.schema_id=@P0\nORDER BY kc.name",
            ["#main."], "name, table_name", ["PK_currencies|currencies", "PK_fills|fills", "PK_trades|trades"] },
        { "SELECT t.name as table_name,fk.name,fk.key_index_id,fk.is_disabled,fk.delete_referential_action,fk.update_referential_action,fkc.*,tr.schema_id referenced_schema_id\nFROM chalk.sys.tables t,chalk.sys.foreign_keys fk,chalk.sys.foreign_key_columns fkc, chalk.sys.tables tr\nWHERE t.object_id = fk.parent_object_id AND fk.object_id=fkc.constraint_object_id AND tr.object_id=fk.referenced_object_id AND t.schema_id=@P0\nORDER BY fkc.constraint_object_id, fkc.constraint_column_id",
            ["#main."], "table_name, name, referenced_object_id, referenced_schema_id", ["fills|FK_fills_venues|#ref.venues|#ref.", "trades|fk_trades_currencies_0|#main.currencies|#main.", "fills|fk_fills_trades_0|#main.trades|#main."] },
        // Its generic connection asks these two of the same server.
        { "SELECT * FROM chalk.sys.sequences WHERE schema_name(schema_id)=@P0", ["main"], "name", [] },
        { "SELECT cast(value as varchar(8000)) as value FROM fn_listextendedproperty ('MS_DESCRIPTION', 'schema', @P0, 'table', @P1, default, default);", ["main", "trades"], "value", [] },
    };

    [Fact]
    public async Task What_DBeaver_asks_is_answered()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        await TdsHost.QueryAsync(connection, "SELECT @@VERSION");

        foreach (var (written, bound, columns, expected) in DBeaver().Select(d => d.Data))
        {
            var sql = await NumberedAsync(connection, written);
            var values = new List<(string, object?)>();
            foreach (var (value, i) in bound.Select((v, i) => (v, i)))
            {
                // It sends a number as bigint, whatever it is compared with.
                var text = await NumberedAsync(connection, value);
                values.Add(($"@P{i}", long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : text));
            }

            var rows = new List<string>();
            foreach (var row in expected)
            {
                rows.Add(await NumberedAsync(connection, row));
            }

            Assert.Equal(rows, await RowsAsync(connection, sql, columns, [.. values]));
        }
    }

    /// <summary>
    /// What it asks that is refused, it goes on without: whether the server is a Sybase, an index written out as SQL,
    /// and who else is connected.
    /// </summary>
    [Theory]
    [InlineData("SELECT TOP 1 1 FROM SYS.SYSPROCEDURE WHERE 1 <> 1", "sys.SYSPROCEDURE is not one of the sys tables this server has. sys.system_views lists those it has.")]
    [InlineData("SELECT STUFF((SELECT ' , ' + C.name FROM chalk.sys.columns C FOR XML PATH('')), 1, 2, '') KeyColumns FROM chalk.sys.indexes I", "FOR XML is not something this server has")]
    [InlineData("SELECT s.*,db.name as database_name,c.connection_id,(select text from sys.dm_exec_sql_text(c.most_recent_sql_handle)) as sql_text\nFROM sys.dm_exec_sessions s\nJOIN sys.dm_exec_connections c ON c.session_id=s.session_id\nLEFT OUTER JOIN sys.sysdatabases db on db.dbid=s.database_id\nORDER BY s.session_id DESC", "sys.dm_exec_sql_text is not one of the sys functions this server has")]
    public async Task What_is_refused_is_refused_by_name_and_the_connection_goes_on(string sql, string says)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();

        var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql));

        Assert.StartsWith(says, refused.Message, StringComparison.Ordinal);
        Assert.Single(await TdsHost.QueryAsync(connection, "SELECT * FROM sys.databases"));
    }

    /// <summary>
    /// The forms that programs which write code from a database put their statements in: numbers made into text to compare,
    /// a type looked up twice, a table asked about in a subquery, a function that gives rows.
    /// </summary>
    private static TheoryData<string, string[]> Forms() => new()
    {
        { "SELECT SCHEMA_NAME(t.schema_id) AS [schema], t.name, CAST(e.value AS nvarchar(MAX)) AS [comment], 'table' AS type, CAST(CASE WHEN t.temporal_type = 2 THEN 1 ELSE 0 END AS bit) AS is_temporal, "
            + "(SELECT MAX(t2.name) FROM sys.tables AS t2 WHERE t2.object_id = t.history_table_id) AS history "
            + "FROM sys.tables AS t LEFT JOIN sys.extended_properties AS e ON e.major_id = t.object_id AND e.minor_id = 0 AND e.class = 1 AND e.name = 'MS_Description' "
            + "WHERE t.is_ms_shipped = 0 AND t.object_id NOT IN (SELECT ep.major_id FROM sys.extended_properties AS ep WHERE ep.minor_id = 0 AND ep.class = 1 AND ep.name = N'microsoft_database_tools_support') "
            + "AND ((SCHEMA_NAME(t.schema_id) = N'main' AND t.name IN (N'trades', N'fills')) OR SCHEMA_NAME(t.schema_id) IN (N'ref'))",
            ["main|fills|NULL|table|False|NULL", "main|trades|NULL|table|False|NULL", "ref|venues|NULL|table|False|NULL"] },
        { "SELECT t.user_type_id, t.name, TYPE_NAME(t2.user_type_id) FROM sys.types t JOIN sys.types t2 ON t.system_type_id = t2.user_type_id WHERE t.name IN ('sysname', 'int')", ["256|sysname|nvarchar", "56|int|int"] },
        { "SELECT c.name, tp.name AS type_name, CAST(c.max_length AS int) AS max_length, cc.is_persisted AS stored, CONVERT(varchar(10), c.column_id) AS n, OBJECT_NAME(c.default_object_id) AS def "
            + "FROM sys.columns AS c JOIN sys.types AS tp ON c.user_type_id = tp.user_type_id LEFT JOIN sys.computed_columns cc ON c.object_id = cc.object_id AND c.column_id = cc.column_id "
            + "WHERE c.object_id = OBJECT_ID(N'[main].[fills]')", ["Number|int|4|NULL|2|NULL", "Price|decimal|13|NULL|4|NULL", "TradeId|int|4|NULL|1|NULL", "Venue|nvarchar|-1|NULL|3|NULL"] },
        { "SELECT i.name, i.fill_factor, COL_NAME(ic.object_id, ic.column_id) FROM sys.indexes i JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id WHERE i.is_hypothetical = 0 "
            + "AND CAST(i.object_id AS nvarchar(12)) + '#' + CAST(i.index_id AS nvarchar(12)) NOT IN (SELECT CAST(parent_object_id AS nvarchar(12)) + '#' + CAST(unique_index_id AS nvarchar(12)) FROM sys.key_constraints)",
            ["by_day|0|Day", "by_day|0|Symbol", "by_venue|0|Venue"] },
        { "SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()", ["160"] },
        { "SELECT 1 FROM fn_listextendedproperty(default, default, default, default, default, default, default)", [] },
        { "SELECT CAST(SERVERPROPERTY('ProductVersion') AS VARCHAR)", ["16.0.1000.0"] },
    };

    [Fact]
    public async Task A_form_that_programs_use_is_read()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var (sql, expected) in Forms().Select(f => f.Data))
        {
            var rows = Texts(await TdsHost.QueryAsync(connection, sql)).Order(StringComparer.Ordinal);
            Assert.Equal(expected.Prepend(sql), rows.Prepend(sql));
        }
    }

    // ------------------------------------------------------------------ ways to ask

    /// <summary>A statement is described without its rows, prepared, and given its parameters' types, as one on the host's tables is.</summary>
    [Fact]
    public async Task A_statement_is_described_and_prepared_as_any_other()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand("SELECT name, object_id FROM sys.tables WHERE object_id = @id", connection);
        command.Parameters.Add("@id", SqlDbType.Int).Value = 0;

        await command.PrepareAsync(Ct);
        foreach (var name in new[] { "trades", "fills" })
        {
            command.Parameters[0].Value = await NumberAsync(connection, "main." + name);
            Assert.Equal(name, await command.ExecuteScalarAsync(Ct));
        }

        // As Microsoft's ODBC driver asks for a statement's columns before it runs it.
        await using var described = new SqlCommand("set fmtonly on SELECT name, object_id FROM sys.tables WHERE object_id = ?\nset fmtonly off", connection);
        await using (var reader = await described.ExecuteReaderAsync(Ct))
        {
            Assert.Equal(["name nvarchar", "object_id int"], Enumerable.Range(0, reader.FieldCount).Select(i => $"{reader.GetName(i)} {reader.GetDataTypeName(i)}"));
            Assert.False(await reader.ReadAsync(Ct));
        }

        Assert.Equal(["@P0|int"], (await TdsHost.QueryAsync(connection, "EXEC sp_describe_undeclared_parameters N'SELECT name FROM sys.tables WHERE object_id = @P0'")).Select(r => $"{r[1]}|{r[3]}"));
    }

    /// <summary>
    /// A <c>tinyint</c> beside a wider whole number is of the wider type, as it is in SQL Server, wherever the two meet: a
    /// client that reads a column as an <c>int</c> is sent one.
    /// </summary>
    [Fact]
    public async Task A_tinyint_beside_a_wider_number_is_of_the_wider_type()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        foreach (var (value, type, expected) in new (string, string, object)[]
        {
            ("compatibility_level", "tinyint", (byte)160),
            ("MAX(compatibility_level)", "tinyint", (byte)160),
            ("ISNULL(compatibility_level, 0)", "tinyint", (byte)160),
            ("COALESCE(compatibility_level, 0)", "int", 160),
            ("CASE WHEN 1 = 1 THEN compatibility_level ELSE 0 END", "int", 160),
            ("COALESCE(compatibility_level, CAST(0 AS smallint))", "smallint", (short)160),
            ("COALESCE(compatibility_level, CAST(0 AS bigint))", "bigint", 160L),
            ("compatibility_level + 1", "int", 161),
            ("1 - compatibility_level", "int", -159),
            ("compatibility_level * 2", "int", 320),
            ("compatibility_level + CAST(1 AS bigint)", "bigint", 161L),
            ("compatibility_level * CAST(2 AS bigint)", "bigint", 320L),
        })
        {
            await using var command = new SqlCommand($"SELECT {value} AS v FROM sys.databases", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.Equal($"{value} {type}", $"{value} {reader.GetDataTypeName(0)}");
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal(expected, reader.GetValue(0));
        }

        foreach (var (other, type, expected) in new (string, string, object[])[]
        {
            ("CAST(1 AS tinyint)", "tinyint", [(byte)1, (byte)160]),
            ("CAST(-1 AS smallint)", "smallint", [(short)-1, (short)160]),
            ("1", "int", [1, 160]),
            ("2147483647", "int", [160, int.MaxValue]),
            ("CAST(-1 AS bigint)", "bigint", [-1L, 160L]),
            ("9223372036854775807", "bigint", [160L, long.MaxValue]),
        })
        {
            foreach (var both in new[] { "UNION", "UNION ALL" })
            {
                await using var command = new SqlCommand($"SELECT compatibility_level AS v FROM sys.databases {both} SELECT {other}", connection);
                await using var reader = await command.ExecuteReaderAsync(Ct);
                Assert.Equal($"{other} {type}", $"{other} {reader.GetDataTypeName(0)}");
                var values = new List<object>();
                while (await reader.ReadAsync(Ct))
                {
                    values.Add(reader.GetValue(0));
                }

                Assert.Equal(expected, values.Order());
            }
        }

        // SQL Server has these overflow. None is sent as what is left of it.
        foreach (var (value, type) in new[] { ("compatibility_level * 2147483647", "int"), ("CAST(300 AS tinyint)", "tinyint") })
        {
            var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, $"SELECT {value} AS v FROM sys.databases"));
            Assert.Contains($"which is all a{(type == "int" ? "n" : string.Empty)} {type} holds", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal("160", Assert.Single(Texts(await TdsHost.QueryAsync(connection, "SELECT compatibility_level FROM sys.databases"))));
    }

    [Fact]
    public async Task Nothing_is_changed()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        var before = await DumpAsync(connection, OfTheHosts);

        foreach (var sql in new[]
        {
            "INSERT INTO sys.tables (name) VALUES ('x')",
            "UPDATE sys.tables SET name = 'x'",
            "DELETE FROM sys.tables",
            "DROP TABLE sys.tables",
            "CREATE TABLE sys.mine (id int)",
            "ALTER TABLE sys.tables ADD x int",
            "INSERT INTO trades SELECT object_id FROM sys.tables",
            "SELECT name INTO mine FROM sys.tables",
            "WITH q AS (SELECT name FROM sys.tables) DELETE FROM q",
            "UPDATE chalk.main.trades SET Qty=1 WHERE Id=1",
            "DELETE FROM chalk.main.trades WHERE Id=1",
            "INSERT INTO chalk.main.currencies (Code,Name) VALUES ('X','Y')",
        })
        {
            await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql));
        }

        Assert.Equal(before, await DumpAsync(connection, OfTheHosts));
        Assert.Equal(["12|7800"], Texts(await TdsHost.QueryAsync(connection, "SELECT COUNT(*), SUM(Qty) FROM trades")));
        Assert.Equal(["3"], Texts(await TdsHost.QueryAsync(connection, "SELECT COUNT(*) FROM currencies")));
    }

    /// <summary>A statement that reads these and the host's own is refused, and told by name which two it read.</summary>
    [Theory]
    [InlineData("SELECT * FROM sys.tables t JOIN trades x ON x.Symbol = t.name", "The statement reads sys.tables and trades.")]
    [InlineData("SELECT * FROM trades WHERE Symbol IN (SELECT name FROM sys.columns)", "The statement reads sys.columns and trades.")]
    [InlineData("SELECT name FROM sys.tables UNION SELECT Symbol FROM main.trades", "The statement reads sys.tables and main.trades.")]
    public async Task The_two_are_not_read_together(string sql, string says)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);

        var refused = await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync(sql));

        Assert.StartsWith(says, refused.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ what is kept

    /// <summary>Nothing is made until a caller asks, connections with one set of rights share one, and it goes with the last of them.</summary>
    [Fact]
    public async Task An_engine_is_kept_while_a_connection_uses_it()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine, attempt => TdsLoginResult.Accept(attempt.UserName));
        await using (var one = await host.OpenAsync("one"))
        {
            await TdsHost.QueryAsync(one, "SELECT * FROM trades");
            Assert.Equal(0, host.SystemTables!.Count);

            Assert.Equal("one", Assert.Single(await TdsHost.QueryAsync(one, "SELECT ORIGINAL_LOGIN()"))[0]);
            await using (var two = await host.OpenAsync("two"))
            {
                Assert.Equal("two", Assert.Single(await TdsHost.QueryAsync(two, "SELECT ORIGINAL_LOGIN()"))[0]);
                Assert.Equal(1, host.SystemTables!.Count);
            }

            Assert.Equal("one", Assert.Single(await TdsHost.QueryAsync(one, "SELECT ORIGINAL_LOGIN()"))[0]);
            Assert.Equal(1, host.SystemTables!.Count);
        }

        while (host.SystemTables!.Count > 0)
        {
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>Rows are what the catalog has at each statement: a table that has grown has more of them, on the same connection.</summary>
    [Fact]
    public async Task A_table_that_grows_is_counted_again()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk").AddTable("venues", [new Venue("XLON", "GB")], t => t.UniqueKey(x => x.Code)).Build();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();
        const string Count = "SELECT rows FROM sys.partitions WHERE object_id = OBJECT_ID('venues') AND index_id = 0";

        Assert.Equal(["1"], Texts(await TdsHost.QueryAsync(connection, Count)));
        await engine.RefreshAsync(r => r.Replace(source.Table<Venue>("venues"), [new Venue("XLON", "GB"), new Venue("XPAR", "FR")]), Ct);

        Assert.Equal(["2"], Texts(await TdsHost.QueryAsync(connection, Count)));
        Assert.Equal(1, host.SystemTables!.Count);
    }

    /// <summary>
    /// Two names that make one number are given two, each its own table's, wherever a number is given: among what one caller
    /// sees, a number is of one thing.
    /// </summary>
    [Fact]
    public async Task Two_names_that_make_one_number_have_two()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (first, second) = SameNumber("main");
        var source = new PocoSourceBuilder("desk")
            .AddTable(first, [new Venue("XLON", "GB")], t => t.UniqueKey(x => x.Code))
            .AddTable(second, [new Venue("XLON", "GB"), new Venue("XPAR", "FR")], t => t.UniqueKey(x => x.Code))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var host = await TdsHost.StartWithSystemTablesAsync(engine);
        await using var connection = await host.OpenAsync();

        Assert.Equal(
            new[] { $"{first}|{first}|1|PK_{first}", $"{second}|{second}|2|PK_{second}" }.Order(StringComparer.Ordinal),
            Texts(await TdsHost.QueryAsync(
                connection,
                "SELECT t.name, OBJECT_NAME(OBJECT_ID('main.' + t.name)), p.rows, k.name FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id = 0 JOIN sys.key_constraints k ON k.parent_object_id = t.object_id"))
                .Order(StringComparer.Ordinal));
        Assert.Equal(4, (await TdsHost.QueryAsync(connection, "SELECT DISTINCT object_id FROM sys.objects")).Count);
    }

    /// <summary>Two table names that make the same number in <paramref name="schema"/>, found by trying them.</summary>
    internal static (string First, string Second) SameNumber(string schema)
    {
        var seen = new Dictionary<int, string>();
        for (var i = 0; ; i++)
        {
            var name = "t" + i.ToString(CultureInfo.InvariantCulture);
            var number = SystemRows.Numbers.ObjectId(schema, name, null, 0);
            if (!seen.TryAdd(number, name))
            {
                return (seen[number], name);
            }
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The text with each name after a <c>#</c> as its number: a table's, or a schema's when a dot ends it.</summary>
    private static async Task<string> NumberedAsync(SqlConnection connection, string text)
    {
        while (text.IndexOf('#', StringComparison.Ordinal) is >= 0 and var at)
        {
            var end = at + 1;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '.'))
            {
                end++;
            }

            text = text[..at] + (await NumberAsync(connection, text[(at + 1)..end])).ToString(CultureInfo.InvariantCulture) + text[end..];
        }

        return text;
    }

    private static async Task<int> NumberAsync(SqlConnection connection, string name) =>
        (int)Assert.Single(await TdsHost.QueryAsync(
            connection, name.EndsWith('.') ? $"SELECT SCHEMA_ID('{name[..^1]}')" : $"SELECT OBJECT_ID('{name}')"))[0]!;

    /// <summary>The columns named, or numbered, of each row, in one line with a bar between them.</summary>
    internal static async Task<List<string>> RowsAsync(SqlConnection connection, string sql, string columns, params (string Name, object? Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync(Ct);
        var places = columns.Split(", ").Select(c => int.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : reader.GetOrdinal(c)).ToList();
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(string.Join('|', places.Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    internal static IEnumerable<string> Texts(IEnumerable<object?[]> rows) =>
        rows.Select(r => string.Join('|', r.Select(v => v is null ? "NULL" : Convert.ToString(v, CultureInfo.InvariantCulture))));

    /// <summary>The tables that have rows about the host's, and few about the system's own.</summary>
    internal static readonly string[] OfTheHosts =
    [
        "schemas", "objects", "columns", "indexes", "index_columns", "key_constraints", "foreign_keys", "foreign_key_columns", "extended_properties", "partitions", "sysobjects",
    ];

    /// <summary>Every row of every table, or of those named, as text.</summary>
    internal static async Task<List<string>> DumpAsync(SqlConnection connection, params string[] tables)
    {
        var all = new List<string>();
        foreach (var table in tables.Length > 0 ? tables : SystemTables.All.Select(t => t.Name))
        {
            all.AddRange(Texts(await TdsHost.QueryAsync(connection, $"SELECT * FROM sys.{table}")).Select(r => $"{table}: {r}").Order(StringComparer.Ordinal));
        }

        return all;
    }

    private static async Task<List<string>> AnswerAsync(SqlConnection connection, string sql)
    {
        try
        {
            await using var command = new SqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var answer = new List<string> { string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => $"{reader.GetName(i)} {reader.GetDataTypeName(i)}")) };
            while (await reader.ReadAsync(Ct))
            {
                answer.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i) is byte[] b ? Convert.ToHexString(b) : reader.GetValue(i))));
            }

            return answer;
        }
        catch (SqlException e)
        {
            return ["refused: " + e.Message];
        }
    }
}
