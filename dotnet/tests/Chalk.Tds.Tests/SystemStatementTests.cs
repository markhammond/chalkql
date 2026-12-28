namespace Chalk.Tds.Tests;

/// <summary>
/// Which statements are about SQL Server's own tables, how each is written for ChalkQL, and which are refused by name.
/// None of it needs an engine.
/// </summary>
public sealed class SystemStatementTests
{
    /// <summary>What reads the host's tables, or no table at all, is the host's to run, and is not touched.</summary>
    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT * FROM trades")]
    [InlineData("SELECT sys FROM trades")]
    [InlineData("SELECT sys.Id FROM trades AS sys")]
    [InlineData("SELECT * FROM main.sys")]
    [InlineData("SELECT 'sys.tables' FROM trades")]
    [InlineData("SELECT 1 /* FROM sys.tables */")]
    [InlineData("SELECT 1 -- @@VERSION")]
    [InlineData("SELECT [sys.tables] FROM trades")]
    [InlineData("WITH q AS (SELECT Id FROM trades) SELECT * FROM q, trades WHERE q.Id = 'sys'")]
    // A function of the catalog's in a statement that reads the host's tables is the host's to know or refuse.
    [InlineData("SELECT OBJECT_ID('trades'), Id FROM trades")]
    [InlineData("SELECT ref.DB_NAME(), 1")]
    [InlineData("INSERT INTO sys.tables (name) VALUES ('x')")]
    [InlineData("DROP TABLE sys.tables")]
    [InlineData("EXEC sys.sp_tables")]
    [InlineData("")]
    [InlineData("/* sys */")]
    public void What_is_not_about_them_is_the_hosts(string sql) => Assert.Null(Read(sql));

    [Theory]
    [InlineData("SELECT name FROM sys.tables")]
    [InlineData("select t.name from SYS.Tables t")]
    [InlineData("SELECT * FROM [sys].[tables]")]
    [InlineData("SELECT * FROM \"sys\".\"tables\"")]
    [InlineData("SELECT * FROM chalk.sys.tables, [CHALK].sys.columns")]
    [InlineData("SELECT * FROM (SELECT name FROM sys.tables) t JOIN (sys.columns c JOIN sys.types y ON c.user_type_id = y.user_type_id) ON 1 = 1")]
    [InlineData("SELECT (SELECT COUNT(*) FROM sys.columns) FROM sys.tables WHERE EXISTS (SELECT 1 FROM sys.views)")]
    [InlineData("WITH q AS (SELECT name FROM sys.tables), r(n) AS (SELECT name FROM q) SELECT * FROM q, r")]
    [InlineData("SELECT name FROM sys.tables UNION SELECT name FROM sys.views ORDER BY name OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY")]
    [InlineData("(SELECT name FROM sys.tables)")]
    [InlineData("SELECT DB_NAME()")]
    [InlineData("SELECT object_id('trades')")]
    [InlineData("SELECT sys.schema_name(5)")]
    [InlineData("SELECT name FROM sys.tables WHERE object_id IS NOT DISTINCT FROM 5")]
    [InlineData("SELECT COUNT(DISTINCT name) FROM sys.tables")]
    [InlineData("SELECT name FROM sys.tables WHERE object_id = @P0;")]
    public void What_is_about_them_is_read_as_it_was_sent(string sql) => Assert.Equal(sql, Read(sql));

    /// <summary>What ChalkQL writes another way, or what means nothing here. Every other character stays where it was.</summary>
    [Theory]
    [InlineData("SELECT @@VERSION", "SELECT [sys].[@@VERSION]()")]
    [InlineData("SELECT @@version, DB_NAME()", "SELECT [sys].[@@VERSION](), DB_NAME()")]
    [InlineData("SELECT value FROM sys.extended_properties", "SELECT [value] FROM sys.extended_properties")]
    [InlineData("SELECT ep.value v, precision AS rows FROM sys.x_columns", null)]
    [InlineData("SELECT p.rows, c.precision FROM sys.partitions p, sys.columns c", "SELECT p.[rows], c.[precision] FROM sys.partitions p, sys.columns c")]
    [InlineData("SELECT name AS value FROM sys.tables ORDER BY value", "SELECT name AS [value] FROM sys.tables ORDER BY [value]")]
    [InlineData("SELECT name FROM sys.tables ORDER BY name OFFSET 1 ROWS", "SELECT name FROM sys.tables ORDER BY name OFFSET 1 ROWS")]
    [InlineData("SELECT name FROM sys.tables WITH (NOLOCK) x", "SELECT name FROM sys.tables               x")]
    [InlineData("SELECT name FROM sys.tables (NOWAIT)", "SELECT name FROM sys.tables         ")]
    [InlineData("SELECT name FROM sys.tables t WITH(NOWAIT, NOLOCK)", "SELECT name FROM sys.tables t                     ")]
    [InlineData("SELECT name COLLATE DATABASE_DEFAULT FROM sys.tables", "SELECT name                          FROM sys.tables")]
    [InlineData("SELECT CAST(name AS nvarchar(max)) FROM sys.tables", "SELECT CAST(name AS VARCHAR     ) FROM sys.tables")]
    [InlineData("SELECT CONVERT(nvarchar(12), object_id) FROM sys.tables", "SELECT CONVERT(VARCHAR(12), object_id) FROM sys.tables")]
    [InlineData("SELECT CAST(name AS sysname), CAST(1 AS bit) FROM sys.tables", "SELECT CAST(name AS VARCHAR(128)), CAST(1 AS BOOLEAN) FROM sys.tables")]
    [InlineData("SELECT CAST(1 AS tinyint) FROM sys.tables", "SELECT CAST(1 AS DECIMAL(3, 0)) FROM sys.tables")]
    public void What_is_written_another_way_is_put_so(string sql, string? expected)
    {
        if (expected is null)
        {
            Assert.Throws<TdsRefusal>(() => Read(sql));
            return;
        }

        Assert.Equal(expected, Read(sql));
    }

