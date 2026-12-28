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

    /// <summary>The sample host's address, where a person signs in: the job sets it.</summary>
    public const string BaseUrlVariable = "CHALK_FLIGHTSQL_BASE_URL";

    /// <summary>The sample host's connection key database: the job sets it, for a key that has expired.</summary>
    public const string KeysDatabaseVariable = "CHALK_FLIGHTSQL_KEYS_DB";

    /// <summary>Set to <c>1</c> by the job when it records what the driver reports, rather than comparing it.</summary>
    public const string RecordVariable = "CHALK_FLIGHTSQL_RECORD";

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

    public static bool IsRecording => Environment.GetEnvironmentVariable(RecordVariable) == "1";

    public static string BaseUrl => Required(BaseUrlVariable, "the sample host's address");

    public static string KeysDatabase => Required(KeysDatabaseVariable, "the sample host's connection key database");

    /// <summary>The signed-in person's user name and key, from the job's connection string.</summary>
    public static (string UserName, string Key) Credentials
    {
        get
        {
            var parts = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = ConnectionString };
            return ((string)parts["UID"], (string)parts["PWD"]);
        }
    }

    /// <summary>The checkout the tests were built in: the folder holding both <c>corpus</c> and <c>dotnet</c>.</summary>
    public static string Repository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "corpus")) && Directory.Exists(Path.Combine(directory.FullName, "dotnet")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("the repository root is not above the test's build output");
    }

    private static string Required(string variable, string what)
    {
        _ = ConnectionString;
        var value = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(value), $"{variable} is not set: the flight-sql-windows job sets it to {what}.");
        return value!;
    }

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
