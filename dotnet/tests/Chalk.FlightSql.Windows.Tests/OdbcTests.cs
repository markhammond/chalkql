using System.Data.Odbc;
using static Chalk.FlightSql.Windows.Tests.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>
/// The endpoint through Apache's Flight SQL ODBC driver (design 92 §7.3), as Excel's ODBC connector reaches
/// it: the handshake with a connection key, the catalog calls, the type and capability answers, every type,
/// and the refusals as the driver reports them. Each records what it saw, for the ADR and the checklist.
/// </summary>
public sealed class OdbcTests
{
    [Fact]
    public void A_connection_key_connects_and_a_statement_reads()
    {
        using var connection = Open();

        var rows = Rows(connection, "SELECT COUNT(*) FROM trades");

        Assert.Equal(100L, Convert.ToInt64(rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The policy holds through the driver: the person reads their own desk's trades.</summary>
    [Fact]
    public void A_person_reads_their_own_desk()
    {
        using var connection = Open();

        var desks = Rows(connection, "SELECT DISTINCT Desk FROM trades").Select(r => Convert.ToInt32(r[0], System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal([1], desks);
    }

    /// <summary>SQLTables, through GetTables: schemas and tables, no catalogs.</summary>
    [Fact]
    public void The_driver_lists_the_tables()
    {
        using var connection = Open();

        var tables = Schema(connection, "Tables");
        var names = tables.Rows.Cast<System.Data.DataRow>().Select(r => $"{r["TABLE_SCHEM"]}.{r["TABLE_NAME"]}").ToList();

        Assert.Contains(names, n => n.EndsWith(".trades", StringComparison.Ordinal));
        Assert.Contains(names, n => n.EndsWith(".currencies", StringComparison.Ordinal));
        Assert.All(tables.Rows.Cast<System.Data.DataRow>(), r => Assert.True(r["TABLE_CAT"] is DBNull || (string)r["TABLE_CAT"] == ""));
    }

    /// <summary>SQLColumns, through GetTables with schemas: every column with its type name (the driver reads it unchecked).</summary>
    [Fact]
    public void The_driver_lists_the_columns_with_their_types()
    {
        using var connection = Open();

        var columns = Schema(connection, "Columns").Rows.Cast<System.Data.DataRow>()
            .Where(r => (string)r["TABLE_NAME"] == "trades")
            .ToDictionary(r => (string)r["COLUMN_NAME"], r => (string)r["TYPE_NAME"]);

        Assert.Equal("INTEGER", columns["Id"]);
        Assert.Equal("VARCHAR", columns["Symbol"]);
        Assert.Equal("DECIMAL", columns["Price"]);
        Assert.Equal("DATE", columns["Day"]);
    }

    /// <summary>SQLGetTypeInfo, through GetXdbcTypeInfo: the names ChalkQL's CAST accepts.</summary>
    [Fact]
    public void The_driver_lists_the_types()
    {
        using var connection = Open();

        var types = Schema(connection, "DataTypes").Rows.Cast<System.Data.DataRow>().Select(r => (string)r["TypeName"]).ToList();

        Assert.Contains("INTEGER", types);
        Assert.Contains("DECIMAL", types);
        Assert.Contains("TIMESTAMP", types);
    }

    /// <summary>SQLGetInfo, answered from GetSqlInfo: the server's name, and its identifier quote.</summary>
    [Fact]
    public void The_driver_answers_from_SqlInfo()
    {
        using var connection = Open();

        Assert.Equal("ChalkQL", Info(connection, "DataSourceProductName"));
    }

    [Fact]
    public void Every_type_reads()
    {
        using var connection = Open();

        // Trade 2 is on desk 1, Alice's. Trade 1 is on desk 2, which the policy does not show her.
        var row = Rows(connection, "SELECT Id, Symbol, Qty, Price, Day FROM trades WHERE Id = 2").Single();

        Assert.Equal(2, Convert.ToInt32(row[0], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("GBP", row[1]);
        Assert.Equal(200L, Convert.ToInt64(row[2], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1.5357m, Convert.ToDecimal(row[3], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(new DateTime(2026, 12, 3), Convert.ToDateTime(row[4], System.Globalization.CultureInfo.InvariantCulture).Date);
    }

    /// <summary>A wrong key is refused as an authentication failure, without the key in the message.</summary>
    [Fact]
    public void A_wrong_key_is_refused_without_repeating_it()
    {
        _ = ConnectionString;
        const string wrong = "cqk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        var refused = Assert.Throws<OdbcException>(() => Open($"DSN={Dsn};UID=alice@example.com;PWD={wrong}"));

        Assert.DoesNotContain(wrong, refused.Message, StringComparison.Ordinal);
        Assert.Contains("not accepted", refused.Message, StringComparison.Ordinal);
        Record("wrong key", refused);
    }

    /// <summary>The driver's token property is refused. What the driver prints back is recorded: it repeats a refused token.</summary>
    [Fact]
    public void The_token_property_is_refused()
    {
        _ = ConnectionString;
        const string key = "cqk_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

        var refused = Assert.Throws<OdbcException>(() => Open($"DSN={Dsn};token={key}"));

        Assert.Contains("only as the password", refused.Message, StringComparison.Ordinal);
        Record("token property", refused);
    }

    /// <summary>A query timeout reaches the server as the call's deadline.</summary>
    [Fact]
    public void A_query_timeout_stops_a_long_statement()
    {
        using var connection = Open();

        var refused = Assert.ThrowsAny<OdbcException>(() => Rows(
            connection,
            "SELECT COUNT(*) FROM trades a CROSS JOIN trades b CROSS JOIN trades c CROSS JOIN trades d",
            timeoutSeconds: 1));

        Record("query timeout", refused);
    }

    private static string? Info(OdbcConnection connection, string name) =>
        connection.GetSchema("DataSourceInformation").Rows[0][name] as string;

    /// <summary>What the driver said, written to the job's log, for the ADR and the Excel checklist.</summary>
    private static void Record(string what, OdbcException refused) =>
        TestContext.Current.SendDiagnosticMessage(
            $"{what}: {string.Join(" | ", refused.Errors.Cast<OdbcError>().Select(e => $"{e.SQLState} {e.Message}"))}");
}
