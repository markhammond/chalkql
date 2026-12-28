using System.Globalization;
using Chalk.Arrow;
using Chalk.Client;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// An operand is evaluated only for the rows its guard leaves to it: an <c>AND</c>'s or an
/// <c>OR</c>'s later operand for the rows the earlier ones left undecided, a <c>CASE</c>'s later
/// condition for the rows no earlier one took. Each case runs on both executors.
/// </summary>
/// <remarks>
/// The vectorised executor skipped a later operand only once every row was decided, and evaluated
/// every <c>CASE</c> condition over every row, so a guard as plain as <c>Divisor &lt;&gt; 0 AND 10 /
/// Divisor &gt; 2</c> divided by zero.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class GuardedOperandTests(SharedSidecar sidecar)
{
    private sealed record Item(int Id, string Code, int Divisor);

    private static readonly Item[] Items = [new(1, "42", 2), new(2, "X", 0), new(3, "7", 5)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<ExecutionEngine> Engines => new() { ExecutionEngine.Vectorised, ExecutionEngine.Reference };

    /// <summary>An <c>AND</c>'s later operand divides no row its earlier operand turned away.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task An_and_guards_its_later_operand(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(executor);

        var rows = await RowsAsync(
            engine, "SELECT Id, Divisor <> 0 AND 10 / Divisor > 2 FROM s.items ORDER BY Id");

        Assert.Equal([true, false, false], rows.Select(r => (bool?)r[1]));
    }

    /// <summary>And an <c>OR</c>'s, for the rows its earlier operand did not already answer.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task An_or_guards_its_later_operand(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(executor);

        var rows = await RowsAsync(
            engine, "SELECT Id, Divisor = 0 OR 10 / Divisor > 2 FROM s.items ORDER BY Id");

        Assert.Equal([true, true, false], rows.Select(r => (bool?)r[1]));
    }

    /// <summary>A <c>CASE</c>'s later condition is evaluated for no row an earlier one took.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_later_case_condition_is_guarded_by_the_earlier_ones(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(executor);

        var rows = await RowsAsync(
            engine,
            "SELECT Id, CASE WHEN Divisor = 0 THEN 0 WHEN 10 / Divisor > 2 THEN 1 ELSE 2 END FROM s.items ORDER BY Id");

        Assert.Equal([1, 0, 2], rows.Select(r => Convert.ToInt32(r[1], CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// A value worked out once for the statement leaves the guard in place for what stands beside it:
    /// the rows the guard turned away were let back in after it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task A_guard_holds_after_a_value_worked_out_once(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(executor);

        foreach (var guarded in new[]
        {
            "CASE WHEN Divisor <> 0 THEN CHAR_LENGTH(CAST(@p AS VARCHAR)) + 10 / Divisor ELSE 0 END",
            "CASE WHEN Divisor = 0 THEN 0 ELSE CHAR_LENGTH(CAST(@p AS VARCHAR)) + 10 / Divisor END",
            "CASE WHEN Divisor = 0 THEN 0 WHEN CHAR_LENGTH(CAST(@p AS VARCHAR)) + 10 / Divisor > 0 THEN CHAR_LENGTH(CAST(@p AS VARCHAR)) + 10 / Divisor END",
        })
        {
            var rows = await RowsAsync(engine, $"SELECT Id, {guarded} FROM s.items ORDER BY Id", "abc");
            Assert.Equal([8, 0, 5], rows.Select(r => Convert.ToInt32(r[1], CultureInfo.InvariantCulture)));
        }

        var kept = await RowsAsync(
            engine, "SELECT Id FROM s.items WHERE Divisor <> 0 AND CHAR_LENGTH(CAST(@p AS VARCHAR)) + 10 / Divisor > 5 ORDER BY Id", "abc");
        Assert.Equal([1], kept.Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// An aggregate's argument is evaluated for no row its <c>CASE</c> or its <c>FILTER</c> leaves out.
    /// The first was planned as the second, whose argument was evaluated for every row.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task An_aggregate_guards_its_argument(ExecutionEngine executor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(executor);

        foreach (var (aggregate, expected) in new (string, object?)[]
        {
            ("SUM(CASE WHEN Divisor <> 0 THEN 10 / Divisor END)", 7L),
            ("SUM(CASE WHEN Divisor <> 0 THEN 10 / Divisor ELSE NULL END)", 7L),
            ("SUM(CASE WHEN Divisor = 0 THEN NULL ELSE 10 / Divisor END)", 7L),
            ("MAX(CASE WHEN Code <> 'X' THEN CAST(Code AS INTEGER) END)", 42L),
            ("COUNT(CASE WHEN Divisor <> 0 THEN 10 / Divisor END)", 2L),
            ("SUM(10 / Divisor) FILTER (WHERE Divisor <> 0)", 7L),
            ("MIN(CAST(Code AS INTEGER)) FILTER (WHERE Code <> 'X')", 7L),
            ("SUM(DISTINCT 10 / Divisor) FILTER (WHERE Divisor <> 0)", 7L),
            ("COUNT(10 / Divisor) FILTER (WHERE Divisor <> 0)", 2L),
            ("SUM(10 / Divisor) FILTER (WHERE Divisor > 100)", null),
        })
        {
            foreach (var (sql, column) in new[]
            {
                ($"SELECT {aggregate} FROM s.items", 0),
                ($"SELECT {aggregate}, SUM(Divisor), COUNT(*) FROM s.items", 0),
                ($"SELECT 1 + 0 * Id AS one, {aggregate} FROM s.items GROUP BY 1 + 0 * Id", 1),
                ($"SELECT one, {aggregate} FROM (SELECT *, 1 + 0 * Id AS one FROM s.items) i GROUP BY ROLLUP (one)", 1),
            })
            {
                if (sql.Contains("DISTINCT", StringComparison.Ordinal) && sql.Contains("ROLLUP", StringComparison.Ordinal))
                {
                    continue; // refused, whatever its argument
                }

                var rows = await RowsAsync(engine, sql);
                Assert.NotEmpty(rows);
                Assert.All(rows, row => Assert.Equal(
                    expected, row[column] is null ? null : Convert.ToInt64(row[column], CultureInfo.InvariantCulture)));
            }
        }
    }

    private async Task<ChalkEngine> EngineAsync(ExecutionEngine executor) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "guarded-operands",
            Sources =
            [
                new PocoSourceBuilder("s", "s")
                    .AddTable("items", Items, t => t.UniqueKey(x => x.Id))
                    .Build(),
            ],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = executor },
        }, Ct);

    private static async Task<List<object?[]>> RowsAsync(ChalkEngine engine, string sql, params object?[] values)
    {
        var rows = new List<object?[]>();
        await using var execution = await engine.ExecuteAsync(await engine.PrepareAsync(sql, ct: Ct), values, ct: Ct);
        await foreach (var batch in execution.Batches.WithCancellation(Ct))
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        return rows;
    }
}
