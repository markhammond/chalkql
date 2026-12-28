using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Ir;
using Oracle.ManagedDataAccess.Client;

namespace Chalk.Sources.Oracle;

/// <summary>
/// What one Oracle source learns of its server as it is built (design 93 §4.2, decision h): the
/// version, which sets the profile's booleans and the SQL written for it, and the session's string
/// settings, which the profile's string claims rely on. Shared by the traits of one builder, so the
/// parameters it binds follow the version it read.
/// </summary>
internal sealed class OracleServer
{
    /// <summary>The oldest release the package supports, at the owner's direction (decision g).</summary>
    public const int OldestMajor = 18;

    /// <summary>The release that brought SQL <c>BOOLEAN</c>.</summary>
    public const int BooleanMajor = 23;

    // Until the build reads the server, as the profile says: 23ai and later.
    private volatile bool _hasBoolean = true;

    /// <summary>The profile for this server, or a refusal naming what it can't serve.</summary>
    public DialectProfileDescriptor Profile(DbConnection connection, DialectProfileDescriptor profile)
    {
        var major = Major(connection.ServerVersion);
        if (major < OldestMajor)
        {
            throw new CatalogValidationException(
                ChalkErrorCodes.InvalidCapabilities,
                "Oracle server",
                $"version {connection.ServerVersion} is older than 18c, the oldest ChalkQL's Oracle source "
                + "supports.");
        }

        CheckSession(connection, profile);
        var hasBoolean = major >= BooleanMajor;
        _hasBoolean = hasBoolean;
        return profile.With(hasBoolean: hasBoolean).WithDatabaseMajorVersion((uint)major);
    }

    /// <summary>
    /// ODP.NET's own type, where the <see cref="System.Data.DbType"/> ChalkQL set would not keep the
    /// value: a <c>double</c> as <c>BINARY_DOUBLE</c> and a <c>float</c> as <c>BINARY_FLOAT</c>,
    /// since ODP.NET would round them to a NUMBER of 15 digits, a <c>TimeSpan</c> as <c>INTERVAL DAY TO
    /// SECOND</c>, which it does not bind without being told, and before 23ai a boolean as 0 or 1,
    /// a <c>NUMBER(1)</c>'s values, since the server has no <c>BOOLEAN</c> to bind.
    /// </summary>
    public void Configure(DbParameter parameter, ChalkType type)
    {
        if (parameter is not OracleParameter oracle)
        {
            return;
        }

        switch (type.Kind)
        {
            case TypeKind.Fp64:
                oracle.OracleDbType = OracleDbType.BinaryDouble;
                break;
            case TypeKind.Fp32:
                oracle.OracleDbType = OracleDbType.BinaryFloat;
                break;
            case TypeKind.IntervalDay:
                oracle.OracleDbType = OracleDbType.IntervalDS;
                break;
            case TypeKind.Bool when !_hasBoolean:
                oracle.OracleDbType = OracleDbType.Int16;
                oracle.Value = oracle.Value switch
                {
                    bool truth => truth ? (short)1 : (short)0,
                    _ => DBNull.Value,
                };
                break;
        }
    }

    /// <summary>The major release in ODP.NET's <c>ServerVersion</c>, such as 21 in <c>21.3.0.0.0</c>.</summary>
    internal static int Major(string serverVersion)
    {
        var first = serverVersion.Split('.', 2)[0];
        return int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            ? major
            : throw new CatalogValidationException(
                ChalkErrorCodes.InvalidCapabilities,
                "Oracle server",
                $"its version '{serverVersion}' doesn't begin with a release number.");
    }

    /// <summary>
    /// Refuses a session whose string settings contradict the profile (decision h). Code-point order
    /// needs <c>NLS_SORT</c> BINARY and the AL32UTF8 character set, whose bytes sort as code points
    /// do; code-point equality and <c>LIKE</c> need <c>NLS_SORT</c> or <c>NLS_COMP</c> BINARY. ODP.NET
    /// sets BINARY whatever the client's culture, as measured; a logon trigger can still change it.
    /// </summary>
    internal static void CheckSession(DbConnection connection, DialectProfileDescriptor profile)
    {
        var settings = Settings(connection);
        var sort = settings.GetValueOrDefault("NLS_SORT", "");
        var comp = settings.GetValueOrDefault("NLS_COMP", "");
        var charset = settings.GetValueOrDefault("NLS_CHARACTERSET", "");
        var problems = Problems(profile, sort, comp, charset);
        if (problems.Count > 0)
        {
            throw new CatalogValidationException(
                ChalkErrorCodes.InvalidCapabilities,
                "Oracle session",
                string.Join(" ", problems)
                + " Set the session's NLS_SORT to BINARY (a logon trigger can), or give the source a "
                + "profile that doesn't claim it: StringCollation.Unspecified keeps string order in "
                + "ChalkQL, and EqualityMatchesCodePoints and LikeMatchesCodePoints false keep "
                + "comparisons there.");
        }
    }

    /// <summary>What the session contradicts in the profile, each as a sentence; empty when nothing.</summary>
    internal static List<string> Problems(
        DialectProfileDescriptor profile, string sort, string comp, string charset)
    {
        var problems = new List<string>();
        var binarySort = sort.Equals("BINARY", StringComparison.OrdinalIgnoreCase);
        var binaryComp = binarySort || comp.Equals("BINARY", StringComparison.OrdinalIgnoreCase);
        if (profile.StringCollation == StringCollation.Binary)
        {
            if (!binarySort)
            {
                problems.Add($"The profile claims code-point order for strings, and NLS_SORT is {sort}.");
            }

            if (!charset.Equals("AL32UTF8", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(
                    $"The profile claims code-point order for strings, and the database character set is "
                    + $"{charset}, whose bytes don't sort as code points do.");
            }
        }

        if ((profile.EqualityMatchesCodePoints || profile.LikeMatchesCodePoints) && !binaryComp)
        {
            problems.Add(
                $"The profile claims code-point equality for strings, and NLS_COMP is {comp} with "
                + $"NLS_SORT {sort}.");
        }

        return problems;
    }

    private static Dictionary<string, string> Settings(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT parameter, value FROM nls_session_parameters WHERE parameter IN ('NLS_SORT', 'NLS_COMP') "
            + "UNION ALL SELECT parameter, value FROM nls_database_parameters WHERE parameter = 'NLS_CHARACTERSET'";
        using var reader = command.ExecuteReader();
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            settings[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
        }

        return settings;
    }
}
