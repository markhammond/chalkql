using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// D415: the functions most databases have need no library, and answer alike on every source: .NET
/// objects under each executor, SQLite, DuckDB and PostgreSQL. A function whose meaning depends on the
/// database still needs that database's library.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OrdinaryFunctionTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private const string Smile = "\U0001F600";

    private readonly PeopleSources _people = new(sidecar, postgres);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _people.DisposeAsync();

    public static TheoryData<string> Sources => PeopleSources.All;

    /// <summary>The names are SMITH, ab, abc, a😀bc, an empty text, " x y" and NULL.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Text(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        await AssertColumnsAsync(
            engine,
            ("LENGTH(name)", "5,2,3,4,0,4,NULL"),
            ("OVERLAY(name PLACING '-' FROM 2 FOR 2)", $"S-TH,a-,a-,a-c,-,_-y,NULL"),
            ("OVERLAY(name PLACING '--' FROM 2)", $"S--TH,a--,a--,a--c,--,_--y,NULL"),
            ("OVERLAY(name PLACING '-' FROM 2 FOR 0)", $"S-MITH,a-b,a-bc,a-{Smile}bc,-,_-x_y,NULL"),
            ("OVERLAY(name PLACING '-' FROM id FOR 1)", $"-MITH,a-,ab-,a{Smile}b-,-,_x_y-,NULL"),
            ("CAST(qty AS TEXT)", "12345,7,-45,0,1,2,NULL"),
            ("IFNULL(name, 'none')", $"SMITH,ab,abc,a{Smile}bc,,_x_y,none"),
            ("NVL(qty, -1)", "12345,7,-45,0,1,2,-1"),
            ("IF(qty > 1, 'many', 'few')", "many,many,few,few,few,many,few"));
    }

    /// <summary>The numbers are 12345, 7, -45, 0, 1, 2 and NULL.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Numbers(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        await AssertColumnsAsync(
            engine,

            // A whole number is already rounded, but to tens and hundreds.
            ("FLOOR(qty)", "12345,7,-45,0,1,2,NULL"),
            ("CEIL(qty)", "12345,7,-45,0,1,2,NULL"),
            ("CEILING(id)", "1,2,3,4,5,6,7"),
            ("ROUND(qty)", "12345,7,-45,0,1,2,NULL"),
            ("ROUND(qty, 2)", "12345,7,-45,0,1,2,NULL"),
            ("ROUND(qty, -1)", "12350,10,-50,0,0,0,NULL"),
            ("ROUND(id, -1)", "0,0,0,0,10,10,10"),
            ("TRUNC(qty, -1)", "12340,0,-40,0,0,0,NULL"),
            ("TRUNCATE(qty, -2)", "12300,0,0,0,0,0,NULL"),
            ("TRUNC(qty)", "12345,7,-45,0,1,2,NULL"),
            ("TRUNC(CAST(qty AS DOUBLE) / 10)", "1234,0,-4,0,0,0,NULL"),
            ("CAST(TRUNC(CAST(qty AS DECIMAL(9, 2)) / 100, 1) AS DOUBLE)", "123.4,0,-0.4,0,0,0,NULL"),
            ("POW(qty, 2)", "152399025,49,2025,0,1,4,NULL"),
            ("qty % 10", "5,7,-5,0,1,2,NULL"));
    }

    /// <summary>
    /// The days are 2024-02-10, 2023-12-31, 2024-03-31, 1969-12-30, 2100-02-28 (not a leap year),
    /// 9999-12-31 and NULL. A week starts on a Monday.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Dates(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        await AssertColumnsAsync(
            engine,
            ("QUARTER(joined)", "1,4,1,4,1,4,NULL"),
            ("EXTRACT(QUARTER FROM seen)", "1,4,1,4,1,4,NULL"),
            ("LAST_DAY(joined)", "2024-02-29,2023-12-31,2024-03-31,1969-12-31,2100-02-28,9999-12-31,NULL"),
            ("LAST_DAY(seen)", "2024-02-29,2023-12-31,2024-03-31,1969-12-31,2100-02-28,9999-12-31,NULL"),
            ("DATE_TRUNC('year', joined)", "2024-01-01,2023-01-01,2024-01-01,1969-01-01,2100-01-01,9999-01-01,NULL"),
            ("DATE_TRUNC('quarter', joined)", "2024-01-01,2023-10-01,2024-01-01,1969-10-01,2100-01-01,9999-10-01,NULL"),
            ("DATE_TRUNC('MONTH', joined)", "2024-02-01,2023-12-01,2024-03-01,1969-12-01,2100-02-01,9999-12-01,NULL"),
            ("DATE_TRUNC('week', joined)", "2024-02-05,2023-12-25,2024-03-25,1969-12-29,2100-02-22,9999-12-27,NULL"),
            ("DATE_TRUNC('hour', joined)", "2024-02-10,2023-12-31,2024-03-31,1969-12-30,2100-02-28,9999-12-31,NULL"),
            ("DATE_TRUNC('month', seen)", "2024-02-01 00:00:00,2023-12-01 00:00:00,2024-03-01 00:00:00,1969-12-01 00:00:00,2100-02-01 00:00:00,9999-12-01 00:00:00,NULL"),
            ("DATE_TRUNC('week', seen)", "2024-02-05 00:00:00,2023-12-25 00:00:00,2024-03-25 00:00:00,1969-12-29 00:00:00,2100-02-22 00:00:00,9999-12-27 00:00:00,NULL"),
            ("DATE_TRUNC('hour', seen)", "2024-02-10 10:00:00,2023-12-31 23:00:00,2024-03-31 00:00:00,1969-12-30 06:00:00,2100-02-28 12:00:00,9999-12-31 23:00:00,NULL"),
            ("DATE_TRUNC('second', seen)", "2024-02-10 10:20:30,2023-12-31 23:59:59,2024-03-31 00:00:00,1969-12-30 06:00:00,2100-02-28 12:00:00,9999-12-31 23:59:59,NULL"));
    }

    /// <summary>A filter written with one of them keeps the rows its column would.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Filters(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (condition, expected) in new[]
        {
            ("qty != 7", "1,3,4,5,6"),
            ("qty % 2 = 1", "1,2,5"),
            ("LENGTH(name) = 4", "4,6"),
            ("QUARTER(joined) = 4", "2,4,6"),
            ("DATE_TRUNC('month', seen) = TIMESTAMP '2024-02-01 00:00:00'", "1"),
            ("DATE_TRUNC('month', joined) = DATE '2024-02-01'", "1"),
            ("LAST_DAY(joined) = joined", "2,3,5,6"),
            ("IFNULL(name, 'ab') = 'ab'", "2,7"),
            ("IF(qty > 1, id, 0) != 0", "1,2,6"),
            ("ROUND(qty, -1) = 10", "2"),
            ("CAST(qty AS TEXT) = '7'", "2"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {condition}", ct: Ct);
            var ids = (await PeopleSources.RowsAsync(engine, statement)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture));
            Assert.Equal((condition, expected), (condition, string.Join(",", ids.Order())));
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Aggregates(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (sql, expected) in new[]
        {
            ("SELECT STRING_AGG(name, ',' ORDER BY id) FROM db.people WHERE id < 4", "SMITH,ab,abc"),
            ("SELECT CARDINALITY(ARRAY_AGG(id)) FROM db.people", "7"),

            // Any value of a group that has just one, NULL where it has none, and never a NULL beside a value.
            ("SELECT qty % 2 AS odd, ANY_VALUE(name) AS n FROM db.people WHERE id IN (2, 4) GROUP BY qty % 2 ORDER BY odd", $"0|a{Smile}bc;1|ab"),
            ("SELECT ANY_VALUE(name) FROM db.people WHERE id = 7", "NULL"),
            ("SELECT ANY_VALUE(name) FROM db.people WHERE id IN (2, 7)", "ab"),
            ("SELECT ANY_VALUE(joined) FROM db.people WHERE id = 1", "2024-02-10"),
            ("SELECT ANY_VALUE(name) FILTER (WHERE id = 3) FROM db.people", "abc"),
        })
        {
            var rows = await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct));
            Assert.Equal((sql, expected), (sql, string.Join(";", rows.Select(r => string.Join("|", r.Select(Shown))))));
        }
    }

    /// <summary>A constant is worked out while planning, and answers as a column does.</summary>
    [Theory]
    [InlineData("OVERLAY('abcd' PLACING '--' FROM 2 FOR 1)", "a--cd")]
    [InlineData("LENGTH('abc')", "3")]
    [InlineData("TRUNC(-1.55, 1)", "-1.50")]
    [InlineData("ROUND(1250, -2)", "1300")]
    [InlineData("ROUND(1250)", "1250")]
    [InlineData("QUARTER(DATE '2024-05-01')", "2")]
    [InlineData("LAST_DAY(DATE '2024-02-01')", "2024-02-29")]
    [InlineData("DATE_TRUNC('week', DATE '2024-03-31')", "2024-03-25")]
    [InlineData("DATE_TRUNC('month', TIMESTAMP '2024-03-31 10:00:00')", "2024-03-01 00:00:00")]
    [InlineData("DATE_TRUNC('month', CAST(NULL AS DATE))", "NULL")]
    [InlineData("LAST_DAY(CAST(NULL AS DATE))", "NULL")]
    [InlineData("CAST(12 AS TEXT)", "12")]
    [InlineData("17 % 5", "2")]
    public async Task A_constant_answers_as_a_column_does(string expression, string expected)
    {
        await using var engine = await _people.EngineAsync("poco");

        var row = Assert.Single(await PeopleSources.RowsAsync(engine, await engine.PrepareAsync("SELECT " + expression, ct: Ct)));

        Assert.Equal(expected, Shown(row[0]));
    }

    /// <summary>A parameter takes its type from the function, or from a cast where nothing says it.</summary>
    [Fact]
    public async Task A_parameter_may_be_any_part()
    {
        await using var engine = await _people.EngineAsync("poco");
        var values = new { digits = -2, start = 2, day = new DateOnly(2024, 2, 10) };

        var statement = await engine.PrepareAsync(
            """
            SELECT ROUND(qty, CAST(@digits AS INTEGER)), OVERLAY(name PLACING '*' FROM CAST(@start AS INTEGER) FOR 3),
                   LAST_DAY(CAST(@day AS DATE)), DATE_TRUNC('month', CAST(@day AS DATE)) = DATE_TRUNC('month', joined)
            FROM db.people WHERE id = 1
            """,
            ct: Ct);

        Assert.Equal(["12300", "S*H", "2024-02-29", "True"], Assert.Single(await PeopleSources.RowsAsync(engine, statement, values)).Select(Shown));
    }

    [Theory]
    [InlineData("SELECT DATE_TRUNC('fortnight', joined) FROM db.people", "The units are 'year', 'quarter', 'month', 'week', 'day'")]
    [InlineData("SELECT DATE_TRUNC(name, joined) FROM db.people", "DATE_TRUNC with a unit that is not written out")]
    [InlineData("SELECT EXTRACT(WEEK FROM joined) FROM db.people", "EXTRACT(Week)")]
    [InlineData("SELECT CONCAT(name, name) FROM db.people", "No match found for function signature")]
    [InlineData("SELECT SUBSTR(name, 2) FROM db.people", "No match found for function signature")]
    [InlineData("SELECT id, name FROM db.people GROUP BY id", "not being grouped")]
    public async Task A_refusal_says_why(string sql, string expected)
    {
        await using var engine = await _people.EngineAsync("poco");

        var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await engine.PrepareAsync(sql, ct: Ct));

        Assert.Contains(expected, refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A number rounded past the range of its own type fails, and is never another number.</summary>
    [Fact]
    public async Task A_number_rounded_out_of_range_fails()
    {
        await using var engine = await _people.EngineAsync("poco");
        var statement = await engine.PrepareAsync("SELECT ROUND(qty + 9223372036854763460, -1) FROM db.people WHERE id = 1", ct: Ct);

        await Assert.ThrowsAnyAsync<Exception>(async () => await PeopleSources.RowsAsync(engine, statement));
    }

    /// <summary>With a library that has them too, they are still ChalkQL's.</summary>
    [Fact]
    public async Task A_library_with_its_own_changes_nothing()
    {
        await using var engine = await _people.EngineAsync("poco");
        foreach (var library in new[] { "POSTGRESQL", "MYSQL", "BIG_QUERY", "MSSQL", "ORACLE", "SPARK", "HIVE", "REDSHIFT", "SNOWFLAKE" })
        {
            var statement = await engine.PrepareAsync(
                """
                SELECT LENGTH(name), NVL(name, '-'), IFNULL(name, '-'), IF(qty > 1, 1, 0), TRUNC(qty, -1), POW(qty, 1), FLOOR(qty),
                       DATE_TRUNC('month', joined), LAST_DAY(joined), qty % 10
                FROM db.people WHERE id = 1
                """,
                new PrepareOptions { Libraries = [SqlLibrary.Named(library)] },
                Ct);
            var row = string.Join(",", Assert.Single(await PeopleSources.RowsAsync(engine, statement)).Select(Shown));
            Assert.Equal((library, "5,SMITH,SMITH,1,12340,12345,12345,2024-02-01,2024-02-29,5"), (library, row));
        }
    }

    /// <summary>
    /// BigQuery's DATE_TRUNC, whose unit is a word and comes last, is still that library's. With no
    /// library it is refused.
    /// </summary>
    [Fact]
    public async Task A_librarys_DATE_TRUNC_keeps_its_own_form()
    {
        await using var engine = await _people.EngineAsync("poco");
        const string Sql = "SELECT DATE_TRUNC(DATE '2024-02-10', MONTH)";

        var statement = await engine.PrepareAsync(Sql, new PrepareOptions { Libraries = [SqlLibrary.BigQuery] }, Ct);
        Assert.Equal("2024-02-01", Shown(Assert.Single(await PeopleSources.RowsAsync(engine, statement))[0]));

        var refused = await Assert.ThrowsAsync<PlanningException>(async () => await engine.PrepareAsync(Sql, ct: Ct));
        Assert.Equal(PlanErrorKinds.Validation, refused.Kind);

        // With the library named, a unit that comes last is a unit, and one that comes first is still the unit.
        statement = await engine.PrepareAsync(
            "SELECT DATE_TRUNC(DATE '2024-02-10', MONTH), DATE_TRUNC('month', day) FROM (SELECT joined AS day FROM db.people WHERE id = 1) AS p",
            new PrepareOptions { Libraries = [SqlLibrary.BigQuery] },
            Ct);
        Assert.Equal(["2024-02-01", "2024-02-01"], Assert.Single(await PeopleSources.RowsAsync(engine, statement)).Select(Shown));
    }

    /// <summary>Bytes written in the statement are overlaid as before.</summary>
    [Fact]
    public async Task Bytes_are_overlaid()
    {
        await using var engine = await _people.EngineAsync("poco");
        var statement = await engine.PrepareAsync("SELECT OVERLAY(X'ABCDEF' PLACING X'0102' FROM 1)", ct: Ct);

        Assert.Equal([0x01, 0x02, 0xEF], Assert.IsType<byte[]>(Assert.Single(await PeopleSources.RowsAsync(engine, statement))[0]));
    }

    /// <summary>
    /// F479: Babel's level wrote a column of a <c>ROLLUP</c> as <c>ANY_VALUE</c> of it, which was
    /// refused, and answered would have put some row's value where a total has NULL.
    /// </summary>
    [Theory]
    [InlineData("ROLLUP (id % 2)", "0|3;1|4;NULL|7")]
    [InlineData("CUBE (id % 2)", "0|3;1|4;NULL|7")]
    [InlineData("GROUPING SETS ((id % 2), ())", "0|3;1|4;NULL|7")]
    [InlineData("odd", "0|3;1|4")]
    public async Task Babel_groups_as_every_level_does(string group, string expected)
    {
        await using var engine = await _people.EngineAsync("poco");
        var statement = await engine.PrepareAsync(
            $"SELECT id % 2 AS odd, COUNT(*) AS n FROM db.people GROUP BY {group} ORDER BY odd",
            new PrepareOptions { Conformance = SqlConformance.Babel },
            Ct);

        Assert.Equal(expected, string.Join(";", (await PeopleSources.RowsAsync(engine, statement)).Select(r => $"{Shown(r[0])}|{Shown(r[1])}")));
    }

    private sealed record Member(int Id, string Company, string Name, long Pay, DateOnly Joined, double Bonus);

    private static readonly Member[] Members =
    [
        new(1, "acme", "SMITH", 1234, new(2024, 2, 10), 10),
        new(2, "acme", "abc", 5678, new(2023, 12, 31), 20),
        new(3, "other", "zed", 9999, new(2024, 1, 1), 30),
    ];

    /// <summary>
    /// A policy's own expressions may use them, and a statement's use of one sees the masked value.
    /// </summary>
    [Fact]
    public async Task A_policy_may_use_them_and_a_statement_sees_what_it_leaves()
    {
        static PocoSource Source(TenancyEntitlements? entitlements) => new PocoSourceBuilder("db", "db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("members", Members, t =>
            {
                t.UniqueKey(m => m.Id);
                if (entitlements?.For("db", "members") is { } declared)
                {
                    t.Entitlement(declared);
                }
            })
            .Build();
        var catalog = new CatalogContext { ContextId = "ordinary", Schemas = [Source(null).DescribeSchema()] };
        var policy = TenancyPolicy.Declare(catalog);
        var tenancy = policy.Tenancy("company");
        var reader = policy.Role("reader");
        var table = policy.Source("db").Table("members");
        table.Tenancy(t => t.Direct(tenancy, table.Column("company")));
        foreach (var (column, mask) in new[]
        {
            ("name", "lambda v: OVERLAY(v PLACING '**' FROM 2)"),
            ("pay", "lambda v: IF(v > 2000, 2000, v)"),
            ("joined", "lambda v: DATE_TRUNC('quarter', v)"),
        })
        {
            table.Access(new AccessRule { Roles = [reader], Column = table.Column(column), Grants = Verdict.Mask, Mask = Sql.Of(mask) });
        }

        table.Access(new AccessRule { Roles = [reader], Column = table.Column("bonus"), Grants = Verdict.AggregateOnly, Aggregates = [Aggregate.Count, Aggregate.Sum] });
        var entitlements = policy.Compile(catalog);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "ordinary", Sources = [Source(entitlements)], Planner = sidecar.CreatePlanner() }, Ct);
        var context = entitlements.Bind(new TenancyPrincipal { User = "u", Grants = [Grant.ForTenancy(tenancy, "acme", reader)] });

        foreach (var (sql, expected) in new[]
        {
            ("SELECT name, pay, joined FROM db.members ORDER BY id", "S**TH|1234|2024-01-01;a**|2000|2023-10-01"),
            ("SELECT LAST_DAY(joined) AS d, IFNULL(name, '') AS n, TRUNC(pay, -3) AS p FROM db.members ORDER BY id", "2024-01-31|S**TH|1000;2023-10-31|a**|2000"),
            ("SELECT id FROM db.members WHERE DATE_TRUNC('month', joined) = DATE '2024-02-01'", string.Empty),
            ("SELECT ANY_VALUE(name) AS n, ANY_VALUE(pay) AS p FROM db.members WHERE id = 1", "S**TH|1234"),
            ("SELECT STRING_AGG(name, ',' ORDER BY id) AS n FROM db.members", "S**TH,a**"),
            ("SELECT SUM(bonus) AS b FROM db.members", "30"),
        })
        {
            var statement = await engine.WithEntitlements().PrepareAsync(sql, context, ct: Ct);
            var rows = await PeopleSources.RowsAsync(engine, statement.Query);
            Assert.Equal((sql, expected), (sql, string.Join(";", rows.Select(r => string.Join("|", r.Select(Shown))))));
        }

        // Planned as MIN, but judged by the name the statement wrote: it gives one member's own bonus.
        var refused = await Assert.ThrowsAnyAsync<Exception>(
            async () => await engine.WithEntitlements().PrepareAsync("SELECT ANY_VALUE(bonus) AS b FROM db.members", context, ct: Ct));
        Assert.Contains("ANY_VALUE", refused.Message, StringComparison.Ordinal);
    }

    private static async Task AssertColumnsAsync(ChalkEngine engine, params (string Call, string Expected)[] cases)
    {
        List<(string, string)> actual = [];
        foreach (var (call, _) in cases)
        {
            string answer;
            try
            {
                var statement = await engine.PrepareAsync($"SELECT id, {call} AS v FROM db.people ORDER BY id", ct: Ct);
                answer = string.Join(",", (await PeopleSources.RowsAsync(engine, statement)).Select(r => Shown(r[1]).Replace(' ', r[1] is string ? '_' : ' ')));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                answer = e.GetType().Name + ": " + e.Message;
            }

            actual.Add((call, answer));
        }

        Assert.Equal(string.Join("\n", cases.Select(c => $"{c.Call} = {c.Expected}")), string.Join("\n", actual.Select(c => $"{c.Item1} = {c.Item2}")));
    }

    private static string Shown(object? value) => value switch
    {
        null => "NULL",
        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime at => at.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
