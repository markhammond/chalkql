using System.Data.Common;
using Chalk.Catalog;
using Chalk.Sources.Ado;
using Oracle.ManagedDataAccess.Client;

namespace Chalk.Sources.Oracle;

/// <summary>
/// An Oracle source, 18c and later (design 93): the in-box ADO.NET source with Oracle's profile and
/// capabilities, and with what ODP.NET needs said for it declared as its traits.
/// </summary>
/// <remarks>
/// <para>
/// The builder this returns is an <see cref="AdoSourceBuilder"/>: a host adds tables, discovers them
/// and sets options on it as on any other, then calls <c>Build()</c>. At build it opens one
/// connection to read the server's version, which sets the profile's booleans and the SQL written
/// for it, and to check the session's string settings, which the profile's string claims rely on.
/// </para>
/// <para>
/// Declared for ODP.NET: a <c>double</c> parameter is bound as <c>BINARY_DOUBLE</c> and a
/// <c>float</c> as <c>BINARY_FLOAT</c>, since ODP.NET would round them to a NUMBER of 15 digits; a
/// boolean before 23ai as 0 or 1; a whole decimal read as the integer ChalkQL declares, since ODP.NET
/// reads a computed integer as a <c>decimal</c>; ORA-01013 and ORA-02393 as time limits; and
/// discovery from <c>ALL_TAB_COLUMNS</c>.
/// </para>
/// </remarks>
public static class OracleSources
{
    /// <summary>
    /// A builder for an Oracle source at <paramref name="connectionString"/>. Call
    /// <c>DiscoverTables("OWNER")</c> or <c>AddTable(...)</c> on it, then <c>Build()</c>.
    /// </summary>
    /// <param name="sourceId">Identifies this source in the catalog and in every table reference.</param>
    /// <param name="connectionString">An ODP.NET connection string, passed to every connection the source opens.</param>
    /// <param name="schemaName">The SQL schema ChalkQL addresses these tables in.</param>
    public static AdoSourceBuilder Builder(
        string sourceId, string connectionString, string schemaName = "main")
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        return Builder(sourceId, () => new OracleConnection(connectionString), schemaName);
    }

    /// <summary>
    /// The same over a connection factory, for a host that configures its own connections.
    /// ChalkQL opens and disposes what it returns; pooling is ODP.NET's.
    /// </summary>
    public static AdoSourceBuilder Builder(
        string sourceId, Func<OracleConnection> connect, string schemaName = "main")
    {
        ArgumentNullException.ThrowIfNull(connect);
        var server = new OracleServer();
        return new AdoSourceBuilder(sourceId, () => connect(), schemaName)
            .Dialect(DialectProfiles.Oracle)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Oracle))
            .Provider(new AdoProviderTraits
            {
                WholeDecimalsAsIntegers = true,
                IsTimeout = IsTimeout,
                ConfigureParameter = server.Configure,
                ProfileForServer = server.Profile,
                Discover = OracleDiscovery.Tables,
            });
    }

    /// <summary>
    /// ORA-01013, a call cancelled (ODP.NET's own command timeout raises it), and ORA-02393, a
    /// profile's <c>CPU_PER_CALL</c>: both measured on 26ai.
    /// </summary>
    internal static bool IsTimeout(DbException failure) =>
        failure is OracleException { Number: 1013 or 2393 };
}
