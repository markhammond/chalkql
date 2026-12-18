using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Chalk.Client;
using Chalk.Integration.Tests.Data;
using Chalk.TestKit;
using Microsoft.EntityFrameworkCore;
using Trade = Chalk.Integration.Tests.Data.Trade;

namespace Chalk.Integration.Tests.EntityFrameworkCore;

/// <summary>
/// C#'s numeric conversions and rounding through the EF Core provider, against LINQ to objects over the
/// same rows: a decimal and a double at every midpoint a rounding rule could disagree on — halves either
/// side of zero, and the double just below one half.
/// </summary>
/// <remarks>
/// C# truncates an explicit conversion to an integer (<c>(int)1.5m</c> is 1), rounds <c>Math.Round</c> and
/// <c>Convert.ToInt32</c> to even (<c>Math.Round(2.5m)</c> is 2), and <c>Math.Truncate</c>,
/// <c>Math.Floor</c> and <c>Math.Ceiling</c> are directed. Each expression is asked twice: in a filter,
/// which EF Core must translate, and in a projection, which it may evaluate on the client. The report names
/// the SQL each was sent as.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class EfCoreNumericConversionTests(SharedSidecar sidecar)
{
    private static readonly decimal[] Prices = [1.5m, -1.5m, 2.5m, -2.5m, 0.5m, -0.5m, 0.4999m, 3m, 0.15m, 0.3m, -0.45m];

    // 0.15, 0.3 and -0.45 lie just off their decimal: .NET 10 rounds them to digits by scaling first, .NET 11 and
    // ChalkQL by their exact value.
    private static readonly double[] Scores = [1.5, -1.5, 2.5, -2.5, 0.5, -0.5, 0.49999999999999994, 3, 0.15, 0.3, -0.45];

    private static IReadOnlyList<Trade> Rows { get; } =
        [.. AdoNetDesk.Trades(Prices.Length).Select((t, i) => t with { Price = Prices[i], Score = Scores[i] })];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// An expression, and whether the provider translates it. One it translates must answer as C# does in a
    /// filter; one it does not is refused in a filter, and C# evaluates it in a projection. A double's or a float's
    /// rounding to digits (<paramref name="RoundsToDigits"/>) is translated as it says with exact rounding, and on a
    /// runtime that rounds exactly; without either, C# scales it, and it is not.
    /// </summary>
    private sealed record Probe(string Name, bool Translated, Expression<Func<Trade, long>> Value, bool RoundsToDigits = false);

    /// <summary>
    /// The provider translates a conversion or a rounding only where ChalkQL answers as C# does (D388, F350):
    /// an explicit conversion to an integer as <c>CAST(TRUNCATE(x) AS …)</c>, since C# truncates; a double's
    /// <c>Math.Round</c> to even and a decimal's away from zero as <c>ROUND</c>; towards zero as
    /// <c>TRUNCATE</c>. A decimal's rounding to even, and a double's away from zero, have no ChalkQL spelling. A
    /// double's to digits answers as .NET 11 does, with exact rounding (<c>UseChalkExactRounding</c>, on by default).
    /// </summary>
    private static readonly Probe[] Probes =
    [
        new("(int)decimal", true, t => (int)t.Price),
        new("(long)decimal", true, t => (long)t.Price),
        new("(int)double", true, t => (int)t.Score),
        new("(long)double", true, t => (long)t.Score),
        new("Convert.ToInt32(decimal)", false, t => Convert.ToInt32(t.Price)),
        new("Convert.ToInt32(double)", false, t => Convert.ToInt32(t.Score)),
        new("(long)Math.Round(decimal)", false, t => (long)Math.Round(t.Price)),
        new("(long)Math.Round(double)", true, t => (long)Math.Round(t.Score)),
        new("(long)Math.Round(decimal, MidpointRounding.AwayFromZero)", true, t => (long)Math.Round(t.Price, MidpointRounding.AwayFromZero)),
        new("(long)Math.Round(double, MidpointRounding.AwayFromZero)", false, t => (long)Math.Round(t.Score, MidpointRounding.AwayFromZero)),
        new("(long)Math.Round(decimal, MidpointRounding.ToZero)", true, t => (long)Math.Round(t.Price, MidpointRounding.ToZero)),
        new("(long)(Math.Round(decimal, 1, MidpointRounding.AwayFromZero) * 10)", true, t => (long)(Math.Round(t.Price, 1, MidpointRounding.AwayFromZero) * 10)),
        new("(long)(Math.Round(decimal, 1) * 10)", false, t => (long)(Math.Round(t.Price, 1) * 10)),
        new("(long)(Math.Round(double, 1) * 10)", true, t => (long)(Math.Round(t.Score, 1) * 10), RoundsToDigits: true),
        new("(long)(Math.Round(double, 1, MidpointRounding.ToZero) * 10)", true, t => (long)(Math.Round(t.Score, 1, MidpointRounding.ToZero) * 10), RoundsToDigits: true),
        new("(long)(Math.Round(double, 1, MidpointRounding.AwayFromZero) * 10)", false, t => (long)(Math.Round(t.Score, 1, MidpointRounding.AwayFromZero) * 10), RoundsToDigits: true),
        new("(long)(double.Round(double, 1) * 10)", true, t => (long)(double.Round(t.Score, 1) * 10), RoundsToDigits: true),
        new("(long)(MathF.Round((float)double, 1) * 10)", true, t => (long)(MathF.Round((float)t.Score, 1) * 10), RoundsToDigits: true),
        new("(long)(Math.Round(decimal, 1, MidpointRounding.ToZero) * 10)", true, t => (long)(Math.Round(t.Price, 1, MidpointRounding.ToZero) * 10)),
        new("(long)Math.Round(double, 0)", true, t => (long)Math.Round(t.Score, 0)),
        new("(long)Math.Truncate(decimal)", true, t => (long)Math.Truncate(t.Price)),
        new("(long)Math.Truncate(double)", true, t => (long)Math.Truncate(t.Score)),
        new("(long)decimal.Truncate(decimal)", true, t => (long)decimal.Truncate(t.Price)),
        new("(long)Math.Floor(decimal)", true, t => (long)Math.Floor(t.Price)),
        new("(long)Math.Ceiling(double)", true, t => (long)Math.Ceiling(t.Score)),
    ];

    /// <summary>
    /// Every probe, in a filter and in a projection, against LINQ to objects as .NET 11 answers it, a double's
    /// rounding to digits by its exact value (<see cref="ChalkMath"/>): none answers otherwise, and each the
    /// provider translates is translated, each it does not is refused in a filter. The report is written to
    /// <c>corpus/conformance/ef-core-numeric-conversions.txt</c>.
    /// </summary>
    [Fact]
    public Task Each_conversion_reads_as_dotnet_11_answers_it_or_is_not_translated() =>
        CheckAsync(exactRounding: true, "ef-core-numeric-conversions.txt");

    /// <summary>
    /// The same with <c>UseChalkExactRounding(false)</c>, against LINQ to objects on this runtime: on .NET 10 a
    /// double's rounding to digits is not translated, and C# answers it in a projection with the runtime's own
    /// <c>Math.Round</c>. Written to <c>corpus/conformance/ef-core-numeric-conversions-runtime-rounding.txt</c>.
    /// </summary>
    [Fact]
    public Task Without_exact_rounding_each_conversion_reads_as_this_runtime_answers_it_or_is_not_translated() =>
        CheckAsync(exactRounding: false, "ef-core-numeric-conversions-runtime-rounding.txt");

    /// <summary>
    /// A rounding to digits of a value that reads no column, which EF Core would compute with the runtime's own
    /// <c>Math.Round</c> as it reads the query: with exact rounding, C# computes it with <see cref="ChalkMath"/>, a
    /// captured value as each command runs, in any mode, so the answers are .NET 11's. 655.925 is
    /// 655.92499999999995…, 655.935 is 655.93499999999994…, and 0.15 is 0.14999999999999999….
    /// </summary>
    [Fact]
    public async Task A_rounding_that_reads_no_column_is_exact_as_each_command_runs()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, Rows);
        await using var db = EfCoreQueryTests.Context(desk);
        var first = Rows[0].Id;

        var price = 655.925;
        Assert.Equal(Rows.Count, await db.Trades.CountAsync(t => Math.Round(price, 2, MidpointRounding.AwayFromZero) == 655.92, Ct));
        price = 655.935;
        Assert.Equal(Rows.Count, await db.Trades.CountAsync(t => Math.Round(price, 2, MidpointRounding.AwayFromZero) == 655.93, Ct));
        Assert.Contains(
            "@chalk_round_",
            db.Trades.Where(t => Math.Round(price, 2, MidpointRounding.AwayFromZero) == t.Score).ToQueryString(),
            StringComparison.Ordinal);

        var score = 0.15;
        Assert.Equal(0.1, await db.Trades.Where(t => t.Id == first).Select(t => Math.Round(score, 1)).SingleAsync(Ct));
        Assert.Equal(Rows.Count, await db.Trades.CountAsync(t => Math.Round(0.3, 1, MidpointRounding.ToZero) == 0.2, Ct));
        Assert.Equal(0.1, await db.Trades.Where(t => t.Id == first).Select(t => Math.Round(0.15, 1)).SingleAsync(Ct));

        // Without it, EF Core computes the value with the runtime's Math.Round: on .NET 10, scaled.
        await using var scaled = Context(desk, exactRounding: false);
        Assert.Equal(
            Math.Round(score, 1),
            await scaled.Trades.Where(t => t.Id == first).Select(t => Math.Round(score, 1)).SingleAsync(Ct));
        price = 655.925;
        Assert.Equal(
            ChalkMath.RuntimeRoundsExactly ? Rows.Count : 0,
            await scaled.Trades.CountAsync(t => Math.Round(price, 2, MidpointRounding.AwayFromZero) == 655.92, Ct));
    }

    /// <summary>
    /// A rounding ChalkQL cannot be sent, a double's away from zero over a column, is refused in a filter saying
    /// why: the query EF Core prints has <c>ChalkMath.Round</c> where the code has <c>Math.Round</c>.
    /// </summary>
    [Fact]
    public async Task A_rounding_chalkql_cannot_be_sent_is_refused_saying_why()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(ChalkMath.RuntimeRoundsExactly, "Math.Round is not replaced on a runtime that rounds exactly.");
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, Rows);
        await using var db = EfCoreQueryTests.Context(desk);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Trades.Where(t => Math.Round(t.Score, 1, MidpointRounding.AwayFromZero) == 0.2).ToListAsync(Ct));
        Assert.Contains("ChalkMath.Round stands for the query's Math.Round", refused.Message, StringComparison.Ordinal);
        Assert.Contains("use MidpointRounding.ToEven or MidpointRounding.ToZero", refused.Message, StringComparison.Ordinal);

        var negative = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Trades.Where(t => Math.Round(t.Score, -1) == 0).ToListAsync(Ct));
        Assert.Contains("a negative number of digits, which Math.Round refuses", negative.Message, StringComparison.Ordinal);
    }

    private static TradesContext Context(AdoNetDesk desk, bool exactRounding) =>
        new(new DbContextOptionsBuilder<TradesContext>().UseChalk(desk.DataSource).UseChalkExactRounding(exactRounding).Options);

    private async Task CheckAsync(bool exactRounding, string reportName)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, Rows);
        await using var db = Context(desk, exactRounding);

        var report = new StringBuilder()
            .Append("EF Core numeric conversions over ChalkQL, against LINQ to objects\n")
            .Append("decimals: ").Append(string.Join(", ", Prices.Select(p => p.ToString(CultureInfo.InvariantCulture))))
            .Append("\ndoubles:  ").Append(string.Join(", ", Scores.Select(s => s.ToString("R", CultureInfo.InvariantCulture))))
            .Append("\n\n");
        var failures = new List<string>();

        foreach (var probe in Probes)
        {
            // What C# answers: .NET 11's rounding with exact rounding, this runtime's without it.
            var oracle = exactRounding ? (Expression<Func<Trade, long>>)new AsDotnet11().Visit(probe.Value) : probe.Value;
            var translated = probe.Translated
                && (exactRounding || ChalkMath.RuntimeRoundsExactly || !probe.RoundsToDigits);
            var compiled = oracle.Compile();
            var expected = Rows.OrderBy(t => t.Id).Select(t => compiled(t)).ToList();

            var projection = await Outcome(async () =>
            {
                var read = await db.Trades.OrderBy(t => t.Id).Select(probe.Value).ToListAsync(Ct);
                return read.SequenceEqual(expected)
                    ? "agrees"
                    : $"DIFFERS: read [{string.Join(", ", read)}], C# [{string.Join(", ", expected)}]";
            });

            var filter = await Outcome(async () =>
            {
                var wrong = new List<string>();
                foreach (var k in expected.Distinct().Order())
                {
                    var target = k;
                    var predicate = Expression.Lambda<Func<Trade, bool>>(
                        Expression.Equal(probe.Value.Body, Expression.Constant(target)), probe.Value.Parameters);
                    var answer = Expression.Lambda<Func<Trade, bool>>(
                        Expression.Equal(oracle.Body, Expression.Constant(target)), oracle.Parameters);
                    var want = Rows.AsQueryable().Where(answer).Select(t => t.Id).Order().ToList();
                    var got = await db.Trades.Where(predicate).Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct);
                    if (!want.SequenceEqual(got))
                    {
                        wrong.Add($"= {target}: read ids [{string.Join(", ", got)}], C# [{string.Join(", ", want)}]");
                    }
                }

                return wrong.Count == 0 ? "agrees" : "DIFFERS: " + string.Join("; ", wrong);
            });

            var sql = await Outcome(() => Task.FromResult(
                db.Trades.Where(Expression.Lambda<Func<Trade, bool>>(
                    Expression.Equal(probe.Value.Body, Expression.Constant(1L)), probe.Value.Parameters))
                    .Select(t => t.Id).ToQueryString().ReplaceLineEndings(" ")));

            report.Append(probe.Name).Append('\n')
                .Append("  filter:     ").Append(filter).Append('\n')
                .Append("  projection: ").Append(projection).Append('\n')
                .Append("  filter SQL: ").Append(sql).Append('\n');
            var filterAsExpected = translated
                ? filter == "agrees"
                : filter.StartsWith("REFUSED", StringComparison.Ordinal);
            if (!filterAsExpected || projection != "agrees")
            {
                failures.Add(probe.Name);
            }
        }

        report.Append("\nnot as expected: ").Append(failures.Count == 0 ? "none" : string.Join(", ", failures)).Append('\n');
        await File.WriteAllTextAsync(Path.Combine(RepoLayout.Corpus.FullName, "conformance", reportName), report.ToString(), Ct);
        Assert.True(failures.Count == 0, report.ToString());
    }

    /// <summary>
    /// An expression as .NET 11 answers it: a double's or a float's rounding to digits on its exact value, as
    /// <see cref="ChalkMath"/>'s.
    /// </summary>
    private sealed class AsDotnet11 : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var parameters = node.Method.GetParameters();
            if (node.Method.Name != nameof(Math.Round)
                || node.Method.DeclaringType is not { } type
                || (type != typeof(Math) && type != typeof(MathF) && type != typeof(double) && type != typeof(float))
                || parameters.Length < 2
                || parameters[1].ParameterType != typeof(int)
                || parameters[0].ParameterType is var value && value != typeof(double) && value != typeof(float))
            {
                return base.VisitMethodCall(node);
            }

            var arguments = node.Arguments.Select(a => Visit(a)).ToList();
            if (arguments.Count == 2)
            {
                arguments.Add(Expression.Constant(MidpointRounding.ToEven));
            }

            return Expression.Call(
                typeof(ChalkMath).GetMethod(nameof(ChalkMath.Round), [value, typeof(int), typeof(MidpointRounding)])!, arguments);
        }
    }

    private static async Task<string> Outcome(Func<Task<string>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception failure) when (failure is InvalidOperationException or System.Data.Common.DbException)
        {
            return "REFUSED: " + failure.GetType().Name + ": " + failure.Message.ReplaceLineEndings(" ")[..Math.Min(240, failure.Message.Length)];
        }
    }
}
