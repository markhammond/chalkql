using System.Data.Odbc;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources.Odbc;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// What an ODBC source sends: each parameter's type written into the SQL, and its value as ODBC carries
/// it whole. No driver is needed; <c>OdbcSourceTests</c> runs the same over PostgreSQL's and DuckDB's.
/// </summary>
public sealed class OdbcFetchTests
{
    public static TheoryData<string, object?, ChalkType, string, object?> Values() => new()
    {
        { "postgresql", new DateTime(2026, 1, 2, 3, 4, 5, 123, 456), ChalkType.Timestamp(6), "TIMESTAMP", "2026-01-02 03:04:05.123456" },
        { "postgresql", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(9)), ChalkType.TimestampTz(6), "TIMESTAMP WITH TIME ZONE", "2026-01-01 18:04:05.000000+00:00" },
        { "postgresql", new TimeOnly(3, 4, 5, 123, 456), ChalkType.Time(6), "TIME", "03:04:05.123456" },
        { "postgresql", new DateOnly(1, 1, 1), ChalkType.Date(), "DATE", "0001-01-01" },
        { "postgresql", true, ChalkType.Bool(), "BOOLEAN", "true" },
        { "postgresql", 7L, ChalkType.Int64(), "BIGINT", 7L },
        { "postgresql", (sbyte)-7, ChalkType.Int8(), "SMALLINT", (short)-7 },
        { "postgresql", 0.1, ChalkType.Float64(), "DOUBLE PRECISION", 0.1 },
        { "postgresql", 1.50m, ChalkType.Decimal(28, 10), "NUMERIC", "1.50" },
        { "postgresql", "x", ChalkType.String(), "TEXT", "x" },
        { "postgresql", null, ChalkType.Timestamp(6, true), "TIMESTAMP", null },
        { "duckdb", 0.1, ChalkType.Float64(), "DOUBLE", 0.1 },
        { "duckdb", -12.50m, ChalkType.Decimal(28, 10), "DECIMAL(4,2)", "-12.50" },
        { "duckdb", 0.001m, ChalkType.Decimal(28, 10), "DECIMAL(3,3)", "0.001" },
        { "duckdb", 0m, ChalkType.Decimal(28, 10), "DECIMAL(1,0)", "0" },
        { "duckdb", null, ChalkType.Decimal(28, 10, true), "DECIMAL(28,10)", null },
        { "duckdb", Guid.Empty, ChalkType.Uuid(), "UUID", "00000000-0000-0000-0000-000000000000" },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void A_parameter_is_cast_to_its_type_and_sent_whole(
        string dialect, object? value, ChalkType type, string cast, object? sent)
    {
        var (sql, values, _) = OdbcFetch.Typed("SELECT ?", [value], [type], dialect);

        Assert.Equal($"SELECT CAST(? AS {cast})", sql);
        Assert.Equal(sent, Assert.Single(values));
    }

    /// <summary>A question mark in a string or a quoted name is not a parameter.</summary>
    [Fact]
    public void Only_a_placeholder_is_cast()
    {
        var (sql, _, _) = OdbcFetch.Typed(
            """SELECT "a?", 'it''s ?' FROM t WHERE x = ? AND y IN (VALUES (?), (?))""",
            [1, 2L, 3L], [ChalkType.Int32(), ChalkType.Int64(), ChalkType.Int64()], "postgresql");

        Assert.Equal(
            """SELECT "a?", 'it''s ?' FROM t WHERE x = CAST(? AS INTEGER) AND y IN (VALUES (CAST(? AS BIGINT)), (CAST(? AS BIGINT)))""",
            sql);
    }

    /// <summary>Standard SQL has no name for text or bytes without a length, so another dialect's stay bare.</summary>
    [Fact]
    public void Text_and_bytes_stay_bare_in_a_dialect_that_is_not_measured()
    {
        var (sql, _, _) = OdbcFetch.Typed("SELECT ?, ?, ?", ["x", new byte[] { 1 }, 1L], [ChalkType.String(), ChalkType.Binary(), ChalkType.Int64()], "ansi");

        Assert.Equal("SELECT ?, ?, CAST(? AS BIGINT)", sql);
    }

    [Fact]
    public void A_builder_refuses_no_connection_or_profile()
    {
        Assert.Throws<ArgumentException>(() => OdbcSources.Builder("db", string.Empty, DialectProfiles.PostgreSql));
        Assert.Throws<ArgumentNullException>(() => OdbcSources.Builder("db", () => new OdbcConnection(), null!));
    }
}
