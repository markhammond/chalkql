using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An integer <c>SUM</c> a database is sent comes back in the type the plan declares, whatever the
/// database sums it into (F57, F338). MySQL sums an exact integer into a <c>DECIMAL</c>, so its sum is
/// cast back, and, since MySQL's cast clamps a value past <c>BIGINT</c> where ChalkQL's sum fails,
/// the cast is guarded so that one fails there too. Planned only: no database is asked. What MySQL
/// answers was measured on 8.4.13 and 9.7.4.
/// </summary>
public sealed class IntegerSumCastTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    [Fact]
    public async Task MySql_is_sent_an_integer_sum_cast_back_and_guarded_past_bigint()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var sent = await SentAsync(
            Profile("mysql"), "SELECT k, SUM(b) AS s, SUM(i) AS si FROM words GROUP BY k");

        Assert.Contains("CAST(SUM(\"b\") AS SIGNED) + CASE WHEN SUM(\"b\") > 9223372036854775807", sent, StringComparison.Ordinal);
        Assert.Contains("WHEN SUM(\"b\") < -9223372036854775808 THEN CAST(-9223372036854775807 AS SIGNED) ELSE 0 END", sent, StringComparison.Ordinal);
        Assert.Contains("CAST(SUM(\"i\") AS SIGNED) + CASE WHEN SUM(\"i\")", sent, StringComparison.Ordinal);
    }

    /// <summary>An <c>AVG</c> is sent as a <c>SUM</c> and a <c>COUNT</c>: the same guarded sum.</summary>
    [Fact]
    public async Task MySql_is_sent_an_average_as_a_guarded_sum_and_a_count()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var sent = await SentAsync(Profile("mysql"), "SELECT AVG(i) AS a FROM words");

        Assert.Contains("CAST(SUM(\"i\") AS SIGNED) + CASE WHEN SUM(\"i\")", sent, StringComparison.Ordinal);
        Assert.Contains("COUNT(\"i\")", sent, StringComparison.Ordinal);
    }

    /// <summary>
    /// PostgreSQL widens a sum and raises an error when the cast back overflows, so it is cast back
    /// unguarded; SQLite keeps the argument's type and is sent the sum as written.
    /// </summary>
    [Fact]
    public async Task Other_databases_keep_their_own_sum()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        const string Sql = "SELECT SUM(b) AS s FROM words";

        var postgres = await SentAsync(DialectProfiles.PostgreSql, Sql);
        Assert.Contains("CAST(SUM(\"b\") AS BIGINT)", postgres, StringComparison.Ordinal);
        Assert.DoesNotContain("CASE WHEN", postgres, StringComparison.Ordinal);

        var sqlite = await SentAsync(DialectProfiles.Sqlite, Sql);
        Assert.Contains("SUM(\"b\")", sqlite, StringComparison.Ordinal);
        Assert.DoesNotContain("CAST(SUM", sqlite, StringComparison.Ordinal);
    }

    private async Task<string> SentAsync(DialectProfileDescriptor profile, string sql)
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
                new() { Name = "b", Type = ChalkType.Int64(nullable: true) },
            ]);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "integer-sum-" + profile.Dialect,
            Sources = [builder.Build()],
            Planner = sidecar.CreatePlanner(),
        });

        var prepared = await engine.PrepareAsync(sql, ct: ct);
        return string.Join(
            " | ",
            PlanWalker.Rels(prepared.Plan.Root)
                .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                .Select(r => r.RemoteQuery.QueryText));
    }

    /// <summary>A dialect named as the ANSI profile is shaped, as the planner sees a MySQL source.</summary>
    private static DialectProfileDescriptor Profile(string dialect)
    {
        var ansi = DialectProfiles.Ansi;
        return new DialectProfileDescriptor
        {
            Dialect = dialect,
            Quoting = ansi.Quoting,
            QuotedCasing = ansi.QuotedCasing,
            UnquotedCasing = ansi.UnquotedCasing,
            CaseSensitiveIdentifiers = ansi.CaseSensitiveIdentifiers,
            MaxNumericPrecision = ansi.MaxNumericPrecision,
            MaxTimestampPrecision = ansi.MaxTimestampPrecision,
            HasBoolean = ansi.HasBoolean,
            DefaultNullCollation = ansi.DefaultNullCollation,
            SupportsNullOrderingClause = ansi.SupportsNullOrderingClause,
            StringCollation = ansi.StringCollation,
            ParameterPlaceholder = ansi.ParameterPlaceholder,
        };
    }
}
