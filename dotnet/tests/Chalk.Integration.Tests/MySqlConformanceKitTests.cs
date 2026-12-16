using System.Text;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.Sources.Conformance;
using Chalk.TestKit;
using MySqlConnector;

namespace Chalk.Integration.Tests;

/// <summary>
/// The conformance kit against MySQL 8.4 and 9.7, one table per character set and collation, under
/// three claims a host might make about its strings.
/// </summary>
/// <remarks>
/// <para>
/// ChalkQL ships no MySQL preset, so the profile here is the one a host would write by hand over
/// Calcite's stock MySQL dialect: backticks, NULLs first ascending with no <c>NULLS FIRST</c>
/// clause, <c>@p</c> parameters, DECIMAL(65), microseconds. What it says about strings is the
/// question, so each table is asked under three claims: <c>Binary</c> (a preset copied from
/// elsewhere), <c>Locale</c> with design 88's equality and LIKE claims (PostgreSQL's), and
/// <c>Locale</c> alone (nothing claimed).
/// </para>
/// <para>
/// The driver is MySqlConnector, which talks utf8mb4 on every connection whatever the tables
/// hold, so "without utf8mb4" here means the tables' own character set: <c>latin1</c> and
/// <c>utf8mb3</c>.
/// </para>
/// <para>
/// The reports are written under <c>corpus/conformance/mysql/</c>, one per server line and
/// collation.
/// </para>
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class MySqlConformanceKitTests(SharedMySql mysql)
{
    /// <summary>The collations each line is asked about, the server's default first.</summary>
    public static IReadOnlyList<string> Collations { get; } =
    [
        "utf8mb4_0900_ai_ci",
        "utf8mb4_0900_as_cs",
        "utf8mb4_0900_bin",
        "utf8mb4_bin",
        "latin1_swedish_ci",
        "utf8mb3_general_ci",
    ];

    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var line in MySqlFixture.Lines)
        {
            foreach (var collation in Collations)
            {
                cases.Add(line, collation);
            }
        }

        return cases;
    }

    /// <summary>The claims a host might make about this table's strings.</summary>
    private static readonly (string Name, Func<DialectProfileDescriptor> Profile)[] Claims =
    [
        ("Binary", () => Profile(StringCollation.Binary, equality: false, like: false)),
        ("Locale with equality and LIKE", () => Profile(StringCollation.Locale, equality: true, like: true)),
        ("Locale", () => Profile(StringCollation.Locale, equality: false, like: false)),
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_kit_runs_against_mysql(string line, string collation)
    {
        var server = mysql.Fixture(line);
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);

        var ct = TestContext.Current.CancellationToken;
        var characterSet = collation[..collation.IndexOf('_', StringComparison.Ordinal)];
        var database = "chalk_kit_" + collation;
        var connectionString = server.CreateDatabase(database, characterSet, collation);
        var session = await SessionAsync(connectionString, ct);

        var text = new StringBuilder()
            .Append("server: ").Append(server.ServerVersion).Append('\n')
            .Append("table: CHARACTER SET ").Append(characterSet).Append(" COLLATE ").Append(collation).Append('\n')
            .Append("connection: ").Append(session).Append('\n');

        foreach (var (claim, profile) in Claims)
        {
            var source = Build(connectionString, database, profile());
            var report = await SourceConformance.RunAsync(
                source, Seeding(connectionString, characterSet, collation, $"{server.ServerVersion}, {collation}"), ct);
            text.Append("\n=== claim: ").Append(claim).Append(" ===\n").Append(report).Append('\n');
        }

        var directory = new DirectoryInfo(Path.Combine(RepoLayout.Corpus.FullName, "conformance", "mysql"));
        directory.Create();
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, $"{line}-{collation}.txt"), text.ToString(), ct);
    }

    /// <summary>The profile a host would write for MySQL, with the string claim varied.</summary>
    internal static DialectProfileDescriptor Profile(StringCollation collation, bool equality, bool like) => new()
    {
        Dialect = "mysql",
        Quoting = IdentifierQuoting.BackTick,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.Unchanged,
        CaseSensitiveIdentifiers = false,
        MaxNumericPrecision = 65,
        MaxTimestampPrecision = 6,
        HasBoolean = false,
        DefaultNullCollation = NullCollation.Low,
        SupportsNullOrderingClause = false,
        StringCollation = collation,
        EqualityMatchesCodePoints = equality,
        LikeMatchesCodePoints = like,
        ParameterPlaceholder = ParameterPlaceholder.NamedAt,
    };

    private static AdoSource Build(string connectionString, string database, DialectProfileDescriptor profile)
    {
        var builder = new AdoSourceBuilder("kit", MySqlConnectorFactory.Instance, connectionString, database)
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile));
        builder.AddTable(ConformanceDataset.DefaultTable, ConformanceDataset.Columns, configure: t => t.UniqueKey("id"));
        return builder.Build();
    }

    /// <summary>
    /// The seed a host would write: the kit's rows, in a table whose types MySQL takes — a
    /// <c>VARCHAR</c> needs a length there, and <c>DATETIME(6)</c> is the zone-less timestamp.
    /// </summary>
    private static ConformanceOptions Seeding(
        string connectionString, string characterSet, string collation, string server) => new()
    {
        Server = server,
        Seed = async (seed, ct) =>
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await ExecuteAsync(connection, $"DROP TABLE IF EXISTS `{seed.Table}`", ct);
            await ExecuteAsync(
                connection,
                $"CREATE TABLE `{seed.Table}` (`id` BIGINT NOT NULL, `text_value` VARCHAR(64) NULL, "
                + "`text_other` VARCHAR(64) NULL, `int_value` BIGINT NULL, `decimal_value` DECIMAL(18,6) NULL, "
                + "`ts_value` DATETIME(6) NULL, `date_value` DATE NULL) "
                + $"CHARACTER SET {characterSet} COLLATE {collation}",
                ct);
            foreach (var insert in seed.Inserts)
            {
                await ExecuteAsync(connection, insert, ct);
            }
        },
    };

    private static async Task<string> SessionAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT CONCAT(@@character_set_connection, ' / ', @@collation_connection, ', sql_mode ', @@sql_mode)";
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
