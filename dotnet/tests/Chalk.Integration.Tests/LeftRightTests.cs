using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// D414: <c>LEFT(text, n)</c> and <c>RIGHT(text, n)</c> need no function library, and answer a column,
/// a parameter and a constant alike on every source. A character is a code point.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class LeftRightTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Card(int Id, string Bank, string Number);

    private static readonly Card[] Cards = [new(1, "acme", "4000123412341234"), new(2, "acme", "99"), new(3, "zenith", "5555444433332222")];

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
    public async Task A_column_gives_its_first_or_last_characters(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (call, expected) in new (string, string?[])[]
        {
            ("LEFT(name, 2)", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("RIGHT(name, 2)", ["TH", "ab", "bc", "bc", "", " y", null]),
            ("LEFT(name, 3)", ["SMI", "ab", "abc", "a\U0001F600b", "", " x ", null]),
            ("RIGHT(name, 3)", ["ITH", "ab", "abc", "\U0001F600bc", "", "x y", null]),
            ("LEFT(name, 0)", ["", "", "", "", "", "", null]),
            ("RIGHT(name, 0)", ["", "", "", "", "", "", null]),
            ("LEFT(name, 3000000000)", ["SMITH", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("RIGHT(name, 3000000000)", ["SMITH", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("LEFT(name, NULL)", [null, null, null, null, null, null, null]),
            ("RIGHT(LEFT(name, 3), 1)", ["I", "b", "c", "b", "", " ", null]),
            ("UPPER(LEFT(name, 1)) || '|' || RIGHT(name, 1)", ["S|H", "A|b", "A|c", "A|c", "|", " |y", null]),

            // The length read from each row: 1 to 7.
            ("LEFT(name, id)", ["S", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("RIGHT(name, id)", ["H", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
        })
        {
            Assert.Equal((call, string.Join(",", expected.Select(PeopleSources.Shown))), (call, await ColumnAsync(engine, call)));
        }
    }

    /// <summary>The owner's statement, and the same with a parameter for either part.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_constant_and_a_parameter_answer_as_a_column_does(string source)
    {
        await using var engine = await _people.EngineAsync(source);

        Assert.Equal("ab", await OneAsync(engine, "SELECT LEFT('abc', 2)"));
        Assert.Equal("bc", await OneAsync(engine, "SELECT RIGHT('abc', 2)"));
        Assert.Equal("a\U0001F600", await OneAsync(engine, "SELECT LEFT('a\U0001F600b', 2)"));
        Assert.Equal("\U0001F600b", await OneAsync(engine, "SELECT RIGHT('a\U0001F600b', 2)"));
        Assert.Equal("\U0001F600b", await OneAsync(engine, "SELECT RIGHT(@x, @n) FROM db.people WHERE id = 1", new { x = "a\U0001F600b", n = 2 }));
        Assert.Equal("a\U0001F600", await OneAsync(engine, "SELECT LEFT(@x, 2) FROM db.people WHERE id = 1", new { x = "a\U0001F600b" }));
        Assert.Equal("TH", await OneAsync(engine, "SELECT RIGHT(name, @n) FROM db.people WHERE id = 1", new { n = 2 }));
    }

    /// <summary>A database works out a filter whose length is written, and none of its rows are read here.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_filter_is_sent_to_the_database(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (condition, expected, sent) in new[]
        {
            ("LEFT(name, 2) = 'ab'", "2,3", "SUBSTRING(\"name\", 1, 2) = 'ab'"),
            ("RIGHT(name, 2) = 'bc'", "3,4", source == "sqlite" ? "SUBSTR(\"name\", -2) = 'bc'" : "RIGHT(\"name\", 2) = 'bc'"),
            ("RIGHT(name, 1) IN ('H', 'y')", "1,6", source == "sqlite" ? "SUBSTR(\"name\", -1) IN" : "RIGHT(\"name\", 1) IN"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {condition}", ct: Ct);
            var ids = (await PeopleSources.RowsAsync(engine, statement)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture));

            Assert.Equal((condition, expected), (condition, string.Join(",", ids.Order())));
            Assert.All(PeopleSources.Sent(statement), sql => Assert.Contains(sent, sql, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A negative length is refused, since databases disagree on it: while planning where it is
    /// written, and as the statement runs where it is a parameter.
    /// </summary>
    [Theory]
    [InlineData("LEFT")]
    [InlineData("RIGHT")]
    public async Task A_negative_length_is_refused(string function)
    {
        await using var engine = await _people.EngineAsync("poco");

        var written = await Assert.ThrowsAnyAsync<Exception>(async () => await engine.PrepareAsync($"SELECT {function}(name, -1) FROM db.people", ct: Ct));
        Assert.Contains($"{function} of -1 characters", written.Message, StringComparison.Ordinal);

        var constant = await Assert.ThrowsAnyAsync<Exception>(async () => await engine.PrepareAsync($"SELECT {function}('abc', -1)", ct: Ct));
        Assert.Contains($"{function} of -1 characters", constant.Message, StringComparison.Ordinal);

        var statement = await engine.PrepareAsync($"SELECT {function}(name, @n) FROM db.people", ct: Ct);
        var bound = await Assert.ThrowsAnyAsync<Exception>(async () => await PeopleSources.RowsAsync(engine, statement, new { n = -1 }));
        Assert.Contains("a length of -1", bound.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A binary value is not text. It is refused on every source, rather than read as its hexadecimal
    /// digits, which made X'ABCDEF' give <c>a</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_binary_value_is_refused(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var function in new[] { "LEFT", "RIGHT" })
        {
            var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await engine.PrepareAsync($"SELECT {function}(X'ABCDEF', 1) AS v FROM db.people", ct: Ct));
            Assert.Contains($"Cannot apply '{function}'", refused.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>With a library that has them too, they are still ChalkQL's.</summary>
    [Fact]
    public async Task A_library_with_its_own_changes_nothing()
    {
        await using var engine = await _people.EngineAsync("poco");
        foreach (var library in new[] { SqlLibrary.Postgresql, SqlLibrary.BigQuery, SqlLibrary.Named("MYSQL"), SqlLibrary.Named("MSSQL") })
        {
            var statement = await engine.PrepareAsync(
                "SELECT LEFT(name, 2) || RIGHT(name, 1) FROM db.people WHERE id = 1", new PrepareOptions { Libraries = [library] }, Ct);
            Assert.Equal("SMH", Assert.Single(await PeopleSources.RowsAsync(engine, statement))[0]);
        }
    }

    /// <summary>The usual mask of a card number, its last four digits, and one on a predicate.</summary>
    [Fact]
    public async Task A_mask_may_keep_the_last_characters()
    {
        static PocoSource Source(TenancyEntitlements? entitlements) => new PocoSourceBuilder("db", "db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("cards", Cards, t =>
            {
                t.UniqueKey(c => c.Id);
                if (entitlements?.For("db", "cards") is { } declared)
                {
                    t.Entitlement(declared);
                }
            })
            .Build();
        var catalog = new CatalogContext { ContextId = "right-mask", Schemas = [Source(null).DescribeSchema()] };
        var policy = TenancyPolicy.Declare(catalog);
        var tenancy = policy.Tenancy("bank");
        var clerk = policy.Role("clerk");
        var table = policy.Source("db").Table("cards");
        table.Tenancy(t => t.Direct(tenancy, table.Column("bank")));
        table.Access(new AccessRule
        {
            Roles = [clerk], Column = table.Column("number"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: '****' || RIGHT(v, 4)"),
        });
        var entitlements = policy.Compile(catalog);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "right-mask", Sources = [Source(entitlements)], Planner = sidecar.CreatePlanner() }, Ct);
        var context = entitlements.Bind(new TenancyPrincipal { User = "u", Grants = [Grant.ForTenancy(tenancy, "acme", clerk)] });
        var entitled = engine.WithEntitlements();

        var statement = await entitled.PrepareAsync("SELECT id, number FROM db.cards ORDER BY id", context, ct: Ct);
        Assert.Equal(["****1234", "****99"], (await PeopleSources.RowsAsync(engine, statement.Query)).Select(r => (string?)r[1]));

        var explained = await entitled.ExplainAsync("SELECT number FROM db.cards", context, ct: Ct);
        Assert.Equal("'****' || RIGHT(number, 4)", Assert.Single(explained.Tables).Columns.Single(c => c.Column == "number").Mask);
    }

    private static async Task<string> ColumnAsync(ChalkEngine engine, string call)
    {
        var statement = await engine.PrepareAsync($"SELECT id, {call} AS v FROM db.people ORDER BY id", ct: Ct);
        return string.Join(",", (await PeopleSources.RowsAsync(engine, statement)).Select(r => PeopleSources.Shown((string?)r[1])));
    }

    private static async Task<string?> OneAsync(ChalkEngine engine, string sql, object? parameters = null) =>
        (string?)Assert.Single(await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct), parameters))[0];
}
