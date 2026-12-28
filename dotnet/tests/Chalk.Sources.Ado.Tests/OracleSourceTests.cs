using System.Data;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources.Oracle;
using Oracle.ManagedDataAccess.Client;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// The Oracle source's own rules, without a server (design 93 §5): its discovery's types, the
/// session settings it refuses, the release it reads, and the parameters it binds. The Oracle legs of
/// the integration tests run the same against 18c, 21c and 26ai.
/// </summary>
public sealed class OracleSourceTests
{
    /// <summary>
    /// A NUMBER is held exactly: whole ones under 19 digits as the integer ODP.NET hands over, wider ones
    /// and fractions as a DECIMAL of their own precision and scale, and a floating one refused.
    /// </summary>
    [Theory]
    [InlineData(1, 0, TypeKind.I16, 0, 0)]
    [InlineData(4, 0, TypeKind.I16, 0, 0)]
    [InlineData(5, 0, TypeKind.I32, 0, 0)]
    [InlineData(9, 0, TypeKind.I32, 0, 0)]
    [InlineData(10, 0, TypeKind.I64, 0, 0)]
    [InlineData(18, 0, TypeKind.I64, 0, 0)]
    [InlineData(19, 0, TypeKind.Decimal, 19, 0)]
    [InlineData(38, 0, TypeKind.Decimal, 38, 0)]
    [InlineData(18, 6, TypeKind.Decimal, 18, 6)]
    [InlineData(2, 5, TypeKind.Decimal, 5, 5)]
    [InlineData(5, -2, TypeKind.Decimal, 7, 0)]
    public void A_number_is_held_exactly(int precision, int scale, TypeKind kind, int decimalPrecision, int decimalScale)
    {
        var (column, refusal) = OracleDiscovery.Column("N", "NUMBER", null, precision, scale, 0, nullable: true);

        Assert.Null(refusal);
        Assert.Equal(kind, column!.Type.Kind);
        if (kind == TypeKind.Decimal)
        {
            Assert.Equal(decimalPrecision, column.Type.Precision);
            Assert.Equal(decimalScale, column.Type.Scale);
        }
    }

    /// <summary><c>INTEGER</c> is a NUMBER with no precision and scale 0: whole, to 38 digits.</summary>
    [Fact]
    public void An_integer_declared_without_precision_is_a_decimal_of_38_digits()
    {
        var (column, _) = OracleDiscovery.Column("N", "NUMBER", null, null, 0, 0, nullable: false);

        Assert.Equal(ChalkType.Decimal(38, 0, nullable: false), column!.Type);
    }

    /// <summary>
    /// What ChalkQL has no exact type for is refused by name: a floating NUMBER, a FLOAT, LONG, CLOB, a
    /// time zone it hasn't measured, and an object type.
    /// </summary>
    [Theory]
    [InlineData("NUMBER", null, "Column 'C' is declared NUMBER, a decimal floating point with no precision")]
    [InlineData("FLOAT", null, "Column 'C' is declared FLOAT, a decimal floating point counted in bits")]
    [InlineData("LONG", null, "Column 'C' is declared LONG, which ChalkQL has no type for")]
    [InlineData("CLOB", null, "Column 'C' is declared CLOB, which ChalkQL has no type for")]
    [InlineData("TIMESTAMP(6) WITH TIME ZONE", null, "Column 'C' is declared TIMESTAMP(6) WITH TIME ZONE, which")]
    [InlineData("XMLTYPE", "SYS", "Column 'C' is declared XMLTYPE, an object type of SYS's")]
    public void A_column_with_no_exact_type_is_refused_by_name(string dataType, string? owner, string expected)
    {
        var (column, refusal) = OracleDiscovery.Column("C", dataType, owner, null, null, 0, nullable: true);

        Assert.Null(column);
        Assert.StartsWith(expected, refusal, StringComparison.Ordinal);
    }

