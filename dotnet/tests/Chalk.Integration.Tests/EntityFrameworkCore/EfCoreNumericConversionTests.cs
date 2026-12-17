using System.Globalization;
using System.Linq.Expressions;
using System.Text;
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

    // 0.15, 0.3 and -0.45 lie just off their decimal: C# rounds them to digits by scaling first, ChalkQL by their
    // exact value.
    private static readonly double[] Scores = [1.5, -1.5, 2.5, -2.5, 0.5, -0.5, 0.49999999999999994, 3, 0.15, 0.3, -0.45];

    private static IReadOnlyList<Trade> Rows { get; } =
        [.. AdoNetDesk.Trades(Prices.Length).Select((t, i) => t with { Price = Prices[i], Score = Scores[i] })];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// An expression, and whether the provider translates it. One it translates must answer as C# does in a
    /// filter; one it does not is refused in a filter, and C# evaluates it in a projection.
    /// </summary>
    private sealed record Probe(string Name, bool Translated, Expression<Func<Trade, long>> Value);

    /// <summary>
    /// The provider translates a conversion or a rounding only where ChalkQL answers as C# does (D388, F350):
    /// an explicit conversion to an integer as <c>CAST(TRUNCATE(x) AS …)</c>, since C# truncates; a double's
    /// <c>Math.Round</c> to even and a decimal's away from zero as <c>ROUND</c>; towards zero as
    /// <c>TRUNCATE</c>. A decimal's rounding to even, and a double's away from zero, have no ChalkQL spelling.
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
        new("(long)(Math.Round(double, 1) * 10)", false, t => (long)(Math.Round(t.Score, 1) * 10)),
        new("(long)(Math.Round(double, 1, MidpointRounding.ToZero) * 10)", false, t => (long)(Math.Round(t.Score, 1, MidpointRounding.ToZero) * 10)),
        new("(long)(Math.Round(decimal, 1, MidpointRounding.ToZero) * 10)", true, t => (long)(Math.Round(t.Price, 1, MidpointRounding.ToZero) * 10)),
        new("(long)Math.Round(double, 0)", true, t => (long)Math.Round(t.Score, 0)),
        new("(long)Math.Truncate(decimal)", true, t => (long)Math.Truncate(t.Price)),
        new("(long)Math.Truncate(double)", true, t => (long)Math.Truncate(t.Score)),
        new("(long)decimal.Truncate(decimal)", true, t => (long)decimal.Truncate(t.Price)),
        new("(long)Math.Floor(decimal)", true, t => (long)Math.Floor(t.Price)),
        new("(long)Math.Ceiling(double)", true, t => (long)Math.Ceiling(t.Score)),
    ];

    /// <summary>
    /// Every probe, in a filter and in a projection, against LINQ to objects: none answers otherwise than
    /// C#, and each the provider translates is translated, each it does not is refused in a filter. The
    /// report is written to <c>corpus/conformance/ef-core-numeric-conversions.txt</c>.
    /// </summary>
    [Fact]
    public async Task Each_conversion_reads_as_linq_to_objects_or_is_not_translated()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, Rows);
        await using var db = EfCoreQueryTests.Context(desk);

        var report = new StringBuilder()
            .Append("EF Core numeric conversions over ChalkQL, against LINQ to objects\n")
            .Append("decimals: ").Append(string.Join(", ", Prices.Select(p => p.ToString(CultureInfo.InvariantCulture))))
            .Append("\ndoubles:  ").Append(string.Join(", ", Scores.Select(s => s.ToString("R", CultureInfo.InvariantCulture))))
            .Append("\n\n");
        var failures = new List<string>();

        foreach (var probe in Probes)
        {
            var compiled = probe.Value.Compile();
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
                    var want = Rows.AsQueryable().Where(predicate).Select(t => t.Id).Order().ToList();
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
            var filterAsExpected = probe.Translated
                ? filter == "agrees"
                : filter.StartsWith("REFUSED", StringComparison.Ordinal);
            if (!filterAsExpected || projection != "agrees")
            {
                failures.Add(probe.Name);
            }
        }

        report.Append("\nnot as expected: ").Append(failures.Count == 0 ? "none" : string.Join(", ", failures)).Append('\n');
        await File.WriteAllTextAsync(
            Path.Combine(RepoLayout.Corpus.FullName, "conformance", "ef-core-numeric-conversions.txt"), report.ToString(), Ct);
        Assert.True(failures.Count == 0, report.ToString());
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
