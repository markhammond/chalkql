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
        Assert.Equal([sql], Query(Build(dialect, sql)).Text);

    /// <summary>The space around it and a closing semicolon go. The dialect can be named after the query.</summary>
    [Fact]
    public void A_closing_semicolon_is_left_out()
    {
        Assert.Equal(["SELECT ';' AS id"], Query(Build("ansi", "\n  SELECT ';' AS id ; \n")).Text);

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

    /// <summary>
    /// The text is cut at each value it declares, and nowhere else: not in quotes or comments, not at a
    /// name that only begins as one, and not at the database's own variables.
    /// </summary>
    [Fact]
    public void Text_is_cut_where_each_value_goes()
    {
        var query = Query(Build(
            "postgresql",
            "SELECT '@day' AS id, @days, @other -- @day\nFROM t WHERE d>=@day AND d<=@DAY::date + 1 AND k IN (@ctx.desks) AND r = @ctx.region",
            t => t.Parameter("least", ChalkType.Int64()).Parameter("day", ChalkType.Date())
                .Context("region", ChalkType.String()).ContextList("desks", ChalkType.String()),
            also: " AND q > @least"));

        Assert.Equal(
            [
                "SELECT '@day' AS id, @days, @other -- @day\nFROM t WHERE d>=", " AND d<=", "::date + 1 AND k IN (",
                ") AND r = ", " AND q > ", "",
            ],
            query.Text);
        Assert.Equal(
            [
                (NativeQueryValueKind.Parameter, "day", TypeKind.Date), (NativeQueryValueKind.Parameter, "day", TypeKind.Date),
                (NativeQueryValueKind.ContextList, "desks", TypeKind.String), (NativeQueryValueKind.Context, "region", TypeKind.String),
                (NativeQueryValueKind.Parameter, "least", TypeKind.I64),
            ],
            query.Values.Select(v => (v.Kind, v.Name, v.Type.Kind)));

        // A call passes them in the order they are declared, not the order the text says them.
        Assert.Equal(["least", "day"], query.Parameters.Select(p => p.Name));
        Assert.All(query.Parameters, p => Assert.True(p.Type.Nullable));
    }

    /// <summary>A name in the text and a name declared answer each other, or <c>Build()</c> says which doesn't.</summary>
    [Theory]
    [InlineData("SELECT 1 AS id WHERE 1 = @ctx.region", "reads @ctx.region, which isn't declared")]
    [InlineData("SELECT 1 AS id WHERE 1 = @ctx.Desk", "reads @ctx.Desk, which isn't declared")]
    [InlineData("SELECT 1 AS id WHERE d = @day AND k = @desk", "doesn't say @ctx.desk")]
    [InlineData("SELECT '@day' AS id WHERE k = @ctx.desk -- @day", "doesn't say @day")]
    [InlineData("SELECT 1 AS id WHERE d = @days AND k = @ctx.desk", "doesn't say @day")]
    public void A_value_the_text_and_the_host_disagree_on_is_refused(string sql, string because)
    {
        var refused = Assert.Throws<CatalogValidationException>(() => Build(
            "postgresql", sql, t => t.Parameter("day", ChalkType.Date()).Context("desk", ChalkType.String())));
        Assert.Equal(ChalkErrorCodes.InvalidNativeQuery, refused.Code);
        Assert.Contains(because, refused.Message, StringComparison.Ordinal);
    }

    /// <summary>What can't be declared at all, refused where it is written.</summary>
    [Fact]
    public void A_value_is_declared_once_by_a_name_the_text_can_hold_and_on_a_native_query()
    {
        static void Declare(Action<AdoTableBuilder> values) => Build("ansi", "SELECT 1 AS id WHERE 1 = @day", values);

        Assert.Contains("with no '@'", Assert.Throws<ArgumentException>(() => Declare(t => t.Parameter("@day", ChalkType.Date()))).Message, StringComparison.Ordinal);
        Assert.Contains("'Day' twice", Assert.Throws<ArgumentException>(
            () => Declare(t => t.Parameter("day", ChalkType.Date()).Parameter("Day", ChalkType.Date()))).Message, StringComparison.Ordinal);
        Assert.Contains("'desk' twice", Assert.Throws<ArgumentException>(
            () => Declare(t => t.Context("desk", ChalkType.String()).ContextList("desk", ChalkType.String()))).Message, StringComparison.Ordinal);
        Assert.Contains("AddNativeQuery", Assert.Throws<InvalidOperationException>(
            () => new AdoSourceBuilder("s", new FakeProvider().Connect, "main")
                .AddTable("t", Columns, "t", t => t.Parameter("day", ChalkType.Date())).Build()).Message, StringComparison.Ordinal);
        Assert.Contains("a single one", Assert.Throws<CatalogValidationException>(
            () => Declare(t => t.Parameter("day", ChalkType.List(ChalkType.Date())))).Message, StringComparison.Ordinal);
    }

    private static NativeQueryDescriptor Query(AdoSource source) => Assert.Single(source.DescribeSchema().Tables).NativeQuery!;

    private static AdoSource Build(string dialect, string sql, Action<AdoTableBuilder>? configure = null, string also = "") =>
        new AdoSourceBuilder("s", new FakeProvider().Connect, "main")
            .Dialect(Profile(dialect))
            .Capabilities(AdoCapabilities.For(Profile(dialect)))
            .AddNativeQuery("q", sql + also, Columns, configure)
            .Build();

    private static DialectProfileDescriptor Profile(string dialect) => dialect switch
    {
        "duckdb" => DialectProfiles.DuckDb,
        "sqlite" => DialectProfiles.Sqlite,
        "postgresql" => DialectProfiles.PostgreSql,
        "oracle" => DialectProfiles.Oracle,
        _ => DialectProfiles.Ansi,
    };
}
