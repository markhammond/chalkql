using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;

namespace Chalk.Sources.Odbc;

/// <summary>What an ODBC source checks of its session as it is built.</summary>
internal static class OdbcSession
{
    /// <summary>
    /// Refuses a session whose zoned timestamps don't arrive in UTC. ODBC's timestamp has no zone, so one
    /// arrives in the session's, or in the machine's from DuckDB's driver, which doesn't look at the
    /// session's (measured with 1.5.5.0), and would be read as another instant. As text it has no zone
    /// either. Asked in January and July, since a zone may agree with UTC in one. A database that has no
    /// such type can't be asked, and isn't refused.
    /// </summary>
    public static DialectProfileDescriptor Check(DbConnection connection, DialectProfileDescriptor profile)
    {
        foreach (var month in new[] { "01", "07" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT CAST('2026-{month}-15 12:00:00+00:00' AS TIMESTAMP WITH TIME ZONE)";
            object? noon;
            try
            {
                noon = command.ExecuteScalar();
            }
            catch (DbException)
            {
                return profile;
            }

            if (noon is DateTime { Hour: not 12 } or DateTime { Minute: not 0 })
            {
                throw new CatalogValidationException(
                    ChalkErrorCodes.InvalidCapabilities,
                    "ODBC session",
                    "it isn't in UTC: noon UTC arrives as "
                    + ((DateTime)noon).ToString("HH:mm", CultureInfo.InvariantCulture)
                    + ". ODBC gives a zoned timestamp without its zone, so ChalkQL would read another "
                    + "instant. "
                    + (profile.Dialect.Equals("duckdb", StringComparison.OrdinalIgnoreCase)
                        ? "DuckDB's driver uses the machine's time zone, whatever the session's: run this "
                            + "process in UTC, with TZ=UTC in its environment."
                        : "Set the session's time zone to UTC, in the connection string where the driver "
                            + "takes it."));
            }
        }

        return profile;
    }
}
