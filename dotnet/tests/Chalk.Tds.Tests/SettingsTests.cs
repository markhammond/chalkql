using Chalk.Client;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// What a client sets for its connection: a row limit that every statement keeps to, what may be said about
/// transactions where nothing changes data, two that are taken and not applied, and those refused. The
/// texts are those Microsoft's JDBC driver was recorded sending; <see cref="JdbcProbe"/> sends them through it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SettingsTests(SharedSidecar sidecar)
{
    private static async Task SetAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<int>> IdsAsync(SqlConnection connection, string sql, params (string, object?)[] values) =>
        [.. (await TdsHost.QueryAsync(connection, sql, values)).Select(r => (int)r[0]!)];

    /// <summary>
    /// The limit holds for each statement after it, however the client sends one, until it is lifted; and for the
    /// first rows of the statement's own order.
    /// </summary>
    [Fact]
    public async Task A_row_limit_holds_for_every_statement_until_it_is_lifted()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var other = await host.OpenAsync();
        await using var prepared = new SqlCommand("SELECT Id FROM trades WHERE Id > @from ORDER BY Id", connection);
        prepared.Parameters.Add("@from", System.Data.SqlDbType.Int).Value = 4;
        await prepared.PrepareAsync(Ct);

        await SetAsync(connection, "SET ROWCOUNT 3");

        Assert.Equal([12, 11, 10], await IdsAsync(connection, "SELECT Id FROM trades ORDER BY Id DESC"));
        Assert.Equal([5, 6, 7], await IdsAsync(connection, "SELECT Id FROM trades WHERE Id > @from ORDER BY Id", ("@from", 4)));
        Assert.Equal([5, 6, 7], (await TdsHost.QueryAsync(connection, prepared)).Select(r => (int)r[0]!));
        Assert.Equal([1, 2], await IdsAsync(connection, "SELECT TOP 2 Id FROM trades ORDER BY Id"));
        Assert.Equal([9], await IdsAsync(connection, "SELECT Id FROM trades WHERE Id = 9"));
        Assert.Equal([12L], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT COUNT(*) FROM trades")));
        Assert.Equal(3, (await TdsHost.QueryAsync(connection, "EXEC sp_columns_100 'trades'")).Count);
        Assert.Equal(12, (await IdsAsync(other, "SELECT Id FROM trades")).Count);

        await SetAsync(connection, "set rowcount 5;");
        Assert.Equal(5, (await IdsAsync(connection, "SELECT Id FROM trades")).Count);

        await SetAsync(connection, "SET ROWCOUNT 0");
        Assert.Equal(12, (await IdsAsync(connection, "SELECT Id FROM trades")).Count);
        Assert.Equal(8, (await TdsHost.QueryAsync(connection, prepared)).Count);
    }

    /// <summary>
    /// A tool shows more rows by raising the limit and running the same statement again, then keeps what is past
    /// the ones it has. Rows that tie on the sort key stay where they were, so it shows each row once.
    /// </summary>
    [Fact]
    public async Task A_higher_limit_gives_the_same_rows_first()
    {
        await using var engine = await EngineAsync(sidecar, 1_000);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        const string Sorted = "SELECT Id FROM chalk.main.trades ORDER BY Symbol";

        List<int> shown = [];
        foreach (var limit in new[] { 200, 400, 600, 800, 0 })
        {
            await SetAsync(connection, $"SET ROWCOUNT {limit}");
            var rows = (await IdsAsync(connection, Sorted)).ToList();
            Assert.Equal(shown, rows.Take(shown.Count));
            shown = rows;
        }

        Assert.Equal(Enumerable.Range(1, 1_000), shown.Order());
    }

    /// <summary>What is past the limit is not read either: a tool that asks for the first rows of a long table waits for those.</summary>
    [Fact]
    public async Task A_row_limit_stops_the_source()
    {
        // Never pauses: it only counts.
        var valve = new Valve(pauseAt: 0);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await SetAsync(connection, "SET ROWCOUNT 10");

        var rows = await TdsHost.QueryAsync(connection, "SELECT Id, Val FROM gauge");

        Assert.Equal(10, rows.Count);
        Assert.True(valve.Read < Gauges.Total / 10, $"the source read {valve.Read} of {Gauges.Total} rows for ten");
        Assert.Equal([1], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Id FROM gauge WHERE Id = 1")));
    }

    /// <summary>A pooled connection handed out again has none of what its last user set.</summary>
    [Fact]
    public async Task A_pooled_connection_forgets_its_settings()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using (var first = await host.OpenAsync(pooling: true))
        {
            await SetAsync(first, "SET ROWCOUNT 2");
            Assert.Equal(2, (await IdsAsync(first, "SELECT Id FROM trades")).Count);
        }

        await using var second = await host.OpenAsync(pooling: true);

        Assert.Equal(12, (await IdsAsync(second, "SELECT Id FROM trades")).Count);
        Assert.Single(host.Logins);
    }

    /// <summary>
    /// Auto-commit turned off and on, a commit, a rollback and the isolation level that is so already, byte for byte
    /// as the JDBC driver sends them. There is never a transaction, and the connection says so.
    /// </summary>
    [Fact]
    public async Task What_a_client_says_of_transactions_is_taken_and_none_is_begun()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var sql in new[]
        {
            "set implicit_transactions on ",
            "IF @@TRANCOUNT > 0 COMMIT TRAN",
            "IF @@TRANCOUNT > 0 ROLLBACK TRAN",
            "set implicit_transactions off IF @@TRANCOUNT > 0 COMMIT TRAN ",
            "set transaction isolation level  read committed ",
            "set transaction isolation level  read uncommitted ",
            "SET CURSOR_CLOSE_ON_COMMIT ON",
            "SET CURSOR_CLOSE_ON_COMMIT OFF",
            "SET QUOTED_IDENTIFIER ON",
            "SET CONCAT_NULL_YIELDS_NULL ON",
            "SET TEXTSIZE 2147483647",
            "SET TEXTSIZE 2",
            " set lock_timeout -1",
            " set lock_timeout 1000",
            "SET LOCK_TIMEOUT 0",
        })
        {
            await SetAsync(connection, sql);
            Assert.Equal([5], await IdsAsync(connection, "SELECT Id FROM trades WHERE Id = 5"));
            Assert.Equal([0], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT @@TRANCOUNT")));
        }

        Assert.Equal(15, host.Requests.Count(r => r.Kind == "setting"));
        // Long values are not cut: text comes whole after SET TEXTSIZE 2.
        Assert.Equal([TradeOf(5).Note], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT Note FROM trades WHERE Id = 5")));
        // A program that begins one by name wants what a transaction holds, and is told there is none.
        var begun = await Assert.ThrowsAsync<SqlException>(async () => await connection.BeginTransactionAsync(Ct));
        Assert.Contains("Transactions are not supported", begun.Message, StringComparison.Ordinal);
    }

    /// <summary>What could not be kept to is refused by name, and the connection goes on as it was.</summary>
    [Theory]
    [InlineData("set transaction isolation level  repeatable read ", "The isolation level REPEATABLE READ is not supported")]
    [InlineData("set transaction isolation level  serializable ", "The isolation level SERIALIZABLE is not supported")]
    [InlineData("set transaction isolation level  snapshot ", "The isolation level SNAPSHOT is not supported")]
    [InlineData("IF @@TRANCOUNT = 0 BEGIN BEGIN TRAN IF @@TRANCOUNT = 2 COMMIT TRAN END SAVE TRAN [here]", "Savepoints are not supported")]
    [InlineData("SET TEXTSIZE -2", "SET TEXTSIZE is not one this server takes")]
    [InlineData("SET LOCK_TIMEOUT soon", "SET LOCK_TIMEOUT is not one this server takes")]
    [InlineData("SET QUOTED_IDENTIFIER OFF", "QUOTED_IDENTIFIER cannot be turned off")]
    [InlineData("SET CONCAT_NULL_YIELDS_NULL OFF", "CONCAT_NULL_YIELDS_NULL cannot be turned off")]
    [InlineData("SET ROWCOUNT -1", "ROWCOUNT takes a whole number of rows")]
    [InlineData("SET ROWCOUNT 2147483648", "ROWCOUNT takes a whole number of rows")]
    [InlineData("SET ROWCOUNT 0; SET LANGUAGE French; SELECT Id FROM trades", "SET LANGUAGE is not one this server takes")]
    [InlineData("SET ROWCOUNT 0 SET ROWCOUNT many SELECT Id FROM trades", "ROWCOUNT takes a whole number of rows")]
    [InlineData("SET @a = (SELECT 1) SELECT Id FROM trades", "SET … is not one this server takes")]
    [InlineData("SET; SELECT Id FROM trades", "A setting is not one this server takes")]
    [InlineData("SET NOCOUNT ON; SET ROWCOUNT 0; SELECT 'secret", "")]
    [InlineData("SET ROWCOUNT 0 /* SELECT Id FROM trades", "")]
    [InlineData("SET NOCOUNT [ON; SELECT Id FROM trades", "")]
    [InlineData("SET NOCOUNT ON; SELECT 1; SELECT 2", "")]
    [InlineData("SET NOCOUNT ON; DELETE FROM trades", "")]
    [InlineData("SET LANGUAGE French", "SET LANGUAGE is not one this server takes")]
    [InlineData("SET 'a secret'", "SET … is not one this server takes")]
    [InlineData("USE master", "This server has one database, chalk")]
    [InlineData("USE [other]; SELECT Id FROM trades", "This server has one database, chalk")]
    public async Task What_cannot_be_kept_to_is_refused_by_name_and_changes_nothing(string sql, string says)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await SetAsync(connection, "SET ROWCOUNT 2");

        var refused = await Assert.ThrowsAsync<SqlException>(() => SetAsync(connection, sql));

        Assert.Equal(50_000, refused.Number);
        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1, 2], await IdsAsync(connection, "SELECT Id FROM trades ORDER BY Id"));
    }

    /// <summary>SQL Server puts a setting made within a call back when the call ends, so there it would limit nothing.</summary>
    [Fact]
    public async Task A_setting_within_a_call_is_refused()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SET ROWCOUNT 2", ("@unused", 1)));

        Assert.Contains("A setting is a statement of its own here", refused.Message, StringComparison.Ordinal);
        Assert.Equal(12, (await IdsAsync(connection, "SELECT Id FROM trades")).Count);
    }

    /// <summary>
    /// A setting that changes nothing has nothing to put back, so a call may make it. A client that prepares every
    /// statement names its database this way as it connects.
    /// </summary>
    [Theory]
    [InlineData("use chalk")]
    [InlineData("USE [chalk];")]
    [InlineData("SET ROWCOUNT 2")]
    [InlineData("SET IMPLICIT_TRANSACTIONS OFF")]
    public async Task A_setting_within_a_call_that_changes_nothing_is_answered(string sql)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await SetAsync(connection, "SET ROWCOUNT 2");

        await using (var command = new SqlCommand(sql, connection))
        {
            command.Parameters.AddWithValue("@unused", 1);
            Assert.Equal(-1, await command.ExecuteNonQueryAsync(Ct));
        }

        Assert.Equal([1, 2], await IdsAsync(connection, "SELECT Id FROM trades ORDER BY Id"));
    }

    /// <summary>A call that names another database is refused as a statement of its own is.</summary>
    [Fact]
    public async Task Another_database_within_a_call_is_refused()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "USE master", ("@unused", 1)));

        Assert.Contains("This server has one database, chalk", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A client may send its settings before a statement and in one text with it. They stay for the connection where
    /// the text is a batch, and for the call alone where it is one, as SQL Server has it.
    /// </summary>
    [Theory]
    [InlineData("SET NOCOUNT ON; SET ROWCOUNT 2; SELECT Id FROM trades ORDER BY Id")]
    [InlineData("set nocount on set rowcount 2 select Id from trades order by Id")]
    [InlineData("-- quietly\r\nSET NOCOUNT ON -- ; SELECT 1\r\n/* and\nfew */ SET ROWCOUNT 2 ;;\nWITH t AS (SELECT Id FROM trades) SELECT Id FROM t ORDER BY Id;")]
    [InlineData("USE [chalk] SET ROWCOUNT 2 SELECT Id FROM trades WHERE Note IS NULL OR Note <> 'a; SET ROWCOUNT 0' ORDER BY Id")]
    public async Task Settings_may_come_before_a_statement(string sql)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var batch = await host.OpenAsync();
        await using var call = await host.OpenAsync();

        Assert.Equal([1, 2], await IdsAsync(batch, sql));
        Assert.Equal([1, 2], await IdsAsync(batch, "SELECT Id FROM trades ORDER BY Id"));

        Assert.Equal([1, 2], await IdsAsync(call, sql, ("@unused", 1)));
        await using var prepared = new SqlCommand(sql, call);
        prepared.Parameters.Add("@unused", System.Data.SqlDbType.Int).Value = 1;
        await prepared.PrepareAsync(Ct);
        Assert.Equal([1, 2], (await TdsHost.QueryAsync(call, prepared)).Select(r => (int)r[0]!));
        Assert.Equal(12, (await IdsAsync(call, "SELECT Id FROM trades")).Count);
    }

    /// <summary>A statement after settings is told of its mistakes where they are in the client's text.</summary>
    [Fact]
    public async Task A_message_says_where_in_the_whole_text_something_is()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var refused = await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(connection, "SET NOCOUNT ON;\nSET ROWCOUNT 2; SELECT Nothing\nFROM trades"));

        Assert.Contains("line 2, column 24", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A client that asked not to be told how many rows there were is not, and still gets them.</summary>
    [Fact]
    public async Task A_count_is_left_out_where_a_client_wants_none()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        var counts = 0;
        await using var command = new SqlCommand("SELECT Id FROM trades", connection);
        command.StatementCompleted += (_, _) => counts++;

        Assert.Equal(12, (await TdsHost.QueryAsync(connection, command)).Count);
        Assert.Equal(1, counts);

        command.CommandText = "SET NOCOUNT ON; SELECT Id FROM trades";
        Assert.Equal(12, (await TdsHost.QueryAsync(connection, command)).Count);
        Assert.Equal(1, counts);

        await SetAsync(connection, "SET NOCOUNT OFF");
        command.CommandText = "SELECT Id FROM trades";
        Assert.Equal(12, (await TdsHost.QueryAsync(connection, command)).Count);
        Assert.Equal(2, counts);
    }

    /// <summary>A client may name the database it is in already, in any way a name is written.</summary>
    [Fact]
    public async Task The_database_may_be_the_one_it_is()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync(more: b => b.InitialCatalog = "o'brien  [x]");

        connection.ChangeDatabase("o'brien  [x]");
        await SetAsync(connection, "use [O'Brien  [x]]];");

        Assert.Equal([5], await IdsAsync(connection, "SELECT Id FROM trades WHERE Id = 5"));
        await Assert.ThrowsAsync<SqlException>(() => SetAsync(connection, "use [o'brien [x]]]"));
    }

    /// <summary>The schema told is the one a bare name is looked for in.</summary>
    [Fact]
    public async Task The_schema_is_the_one_a_name_without_one_belongs_to()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        Assert.Equal(["main"], Assert.Single(await TdsHost.QueryAsync(connection, "SELECT SCHEMA_NAME()")));
        Assert.NotEmpty(await TdsHost.QueryAsync(connection, "SELECT * FROM currencies"));
        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT * FROM venues"));
    }
}
