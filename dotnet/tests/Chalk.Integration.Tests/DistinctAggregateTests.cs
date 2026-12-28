#pragma warning disable CHALK001

using System.Globalization;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>DISTINCT</c> in an aggregate that isn't a plain sum or count: a list, over a window or beside a separator,
/// and a host's own function. Each value counts once, or the statement is refused by name. Under both executors.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DistinctAggregateTests(SharedSidecar sidecar)
{
    private sealed record Note(int Id, string Book, int? Rank, string? Text);

    private sealed record Line(int Id, string Label);

    private static readonly Note[] Notes =
    [
        new(1, "A", 5, "b"), new(2, "A", 5, "b"), new(3, "A", null, null), new(4, "A", null, "a"),
        new(5, "B", 4, "b"), new(6, "B", 5, "b"), new(7, "B", 4, null),
    ];

    // More rows than the planner keeps a set of values for, where it would sooner join two groupings.
    private static readonly Line[] Lines = [.. Enumerable.Range(0, 100_001).Select(i => new Line(i, "cba"[i % 3].ToString()))];

    /// <summary>A call over a window, and its answer for each of the seven rows.</summary>
    public static TheoryData<string, string> Windows => new()
    {
        { "ARRAY_AGG(DISTINCT rank) OVER (ORDER BY id)", "[5] [5] [5,NULL] [5,NULL] [5,NULL,4] [5,NULL,4] [5,NULL,4]" },
        { "ARRAY_AGG(DISTINCT rank IGNORE NULLS) OVER (ORDER BY id)", "[5] [5] [5] [5] [5,4] [5,4] [5,4]" },
        { "ARRAY_AGG(rank IGNORE NULLS) OVER (ORDER BY id)", "[5] [5,5] [5,5] [5,5] [5,5,4] [5,5,4,5] [5,5,4,5,4]" },
        { "ARRAY_AGG(DISTINCT rank IGNORE NULLS) OVER (ORDER BY id ROWS CURRENT ROW)", "[5] [5] NULL NULL [4] [5] [4]" },
        { "LISTAGG(DISTINCT text, ',') OVER (ORDER BY id)", "b b b b,a b,a b,a b,a" },
        { "STRING_AGG(DISTINCT text, '+') OVER (PARTITION BY book ORDER BY id)", "b b b b+a b b b" },

        // A frame that moves gives a value back when the last row that has it leaves.
        { "ARRAY_AGG(DISTINCT rank) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING)", "[5] [5,NULL] [5,NULL] [NULL,4] [NULL,4,5] [4,5] [5,4]" },
        { "ARRAY_AGG(DISTINCT rank) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE CURRENT ROW)", "[5] [5,NULL] [5,NULL] [NULL,4] [NULL,5] [4] [5]" },

        // Each value once is as frequent as any other, and a tie goes to the least.
        { "MODE(DISTINCT rank) OVER (ORDER BY id)", "5 5 5 5 4 4 4" },
        { "MODE(rank) OVER (ORDER BY id)", "5 5 5 5 5 5 5" },

        // A count needs no sum of the values: text has none, and these would not fit one.
        { "COUNT(DISTINCT text) OVER (ORDER BY id)", "1 1 1 2 2 2 2" },
        { "COUNT(DISTINCT 9000000000000000000 - id) OVER (ORDER BY id)", "1 2 3 4 5 6 7" },

        // A host's own: worked out again for each row, moved along with the frame, and over text.
        { "row_sum(DISTINCT rank) OVER (ORDER BY id)", "5 5 5 5 9 9 9" },
        { "slide_sum(DISTINCT rank) OVER (ORDER BY id ROWS 1 PRECEDING)", "5 5 5 0 4 9 9" },
        { "slide_sum(DISTINCT rank) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE CURRENT ROW)", "0 5 5 0 0 4 5" },
        { "slide_sum(rank) OVER (ORDER BY id ROWS 1 PRECEDING)", "5 10 5 0 4 9 9" },
        { "text_bytes(DISTINCT text) OVER (ORDER BY id ROWS 1 PRECEDING)", "1 1 1 1 2 1 1" },
        { "text_bytes(DISTINCT text) OVER (PARTITION BY book)", "2 2 2 2 1 1 1" },
    };

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Over_a_window_each_value_of_the_frame_counts_once(string call, string answers) =>
        await AnswersAsync(
            $"SELECT id, {call} FROM notes ORDER BY id",
            string.Join(" ", answers.Split(' ').Select((answer, row) => $"{row + 1}:{answer}")));

    public static TheoryData<string, string> Groups => new()
    {
        { "SELECT LISTAGG(DISTINCT text, ',') WITHIN GROUP (ORDER BY text) FROM notes", "a,b" },
        { "SELECT STRING_AGG(DISTINCT text, '; ' ORDER BY text DESC) FROM notes", "b; a" },
        { "SELECT LISTAGG(DISTINCT text, ',') WITHIN GROUP (ORDER BY text) FILTER (WHERE id > 4) FROM notes", "b" },
        { "SELECT LISTAGG(DISTINCT text, ',') WITHIN GROUP (ORDER BY text), COUNT(DISTINCT rank), COUNT(*) FROM notes", "a,b:2:7" },
        { "SELECT book, LISTAGG(DISTINCT text, ',') WITHIN GROUP (ORDER BY text) FROM notes GROUP BY book ORDER BY book", "A:a,b B:b" },

        // Beside a count of pairs, which the planner answers with a join.
        { "SELECT ARRAY_AGG(DISTINCT rank ORDER BY rank DESC), COUNT(DISTINCT rank, id) FROM notes", "[5,4,NULL]:5" },

        // Over many rows, in the order of the values, and in the order each was last met.
        { "SELECT LISTAGG(DISTINCT label, ',') WITHIN GROUP (ORDER BY label DESC) FROM lines", "c,b,a" },
        { "SELECT ARRAY_AGG(DISTINCT label ORDER BY label), COUNT(DISTINCT label) FROM lines", "[a,b,c]:3" },
        { "SELECT STRING_AGG(label, ',' ORDER BY max_id DESC) FROM (SELECT label, MAX(id) AS max_id FROM lines GROUP BY label)", "b,c,a" },

        { "SELECT row_sum(DISTINCT rank), slide_sum(DISTINCT rank), text_bytes(DISTINCT text) FROM notes", "9:9:2" },
        { "SELECT row_sum(rank), slide_sum(ALL rank), text_bytes(text) FROM notes", "23:23:5" },
        { "SELECT book, row_sum(DISTINCT rank) FROM notes GROUP BY book ORDER BY book", "A:5 B:9" },
        { "SELECT row_sum(DISTINCT x => rank) FROM notes", "9" },

        // Two arguments are a pair, and no two of these are alike.
        { "SELECT weighted(DISTINCT rank, id) FROM notes", "23" },
    };

    [Theory]
    [MemberData(nameof(Groups))]
    public async Task In_a_group_each_value_counts_once(string sql, string answer) => await AnswersAsync(sql, answer);

    public static TheoryData<string, string> Refusals => new()
    {
        { "SELECT COUNT(text, rank) OVER (ORDER BY id) FROM notes", "Over a window, COUNT takes one column." },
        { "SELECT COUNT(DISTINCT text, rank) OVER (ORDER BY id) FROM notes", "Over a window, DISTINCT applies to one column." },
        { "SELECT weighted(DISTINCT rank, id) OVER (ORDER BY id) FROM notes", "Over a window, DISTINCT applies to one column." },
        { "SELECT body_sum(DISTINCT rank) FROM notes", "body_sum has a SQL body, which cannot be told to take each value once." },
        { "SELECT twice(DISTINCT rank) FROM notes", "twice has a SQL body, which cannot be told to take each value once." },
        { "SELECT half(DISTINCT rank) FROM notes", "DISTINCT/ALL not allowed with HALF function" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task What_would_be_ignored_is_refused(string sql, string message)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(new ExecutionOptions());
        var refused = await Assert.ThrowsAsync<PlanningException>(
            async () => await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken));
        Assert.Contains(message, refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    private async Task AnswersAsync(string sql, string answer)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        foreach (var options in (ExecutionOptions[])
                 [
                     new() { Engine = ExecutionEngine.Vectorised },
                     new() { Engine = ExecutionEngine.Vectorised, BatchSize = 2 },
                     new() { Engine = ExecutionEngine.Reference },
                 ])
        {
            await using var engine = await EngineAsync(options);
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: TestContext.Current.CancellationToken);
            var rows = new List<string>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(":", row.Select(Shown))));
                }
            }

            var got = string.Join(" ", rows);
            Assert.True(got == answer, $"{options.Engine} at {options.BatchSize}: {sql} answered {got} where {answer} was expected");
        }
    }

    private static string Shown(object? value) => value switch
    {
        null => "NULL",
        string text => text,
        System.Collections.IEnumerable list => "[" + string.Join(",", list.Cast<object?>().Select(Shown)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private async Task<ChalkEngine> EngineAsync(ExecutionOptions options) =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"distinct-aggregates-{options.Engine}-{options.BatchSize}",
                Planner = sidecar.CreatePlanner(),
                Execution = options,
                Functions = Register,
                Sources =
                [
                    new PocoSourceBuilder("db")
                        .NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("notes", Notes)
                        .AddTable("lines", Lines)
                        .AddFunction("row_sum", f => f.Aggregate<double, double>("x").Window().Client())
                        .AddFunction("slide_sum", f => f.Aggregate<double, double>("x").Window().Client())
                        .AddFunction("text_bytes", f => f.Aggregate<string, long>("s").Window().Client())
                        .AddFunction("weighted", f => f.Aggregate<double, double, double>("x", "w").Window().Client())
                        .AddFunction("body_sum", f => f.Aggregate<double, double>("x").Sql("SUM(x)"))
                        .AddFunction("twice", f => f.Scalar<double, double>("x").Sql("x * 2"))
                        .AddFunction("half", f => f.Scalar<double, double>("x").Strict().Client())
                        .Build(),
                ],
            },
            TestContext.Current.CancellationToken);

    private static void Register(IFunctionRegistry registry)
    {
        registry.AddAggregate("row_sum", Sum(remove: null));
        registry.AddAggregate("slide_sum", Sum(static (ref double s, double x) => s -= x));
        registry.AddAggregate("weighted", Sum(remove: null));
        registry.AddAggregate("text_bytes", new ArenaAggregateSpec<long, ReadOnlySpan<byte>, long>
        {
            Init = static (ref ArenaScope _) => 0,
            Add = static (ref long s, ReadOnlySpan<byte> v, ref ArenaScope _) => s += v.Length,
            Remove = static (ref long s, ReadOnlySpan<byte> v, ref ArenaScope _) => s -= v.Length,
            Finish = static (in long s, ref ArenaScope _) => s,
        });
        registry.AddScalar<double, double>("half", static x => x / 2);
    }

    private static AggregateSpec<double, double, double> Sum(Accumulate<double, double>? remove) => new()
    {
        Init = static () => 0,
        Add = static (ref double s, double x) => s += x,
        Remove = remove,
        Finish = static s => s,
    };
}
