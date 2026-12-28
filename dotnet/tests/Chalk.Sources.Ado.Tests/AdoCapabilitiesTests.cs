using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// The functions each preset claims beyond the shared list (F323): only what was measured to agree
/// with Chalk in that database, and the string searches only where its strings compare as Chalk's.
/// </summary>
public sealed class AdoCapabilitiesTests
{
    private static readonly FunctionId[] StringSearches =
        [FunctionId.Position, FunctionId.Replace, FunctionId.StartsWith, FunctionId.EndsWith];

    public static TheoryData<string> Presets() => ["sqlite", "duckdb", "postgresql"];

    private static DialectProfileDescriptor Preset(string dialect) => dialect switch
    {
        "sqlite" => DialectProfiles.Sqlite,
        "duckdb" => DialectProfiles.DuckDb,
        _ => DialectProfiles.PostgreSql,
    };

    [Theory]
    [MemberData(nameof(Presets))]
    public void Every_preset_claims_the_shared_list_the_one_sided_trims_and_the_string_searches(string dialect)
    {
        var functions = AdoCapabilities.For(Preset(dialect)).PushableFunctions;

        Assert.All(AdoCapabilities.ScalarFunctions, f => Assert.Contains(f, functions));
        Assert.Contains(FunctionId.Ltrim, functions);
        Assert.Contains(FunctionId.Rtrim, functions);
        Assert.All(StringSearches, f => Assert.Contains(f, functions));
        Assert.Equal(functions.Count, functions.Distinct().Count());
    }

    [Fact]
    public void Arithmetic_is_claimed_only_where_it_agrees_with_chalk_at_the_edges()
    {
        var sqlite = AdoCapabilities.For(DialectProfiles.Sqlite).PushableFunctions;
        var duckdb = AdoCapabilities.For(DialectProfiles.DuckDb).PushableFunctions;
        var postgres = AdoCapabilities.For(DialectProfiles.PostgreSql).PushableFunctions;

        // DuckDB answers NaN, an infinity and a negative zero as Chalk does.
        Assert.Contains(FunctionId.Power, duckdb);
        Assert.Contains(FunctionId.Exp, duckdb);

        // SQLite answers NULL for a NaN, so not POWER; EXP overflows to infinity, as in Chalk.
        Assert.DoesNotContain(FunctionId.Power, sqlite);
        Assert.Contains(FunctionId.Exp, sqlite);

        // PostgreSQL raises an error for POWER(0, -1), POWER(-1, 0.5) and an EXP that overflows.
        Assert.DoesNotContain(FunctionId.Power, postgres);
        Assert.DoesNotContain(FunctionId.Exp, postgres);

        // PostgreSQL and DuckDB truncate a decimal and a double as Chalk does, to the digits the planner
        // sends them; SQLite has no trunc.
        Assert.Contains(FunctionId.Truncate, duckdb);
        Assert.Contains(FunctionId.Truncate, postgres);
        Assert.DoesNotContain(FunctionId.Truncate, sqlite);

        foreach (var functions in new[] { sqlite, duckdb, postgres })
        {
            Assert.DoesNotContain(FunctionId.Ln, functions);
            Assert.DoesNotContain(FunctionId.Log10, functions);
            Assert.DoesNotContain(FunctionId.Sign, functions);
        }
    }

    [Fact]
    public void Bitwise_functions_are_claimed_where_the_database_has_an_operator_for_them()
    {
        var bitwise = new[] { FunctionId.BitAnd, FunctionId.BitOr, FunctionId.BitXor, FunctionId.BitNot };
        IEnumerable<FunctionId> Claimed(DialectProfileDescriptor profile) =>
            bitwise.Where(AdoCapabilities.For(profile).PushableFunctions.Contains);

        Assert.Equal(bitwise, Claimed(DialectProfiles.DuckDb));
        Assert.Equal(bitwise, Claimed(DialectProfiles.PostgreSql));
        Assert.Equal(bitwise, Claimed(new DialectProfileDescriptor { Dialect = "mysql" }));
        Assert.Equal([FunctionId.BitAnd, FunctionId.BitOr, FunctionId.BitNot], Claimed(DialectProfiles.Sqlite));
        Assert.Equal([FunctionId.BitAnd], Claimed(DialectProfiles.Oracle));
        Assert.Empty(Claimed(DialectProfiles.Ansi));
    }

    [Fact]
    public void A_string_search_is_not_claimed_where_the_database_compares_strings_otherwise()
    {
        // A locale collation whose LIKE is not known to match code points: the profile no longer
        // says the database finds one string in another as Chalk does.
        var functions = AdoCapabilities.For(DialectProfiles.PostgreSql.With(likeMatchesCodePoints: false))
            .PushableFunctions;

        Assert.All(StringSearches, f => Assert.DoesNotContain(f, functions));
        Assert.Contains(FunctionId.Ltrim, functions);
    }

    [Fact]
    public void A_dialect_outside_the_three_gets_the_shared_list_alone()
    {
        Assert.Equal(AdoCapabilities.ScalarFunctions, AdoCapabilities.For(DialectProfiles.Ansi).PushableFunctions);
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void Filters_only_keeps_the_same_functions(string dialect) =>
        Assert.Equal(
            AdoCapabilities.For(Preset(dialect)).PushableFunctions,
            AdoCapabilities.FiltersOnly(Preset(dialect)).PushableFunctions);

    /// <summary>
    /// Oracle (design 93) is claimed TRUNCATE, measured on 26ai and 21c, and none of the searches and
    /// trims the other presets are: Oracle stores <c>''</c> as NULL, and nothing beyond TRUNCATE is
    /// measured there yet.
    /// </summary>
    [Fact]
    public void Oracle_is_claimed_truncate_and_none_of_the_unmeasured_functions()
    {
        var functions = AdoCapabilities.For(DialectProfiles.Oracle).PushableFunctions;

        Assert.Contains(FunctionId.Truncate, functions);
        Assert.DoesNotContain(FunctionId.Ltrim, functions);
        Assert.DoesNotContain(FunctionId.Rtrim, functions);
        Assert.DoesNotContain(FunctionId.Position, functions);
        Assert.DoesNotContain(FunctionId.Replace, functions);
        Assert.DoesNotContain(FunctionId.Power, functions);
    }
}