    /// <summary>
    /// A DATE holds a time of day, so it is a TIMESTAMP(0) (decision f); a TIMESTAMP keeps its digits; a
    /// CHAR is marked padded to its length; an NVARCHAR2 is marked as UTF-16, so its order goes through
    /// TO_CHAR, unless it is longer than TO_CHAR can convert, when its strings stay in
    /// ChalkQL.
    /// </summary>
    [Fact]
    public void Dates_timestamps_and_national_strings_are_described_as_oracle_holds_them()
    {
        Assert.Equal(ChalkType.Timestamp(0, true), OracleDiscovery.Column("D", "DATE", null, null, null, 0, true).Descriptor!.Type);
        Assert.Equal(ChalkType.Timestamp(3, true), OracleDiscovery.Column("T", "TIMESTAMP(3)", null, null, 3, 0, true).Descriptor!.Type);
        Assert.Equal(ChalkType.Float64(false), OracleDiscovery.Column("F", "BINARY_DOUBLE", null, null, null, 0, false).Descriptor!.Type);
        Assert.Equal(ChalkType.Binary(true), OracleDiscovery.Column("R", "RAW", null, null, null, 0, true).Descriptor!.Type);

        var padded = OracleDiscovery.Column("C", "CHAR", null, null, null, 4, true).Descriptor!;
        Assert.True(padded.StringsDifferInSource);
        Assert.Equal(4, padded.PaddedLength);

        var national = OracleDiscovery.Column("N", "NVARCHAR2", null, null, null, 1333, true).Descriptor!;
        Assert.True(national.Utf16InSource);
        Assert.False(national.StringsDifferInSource);

        // 1,334 characters of three UTF-8 bytes each are past a VARCHAR2's 4,000: ORA-01401 in TO_CHAR.
        var longer = OracleDiscovery.Column("L", "NVARCHAR2", null, null, null, 1334, true).Descriptor!;
        Assert.False(longer.Utf16InSource);
        Assert.True(longer.StringsDifferInSource);

        var plain = OracleDiscovery.Column("V", "VARCHAR2", null, null, null, 20, true).Descriptor!;
        Assert.False(plain.StringsDifferInSource);
    }

    /// <summary>
    /// The session is checked against what the profile claims (decision h): BINARY order and AL32UTF8 for
    /// code-point order, BINARY comparison for code-point equality, and nothing for a profile claiming
    /// neither.
    /// </summary>
    [Fact]
    public void A_session_is_refused_only_for_what_the_profile_claims()
    {
        Assert.Empty(OracleServer.Problems(DialectProfiles.Oracle, "BINARY", "BINARY", "AL32UTF8"));

        // NLS_COMP doesn't matter once NLS_SORT is BINARY: Oracle compares by NLS_SORT under LINGUISTIC.
        Assert.Empty(OracleServer.Problems(DialectProfiles.Oracle, "BINARY", "LINGUISTIC", "AL32UTF8"));

        var german = OracleServer.Problems(DialectProfiles.Oracle, "GERMAN", "LINGUISTIC", "AL32UTF8");
        Assert.Contains(german, p => p.Contains("NLS_SORT is GERMAN", StringComparison.Ordinal));
        Assert.Contains(german, p => p.Contains("NLS_COMP is LINGUISTIC", StringComparison.Ordinal));

        var latin = Assert.Single(OracleServer.Problems(DialectProfiles.Oracle, "BINARY", "BINARY", "WE8MSWIN1252"));
        Assert.Contains("WE8MSWIN1252", latin, StringComparison.Ordinal);

        var claimsNothing = DialectProfiles.Oracle.With(stringCollation: StringCollation.Unspecified)
            .With(likeMatchesCodePoints: false).WithEqualityMatchesCodePoints(false);
        Assert.Empty(OracleServer.Problems(claimsNothing, "GERMAN", "LINGUISTIC", "WE8MSWIN1252"));
    }

    /// <summary>The release is the version's first number; one that doesn't begin with a number is refused.</summary>
    [Fact]
    public void The_release_is_read_from_the_server_version()
    {
        Assert.Equal(18, OracleServer.Major("18.4.0.0.0"));
        Assert.Equal(21, OracleServer.Major("21.3.0.0.0"));
        Assert.Equal(23, OracleServer.Major("23.26.4.0.0"));
        Assert.Throws<CatalogValidationException>(() => OracleServer.Major("unknown"));
    }

