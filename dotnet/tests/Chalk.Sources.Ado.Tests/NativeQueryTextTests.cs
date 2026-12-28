using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// What is refused of a native query's text before any database is asked, for each way a driver marks a
/// value: a marker in the text would take a value ChalkQL sends for something else.
/// </summary>
public sealed class NativeQueryTextTests
{
    private static readonly ColumnDescriptor[] Columns = [new() { Name = "id", Type = ChalkType.Int32() }];

    [Theory]
    [InlineData("duckdb", "SELECT 1 AS id WHERE 1 = $1", "holds '$1'")]
    [InlineData("duckdb", "SELECT 1 AS id WHERE 1 = $p12", "holds '$p12'")]
    [InlineData("sqlite", "SELECT 1 AS id WHERE 1 = $p0", "holds '$p0'")]
    [InlineData("postgresql", "SELECT 1 AS id WHERE 1 = @p0", "holds '@p0'")]
    [InlineData("postgresql", "SELECT 1 AS id WHERE 1 = $2", "holds '$2'")]
    [InlineData("oracle", "SELECT 1 AS id FROM DUAL WHERE 1 = :1", "holds ':1'")]
    [InlineData("ansi", "SELECT 1 AS id WHERE 1 = ?", "holds a '?'")]
    [InlineData("oracle", "SELECT 1 AS id FROM DUAL WHERE 1 = ?", "holds a '?'")]
    [InlineData("ansi", "SELECT 'a\\'b' AS id", "Write a quote inside quoted text twice")]
    [InlineData("ansi", "SELECT 1 AS id # isn't it", "begin a comment with --")]
    [InlineData("ansi", "SELECT 1 AS id /* and", "leaves a quote or a comment open")]
    [InlineData("ansi", "SELECT 1 AS id) x; DELETE FROM t; SELECT * FROM (SELECT 1", "closes a bracket")]
    public void Text_that_would_take_a_value_or_the_rest_of_the_statement_is_refused(string dialect, string sql, string because)
    {
        var refused = Assert.Throws<CatalogValidationException>(() => Build(dialect, sql));
        Assert.Equal(ChalkErrorCodes.InvalidNativeQuery, refused.Code);
        Assert.Contains("native query 'q'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(because, refused.Message, StringComparison.Ordinal);
    }

    /// <summary>Quoted, in a comment, part of a name or another dialect's: none of these is a marker here.</summary>
    [Theory]
    [InlineData("postgresql", "SELECT '$1 @p0 ? :1)' AS id -- $1 @p0 ? isn't it)")]
    [InlineData("postgresql", "SELECT a$1, pay@p0 FROM t /* ? */")]
    [InlineData("postgresql", "SELECT (ARRAY[1, 2])[1:2] AS id, 1::int AS n")]
    [InlineData("duckdb", "SELECT x::INTEGER AS id, l[1:2] FROM t WHERE m = '@p0'")]
    [InlineData("oracle", "SELECT TO_DATE('10:30', 'HH24:MI') AS id FROM DUAL")]
    [InlineData("ansi", "SELECT @total AS id")]
    [InlineData("ansi", "SELECT (1 + (2)) AS id, ')' AS s")]
    public void Text_that_only_looks_like_a_marker_is_taken_as_written(string dialect, string sql) =>
        Assert.Equal(sql, Assert.Single(Build(dialect, sql).DescribeSchema().Tables).NativeQuery);

    /// <summary>The space around it and a closing semicolon go. The dialect can be named after the query.</summary>
    [Fact]
    public void A_closing_semicolon_is_left_out()
    {
        Assert.Equal("SELECT ';' AS id", Assert.Single(Build("ansi", "\n  SELECT ';' AS id ; \n").DescribeSchema().Tables).NativeQuery);

        var later = new AdoSourceBuilder("s", new FakeProvider().Connect, "main")
            .AddNativeQuery("q", "SELECT 1 AS id WHERE 1 = $1", Columns)
            .Dialect(DialectProfiles.DuckDb);
        Assert.Contains("holds '$1'", Assert.Throws<CatalogValidationException>(later.Build).Message, StringComparison.Ordinal);
    }

    /// <summary>The handle, the keys and the row count are a table's, and no name at the source is claimed.</summary>
    [Fact]
    public void It_is_declared_as_a_table_is()
    {
        var source = new AdoSourceBuilder("s", new FakeProvider().Connect, "main")
            .AddNativeQuery("q", "SELECT 1 AS id", Columns, out var table, t => t.UniqueKey("id").RowCount(7).Public())
            .Build();
        var declared = Assert.Single(source.DescribeSchema().Tables);
        Assert.Equal("q", table.Name);
        Assert.Null(declared.RemoteName);
        Assert.Equal(7, declared.RowCount);
        Assert.True(declared.IsPublic);
        Assert.Equal([0], Assert.Single(declared.UniqueKeys).Columns);
        Assert.Throws<ArgumentException>(() => new AdoSourceBuilder("s", new FakeProvider().Connect, "main").AddNativeQuery("q", "SELECT 1", []));
    }

    private static AdoSource Build(string dialect, string sql) =>
        new AdoSourceBuilder("s", new FakeProvider().Connect, "main")
            .Dialect(dialect switch
            {
                "duckdb" => DialectProfiles.DuckDb,
                "sqlite" => DialectProfiles.Sqlite,
                "postgresql" => DialectProfiles.PostgreSql,
                "oracle" => DialectProfiles.Oracle,
                _ => DialectProfiles.Ansi,
            })
            .AddNativeQuery("q", sql, Columns)
            .Build();
}
