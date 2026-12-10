using Chalk.Arrow;
using Chalk.Client;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests;

/// <summary>
/// The scalar functions that had no kernel, or no place in the planner's operator table, run over
/// in-process tables (F308): the numbers over FP64 whatever their kind and following IEEE 754, SIGN in
/// the operand's own kind, the trims, POSITION, REPLACE and the affix tests in code points, and CEIL to a
/// unit. Each was refused at prepare before.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class FunctionKernelTests(SharedSidecar sidecar)
{
    private sealed record Word(int Id, string? Text, double X, long N, decimal D, DateTime At, DateOnly Day);

    private static readonly Word[] Words =
    [
        new(1, "  héllo  ", 2.0, 100, 1.5m, new DateTime(2026, 12, 10, 9, 30, 15, 500), new DateOnly(2026, 12, 1)),
        new(2, "xxabcxy", 0.0, -5, -2.25m, new DateTime(2026, 12, 10, 0, 0, 0), new DateOnly(2026, 12, 10)),
        new(3, "", -1.0, 0, 0m, new DateTime(2026, 12, 31, 23, 59, 59), new DateOnly(2026, 1, 1)),
        new(4, null, 0.5, 1, 0.0001m, new DateTime(2026, 12, 10, 9, 0, 0), new DateOnly(2026, 3, 31)),
        new(5, "日本語テキスト", 10.0, 1000, 3m, new DateTime(2027, 1, 1, 0, 0, 0), new DateOnly(2026, 4, 1)),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>TRIM, LTRIM and RTRIM cut spaces, and TRIM's SQL form cuts any of a set of code points.</summary>
    [Fact]
    public async Task The_trims_cut_code_points_from_either_end()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(
                R(1, "héllo", "héllo  ", "  héllo", "  héllo  ", "  héllo  ", "  héllo  "),
                R(2, "xxabcxy", "xxabcxy", "xxabcxy", "abc", "abcxy", "xxabc"),
                R(3, "", "", "", "", "", ""),
                R(4, null, null, null, null, null, null),
                R(5, "日本語テキスト", "日本語テキスト", "日本語テキスト", "本語テキスト", "日本語テキスト", "日本語テキスト")),
            await RowsAsync(engine,
                "SELECT Id, TRIM(Text), LTRIM(Text), RTRIM(Text), TRIM(BOTH 'xy日語' FROM Text), "
                + "TRIM(LEADING 'x' FROM Text), TRIM(TRAILING 'xy' FROM Text) FROM words ORDER BY Id"));
    }

    /// <summary>POSITION counts code points from 1, answers 0 where the needle is absent, and 1 for an empty needle.</summary>
    [Fact]
    public async Task Position_counts_code_points()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(R(1, 5, 1, 0), R(2, 0, 1, 0), R(3, 0, 1, 0), R(4, null, null, null), R(5, 0, 1, 4)),
            await RowsAsync(engine, "SELECT Id, POSITION('l' IN Text), POSITION('' IN Text), POSITION('テ' IN Text) FROM words ORDER BY Id"));
    }

    /// <summary>REPLACE replaces every occurrence, left to right, and leaves the value as it is for an empty search.</summary>
    [Fact]
    public async Task Replace_replaces_every_occurrence()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(
                R(1, "  héllo  ", "  héllo  ", "  héLLo  "),
                R(2, "ZZabcZy", "xabcxy", "xxabcxy"),
                R(3, "", "", ""),
                R(4, null, null, null),
                R(5, "日本語テキスト", "日本語テキスト", "日本語テキスト")),
            await RowsAsync(engine,
                "SELECT Id, REPLACE(Text, 'x', 'Z'), REPLACE(Text, 'xx', 'x'), REPLACE(Text, 'l', 'L') FROM words ORDER BY Id"));
        Assert.Equal(
            Rows(R(1, "  héllo  "), R(2, "xxabcxy")),
            await RowsAsync(engine, "SELECT Id, REPLACE(Text, Text || 'q', 'Z') FROM words WHERE Id < 3 ORDER BY Id"));
    }

    /// <summary>STARTS_WITH and ENDS_WITH compare code point for code point, and an empty affix is true.</summary>
    [Fact]
    public async Task Starts_with_and_ends_with_compare_code_points()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(
                R(1, false, true, false, false),
                R(2, true, true, true, false),
                R(3, false, true, false, false),
                R(4, null, null, null, null),
                R(5, false, true, false, true)),
            await RowsAsync(engine,
                "SELECT Id, STARTS_WITH(Text, 'xx'), STARTS_WITH(Text, ''), ENDS_WITH(Text, 'xy'), ENDS_WITH(Text, 'ト') "
                + "FROM words ORDER BY Id"));
    }

    /// <summary>POWER, SQRT, LN, LOG10 and EXP give FP64, as IEEE 754 does: a zero's log is minus infinity, a negative's NaN.</summary>
    [Fact]
    public async Task The_number_functions_follow_ieee_754()
    {
        await using var engine = await EngineAsync();

        var expected = Words.Select(w => new object?[]
        {
            w.Id, Math.Pow(w.X, 2), Math.Sqrt(w.X), Math.Log(w.X), Math.Log10(w.N), Math.Exp(w.X), Math.Pow(w.N, 2), Math.Log((double)w.D),
        });
        Assert.Equal(
            expected.ToList(),
            await RowsAsync(engine, "SELECT Id, POWER(X, 2), SQRT(X), LN(X), LOG10(N), EXP(X), POWER(N, 2), LN(D) FROM words ORDER BY Id"));
    }

    /// <summary>SIGN is one, zero or minus one in its operand's own type.</summary>
    [Fact]
    public async Task Sign_keeps_its_operands_type()
    {
        await using var engine = await EngineAsync();

        Assert.Equal(
            Rows(R(1, 1L, 1d, 1m), R(2, -1L, 0d, -1m), R(3, 0L, -1d, 0m), R(4, 1L, 1d, 1m), R(5, 1L, 1d, 1m)),
            await RowsAsync(engine, "SELECT Id, SIGN(N), SIGN(X), SIGN(D) FROM words ORDER BY Id"));
    }

    /// <summary>CEIL to a unit leaves a value on a boundary where it is, and moves any other up to the next.</summary>
    [Fact]
    public async Task Ceil_to_a_unit_moves_up_to_the_next_boundary()
    {
        await using var engine = await EngineAsync();
        var newYear = new DateTime(2027, 1, 1);

        Assert.Equal(
            Rows(
                R(1, new DateTime(2026, 12, 10, 10, 0, 0), new DateTime(2026, 12, 11), newYear, new DateOnly(2026, 12, 1)),
                R(2, new DateTime(2026, 12, 10), new DateTime(2026, 12, 10), newYear, new DateOnly(2027, 1, 1)),
                R(3, newYear, newYear, newYear, new DateOnly(2026, 1, 1)),
                R(4, new DateTime(2026, 12, 10, 9, 0, 0), new DateTime(2026, 12, 11), newYear, new DateOnly(2026, 4, 1)),
                R(5, newYear, newYear, newYear, new DateOnly(2026, 4, 1))),
            await RowsAsync(engine,
                "SELECT Id, CEIL(At TO HOUR), CEIL(At TO DAY), CEIL(At TO QUARTER), CEIL(Day TO MONTH) FROM words ORDER BY Id"));
    }

    private static object?[] R(params object?[] values) => values;

    private static List<object?[]> Rows(params object?[][] rows) => [.. rows];

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("mem").AddTable("words", Words, t => t.UniqueKey(w => w.Id)).Build();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    private static async Task<List<object?[]>> RowsAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var rows = new List<object?[]>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        return rows;
    }
}