    /// <summary>
    /// A double is bound as BINARY_DOUBLE and a float as BINARY_FLOAT whatever the release, since ODP.NET
    /// would round them to 15 digits; a boolean as itself from 23ai and as 0 or 1 before.
    /// </summary>
    [Fact]
    public void Parameters_are_bound_as_oracle_keeps_them()
    {
        var server = new OracleServer();
        Assert.Equal(OracleDbType.BinaryDouble, Bound(server, 0.1 + 0.2, ChalkType.Float64(true)).OracleDbType);
        Assert.Equal(OracleDbType.BinaryFloat, Bound(server, 0.5f, ChalkType.Float32(true)).OracleDbType);
        Assert.Equal(true, Bound(server, true, ChalkType.Bool(true)).Value);
    }

    /// <summary>Before 23ai a boolean parameter is a NUMBER(1)'s 0 or 1, and NULL stays NULL.</summary>
    [Fact]
    public void Before_23_a_boolean_parameter_is_bound_as_0_or_1()
    {
        var server = new OracleServer();
        server.Profile(Server("21.3.0.0.0"), DialectProfiles.Oracle.With(stringCollation: StringCollation.Unspecified)
            .With(likeMatchesCodePoints: false).WithEqualityMatchesCodePoints(false));

        var truth = Bound(server, true, ChalkType.Bool(true));
        Assert.Equal(OracleDbType.Int16, truth.OracleDbType);
        Assert.Equal((short)1, truth.Value);
        Assert.Equal((short)0, Bound(server, false, ChalkType.Bool(true)).Value);
        Assert.Equal(DBNull.Value, Bound(server, DBNull.Value, ChalkType.Bool(true)).Value);
    }

    /// <summary>
    /// The profile follows the release: before 23ai no BOOLEAN, and the release the planner writes for;
    /// a release before 18c is refused.
    /// </summary>
    [Fact]
    public void The_profile_follows_the_release_and_refuses_one_before_18c()
    {
        var unclaimed = DialectProfiles.Oracle.With(stringCollation: StringCollation.Unspecified)
            .With(likeMatchesCodePoints: false).WithEqualityMatchesCodePoints(false);

        var old = new OracleServer().Profile(Server("18.4.0.0.0"), unclaimed);
        Assert.False(old.HasBoolean);
        Assert.Equal(18u, old.DatabaseMajorVersion);

        var current = new OracleServer().Profile(Server("23.26.4.0.0"), unclaimed);
        Assert.True(current.HasBoolean);
        Assert.Equal(23u, current.DatabaseMajorVersion);

        var refusal = Assert.Throws<CatalogValidationException>(
            () => new OracleServer().Profile(Server("12.2.0.1.0"), unclaimed));
        Assert.Contains("older than 18c", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>A length of time is bound as one, and a count of months as a number.</summary>
    [Fact]
    public void An_interval_is_bound_in_its_own_type()
    {
        var server = new OracleServer();

        Assert.Equal(OracleDbType.IntervalDS, Bound(server, TimeSpan.FromHours(-25), ChalkType.IntervalDay()).OracleDbType);
        Assert.Equal(OracleDbType.Int32, Bound(server, 13, ChalkType.IntervalYear()).OracleDbType);
    }

    /// <summary>The builder has Oracle's profile and capabilities and opens nothing until it is built.</summary>
    [Fact]
    public void The_builder_is_oracle_s_and_connects_only_at_build()
    {
        var opened = 0;
        var builder = OracleSources.Builder("ora", () =>
        {
            opened++;
            return new OracleConnection("Data Source=127.0.0.1:1/none");
        });

        Assert.NotNull(builder);
        Assert.Equal(0, opened);
    }

    private static OracleParameter Bound(OracleServer server, object value, ChalkType type)
    {
        var parameter = new OracleParameter { ParameterName = "1", Value = value, DbType = AdoTypeMapping.ToDbType(type) };
        server.Configure(parameter, type);
        return parameter;
    }

    /// <summary>
    /// A connection that answers only its version, and an empty session, for a profile that claims
    /// nothing of strings.
    /// </summary>
    private static System.Data.Common.DbConnection Server(string version) =>
        new FakeProvider { ServerVersion = version }.Connect();
}
