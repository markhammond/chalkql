using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// What a MySQL source is sent where MySQL reads standard SQL its own way. <c>||</c> is a logical OR
/// there, so a concatenation is sent as <c>CONCAT</c>; its <c>LIKE</c> takes a backslash as its
/// escape, so a pattern is sent with <c>ESCAPE ''</c>; and it has no <c>FULL JOIN</c>, so that join
/// stays in ChalkQL. Planned only: no database is asked. What MySQL answers was measured on 8.4.13
/// and 9.7.4.
/// </summary>
public sealed class MySqlDialectTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    [Fact]
    public async Task MySql_is_sent_a_concatenation_as_concat()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var sent = await SentAsync(
            MySql, "SELECT s || '-' || s AS pair FROM words WHERE s || '!' = 'a!'");

        Assert.Contains("CONCAT(`s`, '-', `s`) AS `pair`", sent, StringComparison.Ordinal);
        Assert.Contains("CONCAT(`s`, '!') = 'a!'", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("||", sent, StringComparison.Ordinal);
    }

    /// <summary>
    /// MySQL doubles a backslash in a string literal, so the pattern it is sent is the one ChalkQL
    /// matches, and <c>ESCAPE ''</c> says it has no escape character. A pattern that names its
    /// escape is sent as written.
    /// </summary>
    [Fact]
    public async Task MySql_is_sent_a_like_with_no_escape_character()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        var like = await SentAsync(MySql, "SELECT k FROM words WHERE s LIKE 'a\\%'");
        Assert.Contains("LIKE 'a\\\\%' ESCAPE ''", like, StringComparison.Ordinal);

        var notLike = await SentAsync(MySql, "SELECT k FROM words WHERE s NOT LIKE '%b%'");
        Assert.Contains("NOT LIKE '%b%' ESCAPE ''", notLike, StringComparison.Ordinal);

        var named = await SentAsync(MySql, "SELECT k FROM words WHERE s LIKE 'a!%%' ESCAPE '!'");
        Assert.Contains("LIKE 'a!%%' ESCAPE '!'", named, StringComparison.Ordinal);
        Assert.DoesNotContain("ESCAPE ''", named, StringComparison.Ordinal);
    }

    /// <summary>
    /// A <c>FULL JOIN</c> of two MySQL reads is joined in ChalkQL; PostgreSQL is sent it.
    /// </summary>
    [Fact]
    public async Task A_full_join_over_MySql_stays_in_ChalkQL()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        const string Sql =
            "SELECT a.k, b.s FROM words a FULL JOIN (SELECT k, s FROM words WHERE i > 5) b ON a.k = b.k";

        var mysql = await PlanAsync(MySql, Sql);
        var reads = mysql.Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).ToList();
        Assert.Equal(2, reads.Count);
        Assert.All(reads, r => Assert.DoesNotContain("JOIN", r.RemoteQuery.QueryText, StringComparison.Ordinal));
        Assert.Contains(mysql, r => JoinType(r) == Ir.JoinType.Full);

        var postgres = await SentAsync(DialectProfiles.PostgreSql, Sql);
        Assert.Contains("FULL JOIN", postgres, StringComparison.Ordinal);
    }

    /// <summary>
    /// A set in a pattern of SQL Server's SQL is sent as the patterns it stands for, and an order that has
    /// NULL lowest is MySQL's own, so it is sent as it is. ChalkQL's own order is not, so it is sent with
    /// a key before it that says where NULL goes.
    /// </summary>
    [Fact]
    public async Task MySql_is_sent_sql_servers_sets_and_orders()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var options = new PrepareOptions { Dialect = StatementDialect.SqlServer, Conformance = SqlConformance.SqlServer2008 };

        Assert.Contains(
            "`s` LIKE 'a%' ESCAPE '' OR `s` LIKE 'b%' ESCAPE ''",
            await SentAsync(MySql, "SELECT k FROM words WHERE s LIKE '[ab]%'", options),
            StringComparison.Ordinal);
        Assert.EndsWith(
            "ORDER BY `s` DESC LIMIT 2", await SentAsync(MySql, "SELECT TOP 2 s FROM words ORDER BY s DESC", options), StringComparison.Ordinal);
        Assert.EndsWith(
            "ORDER BY `s` IS NULL DESC, `s` DESC LIMIT 2",
            await SentAsync(MySql, "SELECT s FROM words ORDER BY s DESC LIMIT 2"),
            StringComparison.Ordinal);
    }

    private static Ir.JoinType? JoinType(Rel rel) => rel.KindCase switch
    {
        Rel.KindOneofCase.HashJoin => rel.HashJoin.Type,
        Rel.KindOneofCase.NestedLoopJoin => rel.NestedLoopJoin.Type,
        Rel.KindOneofCase.Join => rel.Join.Type,
        _ => null,
    };

    private async Task<string> SentAsync(DialectProfileDescriptor profile, string sql, PrepareOptions? options = null) =>
        string.Join(
            " | ",
            (await PlanAsync(profile, sql, options))
                .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                .Select(r => r.RemoteQuery.QueryText));

    private async Task<List<Rel>> PlanAsync(DialectProfileDescriptor profile, string sql, PrepareOptions? options = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = new AdoSourceBuilder("db", () => throw new InvalidOperationException("planning only"), "db")
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile));
        builder.AddTable(
            "words",
            [
                new() { Name = "k", Type = ChalkType.Int32() },
                new() { Name = "i", Type = ChalkType.Int32(nullable: true) },
                new() { Name = "s", Type = ChalkType.String(nullable: true) },
            ]);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "mysql-dialect-" + profile.Dialect,
            Sources = [builder.Build()],
            Planner = sidecar.CreatePlanner(),
        });

        var prepared = await engine.PrepareAsync(sql, options, ct);
        return PlanWalker.Rels(prepared.Plan.Root).ToList();
    }

    /// <summary>
    /// The profile a host writes for MySQL with a code-point collation (<c>utf8mb4_0900_bin</c>),
    /// the one under which string comparisons and patterns are sent.
    /// </summary>
    private static DialectProfileDescriptor MySql { get; } = new()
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
        StringCollation = StringCollation.Binary,
        EqualityMatchesCodePoints = true,
        LikeMatchesCodePoints = true,
        ParameterPlaceholder = ParameterPlaceholder.NamedAt,
    };
}
