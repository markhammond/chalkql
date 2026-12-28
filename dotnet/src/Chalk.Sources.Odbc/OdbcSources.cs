using System.Data.Common;
using System.Data.Odbc;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources.Ado;

namespace Chalk.Sources.Odbc;

/// <summary>
/// A source behind an ODBC driver: the in-box ADO.NET source over Microsoft's <c>System.Data.Odbc</c>,
/// with what that provider drops or leaves unsaid put right.
/// </summary>
/// <remarks>
/// <para>
/// ODBC's own types lose part of some values, and Microsoft's provider says nothing when they do: a
/// timestamp parameter keeps milliseconds and a time of day whole seconds. Here every parameter's type
/// is written into the SQL, <c>CAST(? AS TIMESTAMP)</c>, and a value ODBC can't carry whole is sent as
/// text, so the database reads it as that type. A TIME column is read as text for the same reason.
/// </para>
/// <para>
/// Measured with PostgreSQL's and DuckDB's drivers. Another dialect's parameters are cast to standard
/// SQL's type names, and a database that has no such type refuses the statement.
/// </para>
/// <para>
/// Prefer a database's own ADO.NET provider where it has one: it is faster and needs none of this.
/// </para>
/// </remarks>
public static class OdbcSources
{
    /// <summary>
    /// A builder for the source <paramref name="connectionString"/> names. Call <c>DiscoverTables()</c> or
    /// <c>AddTable(...)</c> on it, then <c>Build()</c>.
    /// </summary>
    /// <param name="sourceId">Identifies this source in the catalog and in every table reference.</param>
    /// <param name="connectionString">
    /// An ODBC connection string, passed to every connection the source opens. It must leave the session
    /// in UTC, which <c>Build()</c> checks: ODBC gives a zoned timestamp in the session's zone and doesn't
    /// say which. DuckDB's driver uses the machine's zone instead, so start the process with <c>TZ=UTC</c>.
    /// </param>
    /// <param name="profile">The database's dialect, such as <see cref="DialectProfiles.PostgreSql"/>.</param>
    /// <param name="schemaName">The SQL schema ChalkQL addresses these tables in.</param>
    public static AdoSourceBuilder Builder(
        string sourceId, string connectionString, DialectProfileDescriptor profile, string schemaName = "main")
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        return Builder(sourceId, () => new OdbcConnection(connectionString), profile, schemaName);
    }

    /// <summary>
    /// The same over a connection factory, for a host that configures its own connections. ChalkQL opens
    /// and disposes what it returns.
    /// </summary>
    public static AdoSourceBuilder Builder(
        string sourceId, Func<OdbcConnection> connect, DialectProfileDescriptor profile, string schemaName = "main")
    {
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(profile);
        var odbc = profile.With(parameterPlaceholder: ParameterPlaceholder.Question);
        return new AdoSourceBuilder(sourceId, () => connect(), schemaName)
            .Dialect(odbc)
            .Capabilities(AdoCapabilities.For(odbc))
            .Fetch(OdbcFetch.Instance)
            .Provider(new AdoProviderTraits
            {
                Text = TextStrategy.String,
                SqlState = State,
                IsTimeout = failure => State(failure) == "HYT00",
                ProfileForServer = OdbcSession.Check,
            });
    }

    /// <summary>The first of the driver's SQLSTATEs: the provider leaves <see cref="DbException.SqlState"/> null.</summary>
    internal static string? State(DbException failure) =>
        failure is OdbcException { Errors.Count: > 0 } odbc ? odbc.Errors[0].SQLState : null;
}
