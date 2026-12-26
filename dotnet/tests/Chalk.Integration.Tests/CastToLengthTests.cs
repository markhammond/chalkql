using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// F465: <c>CAST(x AS VARCHAR(n))</c> and <c>CHAR(n)</c> keep the first n characters, over a column,
/// a parameter or a constant, whichever source holds the value. A character is a code point.
/// </summary>
/// <remarks>
/// A constant was cut and a column was not: <c>CAST(name AS VARCHAR(2))</c> gave <c>SMITH</c>. On
/// PostgreSQL a <c>CHAR(n)</c> of any length kept one character (F482), as a bare <c>CHAR</c> is one there.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class CastToLengthTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Member(int Id, string Company, string Name);

    private static readonly Member[] Members = [new(1, "acme", "SMITH"), new(2, "acme", "abc"), new(3, "zenith", "NEUMANN")];

    private readonly PeopleSources _people = new(sidecar, postgres);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _people.DisposeAsync();

    public static TheoryData<string> Sources => PeopleSources.All;

    /// <summary>Each value of <c>name</c>, in order of id, under each cast.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_cast_to_a_length_keeps_its_first_characters(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (cast, expected) in new (string, string?[])[]
        {
            ("CAST(name AS VARCHAR(2))", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("CAST(name AS CHAR(2))", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("name::VARCHAR(2)", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("SAFE_CAST(name AS VARCHAR(2))", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("CAST(name AS VARCHAR(20))", ["SMITH", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("CAST(name AS VARCHAR(0))", ["", "", "", "", "", "", null]),
            ("CAST(name AS VARCHAR)", ["SMITH", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("CAST(CAST(name AS VARCHAR(3)) AS VARCHAR(1))", ["S", "a", "a", "a", "", " ", null]),
            ("CAST(CAST(name AS VARCHAR(1)) AS VARCHAR(3))", ["S", "a", "a", "a", "", " ", null]),
            ("CAST(UPPER(name) AS VARCHAR(2)) || '|'", ["SM|", "AB|", "AB|", "A\U0001F600|", "|", " X|", null]),
            ("COALESCE(CAST(name AS VARCHAR(2)), 'none')", ["SM", "ab", "ab", "a\U0001F600", "", " x", "none"]),
            ("CAST(qty AS VARCHAR(2))", ["12", "7", "-4", "0", "1", "2", null]),
        })
        {
            Assert.Equal((cast, string.Join(",", expected.Select(PeopleSources.Shown))), (cast, await ColumnAsync(engine, cast)));
        }
    }

    /// <summary>
    /// A constant and a parameter are cut as a column is. The emoji is one character, and was cut in
    /// two.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_constant_and_a_parameter_are_cut_alike(string source)
    {
        await using var engine = await _people.EngineAsync(source);

        Assert.Equal("SM", await OneAsync(engine, "SELECT CAST('SMITH' AS VARCHAR(2)) FROM db.people WHERE id = 1"));
        Assert.Equal("a\U0001F600", await OneAsync(engine, "SELECT CAST('a\U0001F600bc' AS VARCHAR(2)) FROM db.people WHERE id = 1"));
        Assert.Equal("2.5", await OneAsync(engine, "SELECT CAST(2.523 AS VARCHAR(3)) FROM db.people WHERE id = 1"));
        Assert.Equal("SM", await OneAsync(engine, "SELECT CAST(@x AS VARCHAR(2)) FROM db.people WHERE id = 1", new { x = "SMITH" }));
        Assert.Equal("a\U0001F600", await OneAsync(engine, "SELECT CAST(@x AS VARCHAR(2)) FROM db.people WHERE id = 1", new { x = "a\U0001F600bc" }));
    }

    /// <summary>A filter and a grouping see the cut value, and the database works both out.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_filter_and_a_grouping_use_the_cut_value(string source)
    {
        await using var engine = await _people.EngineAsync(source);

        foreach (var (condition, value, expected) in new (string, string?, string)[]
        {
            ("CAST(name AS VARCHAR(2)) = 'ab'", null, "2,3"),
            ("CAST(name AS CHAR(2)) = 'ab'", null, "2,3"),
            ("CAST(name AS VARCHAR(8)) = 'ab'", null, "2"),
            ("CAST(name AS VARCHAR(2)) = 'abc'", null, ""),
            ("CAST(name AS VARCHAR(2)) IN ('ab', 'SM')", null, "1,2,3"),
            ("CAST(name AS VARCHAR(2)) = @x", "ab", "2,3"),
            ("CAST(name AS VARCHAR(2)) = @x", "abc", ""),
            ("CAST(name AS VARCHAR(2)) = CAST(@x AS VARCHAR(2))", "abZ", "2,3"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {condition}", ct: Ct);
            var ids = (await PeopleSources.RowsAsync(engine, statement, value is null ? null : new { x = value })).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture));
            Assert.Equal((condition, expected), (condition, string.Join(",", ids.Order())));
            Assert.All(PeopleSources.Sent(statement), sql => Assert.Contains("SUBSTRING(\"name\", 1, ", sql, StringComparison.Ordinal));
        }

        var grouped = await engine.PrepareAsync("SELECT CAST(name AS VARCHAR(1)) AS k, COUNT(*) AS n FROM db.people GROUP BY CAST(name AS VARCHAR(1))", ct: Ct);
        Assert.Equal(["' ':1", "'':1", "'S':1", "'a':3", "NULL:1"], (await PeopleSources.RowsAsync(engine, grouped)).Select(r => PeopleSources.Shown((string?)r[0]) + ":" + r[1]).Order(StringComparer.Ordinal));
        Assert.All(PeopleSources.Sent(grouped), sql => Assert.Contains("GROUP BY", sql, StringComparison.Ordinal));
    }

    /// <summary>
    /// Only a length the statement writes cuts. ChalkQL types this parameter by the one character it
    /// is compared with, and <c>ab</c> is still not <c>a</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_length_the_planner_gives_a_parameter_does_not_cut_it(string source)
    {
        await using var engine = await _people.EngineAsync(source);

        var statement = await engine.PrepareAsync("SELECT id FROM db.people WHERE SUBSTRING(name, 1, 1) = @x", ct: Ct);

        Assert.Empty(await PeopleSources.RowsAsync(engine, statement, new { x = "ab" }));
        Assert.Equal(3, (await PeopleSources.RowsAsync(engine, statement, new { x = "a" })).Count);
    }

    /// <summary>
    /// <c>CAST(name AS CHAR)</c> is the same on every source: PostgreSQL was sent <c>CHAR</c>, which
    /// is one character there.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_char_with_no_length_is_the_same_everywhere(string source)
    {
        await using var engine = await _people.EngineAsync(source);

        Assert.Equal("'SMITH','ab','abc','a\U0001F600bc','',' x y',NULL", await ColumnAsync(engine, "CAST(name AS CHAR)"));
    }

    /// <summary>F483: a mask written as a cast to one character discloses one character, not the name.</summary>
    [Fact]
    public async Task A_mask_that_casts_to_a_length_is_cut()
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
        var catalog = new CatalogContext { ContextId = "cast-mask", Schemas = [Source(null).DescribeSchema()] };
        var policy = TenancyPolicy.Declare(catalog);
        var tenancy = policy.Tenancy("company");
        var reader = policy.Role("reader");
        var table = policy.Source("db").Table("members");
        table.Tenancy(t => t.Direct(tenancy, table.Column("company")));
        table.Access(new AccessRule
        {
            Roles = [reader], Column = table.Column("name"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: CAST(v AS VARCHAR(1))"),
        });
        var entitlements = policy.Compile(catalog);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "cast-mask", Sources = [Source(entitlements)], Planner = sidecar.CreatePlanner() }, Ct);
        var context = entitlements.Bind(new TenancyPrincipal { User = "u", Grants = [Grant.ForTenancy(tenancy, "acme", reader)] });

        var statement = await engine.WithEntitlements().PrepareAsync("SELECT id, name FROM db.members ORDER BY id", context, ct: Ct);
        var names = (await PeopleSources.RowsAsync(engine, statement.Query)).Select(r => (string?)r[1]);

        Assert.Equal(["S", "a"], names);
    }

    private static async Task<string> ColumnAsync(ChalkEngine engine, string cast)
    {
        var options = new PrepareOptions
        {
            Conformance = cast.Contains("::", StringComparison.Ordinal) ? SqlConformance.Babel : SqlConformance.Default,
            Libraries = cast.Contains("::", StringComparison.Ordinal) ? [SqlLibrary.Postgresql]
                : cast.StartsWith("SAFE_", StringComparison.Ordinal) ? [SqlLibrary.BigQuery] : [],
        };
        var statement = await engine.PrepareAsync($"SELECT id, {cast} AS v FROM db.people ORDER BY id", options, Ct);
        return string.Join(",", (await PeopleSources.RowsAsync(engine, statement)).Select(r => PeopleSources.Shown((string?)r[1])));
    }

    private static async Task<string?> OneAsync(ChalkEngine engine, string sql, object? parameters = null) =>
        (string?)Assert.Single(await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct), parameters))[0];
}
