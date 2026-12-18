using Chalk.Catalog;
using Chalk.Ir;
using Microsoft.Data.Sqlite;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// F356: a declared <c>REAL</c> is whatever the database stores. SQLite stores every float as an 8-byte
/// double, so its <c>REAL</c> column is a DOUBLE to Chalk; PostgreSQL's, DuckDB's and SQL Server's
/// <c>REAL</c> is a 4-byte float, and stays one. Read as a float, a SQLite <c>REAL</c> holding 655.925
/// lost its digits: 655.9249877929688.
/// </summary>
public sealed class FloatWidthTests
{
    [Fact]
    public void Sqlite_stores_every_float_as_a_double_and_the_others_a_real_as_four_bytes()
    {
        Assert.True(DialectProfiles.Sqlite.FloatsAreDoubles);
        Assert.False(DialectProfiles.PostgreSql.FloatsAreDoubles);
        Assert.False(DialectProfiles.DuckDb.FloatsAreDoubles);
        Assert.False(DialectProfiles.Ansi.FloatsAreDoubles);
    }

    [Fact]
    public void A_declared_real_is_a_double_where_every_float_is_one()
    {
        foreach (var declared in new[] { "REAL", "FLOAT4" })
        {
            Assert.Equal(ChalkType.Float64(true), AdoTypeMapping.FromSqlType(declared, true, 0, 0, null, floatsAreDoubles: true));
            Assert.Equal(ChalkType.Float32(true), AdoTypeMapping.FromSqlType(declared, true, 0, 0, null, floatsAreDoubles: false));
        }

        Assert.Equal(ChalkType.Float64(false), AdoTypeMapping.FromSqlType("DOUBLE", false, 0, 0, null, floatsAreDoubles: true));
    }

    [Fact]
    public void Sqlite_discovers_a_real_column_as_a_double()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE prices (r REAL, f FLOAT, d DOUBLE, f4 FLOAT4)";
            create.ExecuteNonQuery();
        }

        var columns = AdoDiscovery.Tables(connection, "main", DialectProfiles.Sqlite)
            .Single(t => t.RemoteName.EndsWith("prices", StringComparison.Ordinal)).Descriptor.Columns;
        Assert.All(columns, c => Assert.Equal(TypeKind.Fp64, c.Type.Kind));
    }

    /// <summary>
    /// F357: a profile tuned with <c>With</c> keeps what it does not ask about, the dialect's own:
    /// SQLite's values typed per row, and its floats that are all doubles.
    /// </summary>
    [Fact]
    public void A_tuned_profile_keeps_the_dialects_own_typing()
    {
        var older = DialectProfiles.Sqlite.With(supportsNullOrderingClause: false);
        Assert.True(older.DynamicallyTyped);
        Assert.True(older.FloatsAreDoubles);
        Assert.True(DialectProfiles.Sqlite.With(likeMatchesCodePoints: false).FloatsAreDoubles);
    }
}
