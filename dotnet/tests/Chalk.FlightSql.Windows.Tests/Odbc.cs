using System.Data;
using System.Data.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>Where the Windows job's ODBC tests connect, and why they are skipped anywhere else.</summary>
internal static class Odbc
{
    /// <summary>The connection string the job sets: its DSN, the signed-in person's user name and connection key.</summary>
    public const string ConnectionVariable = "CHALK_FLIGHTSQL_ODBC";

    /// <summary>The DSN alone, without credentials, for the refusals.</summary>
    public const string DsnVariable = "CHALK_FLIGHTSQL_DSN";

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string ConnectionString
    {
        get
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Apache's Flight SQL ODBC driver is tested on Windows, in the flight-sql-windows job.");
            var connection = Environment.GetEnvironmentVariable(ConnectionVariable);
            Assert.SkipWhen(string.IsNullOrEmpty(connection), $"{ConnectionVariable} is not set: the flight-sql-windows job sets it once the sample host runs and a person has signed in.");
            return connection!;
        }
    }

    public static string Dsn => Environment.GetEnvironmentVariable(DsnVariable) ?? "ChalkQL";

    public static OdbcConnection Open(string? connectionString = null)
    {
        var connection = new OdbcConnection(connectionString ?? ConnectionString);
        connection.Open();
        return connection;
    }

    public static List<object?[]> Rows(OdbcConnection connection, string sql, int timeoutSeconds = 30)
    {
        using var command = new OdbcCommand(sql, connection) { CommandTimeout = timeoutSeconds };
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            reader.GetValues(row!);
            rows.Add([.. row.Select(v => v is DBNull ? null : v)]);
        }

        return rows;
    }

    public static DataTable Schema(OdbcConnection connection, string collection) => connection.GetSchema(collection);
}