    /// <summary>The words changed in a statement about these tables are left as they are in one about the host's.</summary>
    [Theory]
    [InlineData("SELECT value, CAST(1 AS bit), CAST(name AS nvarchar(max)) COLLATE DATABASE_DEFAULT FROM sysdiagrams WITH (NOLOCK) WHERE 'sys' = 'sys'")]
    public void Nothing_is_changed_in_a_statement_of_the_hosts(string sql) => Assert.Null(Read(sql));

    [Theory]
    [InlineData("SELECT * FROM sys.tables JOIN trades ON 1 = 1", "The statement reads sys.tables and trades. One that reads the sys tables can read no other here: read them apart.")]
    [InlineData("SELECT * FROM main.trades WHERE EXISTS (SELECT 1 FROM sys.tables)", "The statement reads sys.tables and main.trades.")]
    [InlineData("SELECT * FROM sys.tables, main.totals(1)", "The statement reads sys.tables and main.totals.")]
    [InlineData("SELECT * FROM sys.tables, INFORMATION_SCHEMA.TABLES", "The statement reads sys.tables and INFORMATION_SCHEMA.TABLES.")]
    // Named in one query of the statement and read in another's scope, it is still the host's or a query's name.
    [InlineData("WITH q AS (SELECT 1 AS n) SELECT * FROM q, main.q, sys.tables", "The statement reads sys.tables and main.q.")]
    [InlineData("SELECT * FROM sys.dm_exec_sessions", "sys.dm_exec_sessions is not one of the sys tables this server has.")]
    [InlineData("SELECT * FROM master.sys.databases", "master.sys.databases is in another database, and this server has one: chalk.")]
    [InlineData("SELECT * FROM other.chalk.sys.databases", "other.chalk.sys.databases is in another database")]
    [InlineData("SELECT * FROM sys.fn_helpcollations()", "sys.fn_helpcollations is not one of the sys functions this server has.")]
    [InlineData("SELECT sys.fn_varbintohexstr(1)", "sys.fn_varbintohexstr is not one of the sys functions this server has.")]
    [InlineData("SELECT @@SPID", "@@SPID is not a value this server has.")]
    [InlineData("SELECT name FROM sys.tables FOR XML PATH('')", "FOR XML is not something this server has")]
    [InlineData("SELECT name FROM sys.tables FOR JSON AUTO", "FOR JSON is not something this server has")]
    [InlineData("SELECT name COLLATE Latin1_General_BIN FROM sys.tables", "COLLATE Latin1_General_BIN is not a collation this server has.")]
    [InlineData("SELECT n = name FROM sys.tables", "SELECT n = names a column in a way ChalkQL does not read.")]
    [InlineData("SELECT DISTINCT TOP (5) [n] = name FROM sys.tables", "SELECT [n] = names a column")]
    [InlineData("SELECT * FROM fn_listextendedproperty(default)", "fn_listextendedproperty takes 7 arguments")]
    public void What_cannot_be_read_is_refused_by_name(string sql, string says) =>
        Assert.StartsWith(says, Assert.Throws<TdsRefusal>(() => Read(sql)).Message, StringComparison.Ordinal);

    /// <summary>A comparison is no name for a column, wherever it stands.</summary>
    [Theory]
    [InlineData("SELECT CASE WHEN type = 'U' THEN 1 END FROM sys.objects")]
    [InlineData("SELECT name FROM sys.objects WHERE type = 'U' AND (parent_object_id = 0)")]
    public void A_comparison_is_read_as_one(string sql) => Assert.Equal(sql, Read(sql));

    /// <summary>A host's own function of the same name is the one that is called, and so the statement is the host's.</summary>
    [Fact]
    public void A_function_the_host_has_is_the_hosts()
    {
        Assert.Null(SystemStatement.Read("SELECT DB_NAME()", "chalk", name => name.Equals("db_name", StringComparison.OrdinalIgnoreCase)));
        Assert.NotNull(SystemStatement.Read("SELECT sys.DB_NAME()", "chalk", _ => true));
    }

    /// <summary>A text that is cut short, or is no statement, is read to its end without a fault.</summary>
    [Theory]
    [InlineData("SELECT * FROM sys.")]
    [InlineData("SELECT * FROM sys.tables WHERE name = 'a")]
    [InlineData("SELECT * FROM sys.tables)))")]
    [InlineData("SELECT ((( FROM sys.tables")]
    [InlineData("SELECT * FROM [sys")]
    [InlineData("SELECT * FROM fn_listextendedproperty(")]
    [InlineData("SELECT * FROM fn_listextendedproperty(default, default")]
    [InlineData("SELECT * FROM sys.tables WITH (")]
    [InlineData("WITH")]
    [InlineData("SELECT sys. FROM")]
    [InlineData("SELECT CAST(name AS nvarchar(max")]
    [InlineData("SELECT x COLLATE")]
    [InlineData("SELECT @@")]
    public void A_text_cut_short_is_read_to_its_end(string sql)
    {
        try
        {
            Read(sql + " ");
            Read(sql);
        }
        catch (TdsRefusal)
        {
            // Refused by name is an answer too.
        }
    }

    private static string? Read(string sql) => SystemStatement.Read(sql, "chalk", _ => false);
}
