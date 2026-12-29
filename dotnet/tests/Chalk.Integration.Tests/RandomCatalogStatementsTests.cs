using System.Collections.Concurrent;

namespace Chalk.Integration.Tests;

/// <summary>
/// The rule <see cref="CatalogsAskedApartTests"/> keeps, over statements nobody chose, and their rows,
/// which must be those of the same databases in one catalog. The seeds are fixed, so every run is the
/// same; <see cref="CatalogSweep"/> says how to try more statements, or other seeds.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class RandomCatalogStatementsTests(SharedSidecar sidecar)
{
    private static readonly int[] Seeds = CatalogSweep.Seeds is { Length: > 0 } asked ? asked : CatalogSweep.Whole ? [3, 23, 40, 44] : [3, 23];

    private static readonly int StatementsEach = CatalogSweep.Whole ? 40 : 8;

    private static readonly HashSet<string> Varied = new(StringComparer.Ordinal)
    {
        "vast row counts", "no keys", "in memory, in order", "held to one value", "masks the key", "one tenant",
    };

    private static readonly HashSet<string> VariedInASweep = new(StringComparer.Ordinal)
    {
        "other rows", "no rows", "vast row counts", "tiny row counts", "no keys", "more keys", "nothing required",
        "in memory, in order", "no policy", "held to one value", "admits no row", "admits no row it can show",
        "hides the key", "masks the key", "one tenant", "no tenant", "tenants too many to write out", "one city",
        "reads and nothing else", "dear to ask",
    };

    /// <summary>The variations whose rows are compared too.</summary>
    private static readonly HashSet<string> VariedRows = new(StringComparer.Ordinal)
    {
        "held to one value", "admits no row", "masks the key", "one tenant",
    };

    /// <summary>
    /// What one catalog refuses as well, of <c>MAX(label) OVER (PARTITION BY label)</c> with <c>label</c> held
    /// to one value, and of an <c>INTERSECT</c> or <c>EXCEPT</c> of a column that may be NULL and one that may
    /// not. It can show here alone, as every column of the one catalog may be NULL.
    /// </summary>
    private static readonly string[] AlsoInOne = ["Expected identity mapping", "every SetOp input has the output row type"];

    private static CatalogWorld World
    {
        get
        {
            var world = new CatalogWorld();
            return world with { Db = Small(world.Db), Other = Small(world.Other) };

            static WorldDatabase Small(WorldDatabase database) =>
                database with { Script = database.Script.Replace("i < 4000", "i < 12", StringComparison.Ordinal) };
        }
    }

    [Fact]
    public async Task No_catalog_is_asked_otherwise_because_of_another_and_the_rows_are_those_of_one_catalog()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        string[] statements =
        [
            .. Seeds.Select(seed => new CatalogStatementWriter(new Random(seed)))
                .SelectMany(writer => Enumerable.Range(0, StatementsEach).Select(_ => writer.Statement()))
                .Distinct(),
        ];
        var wrong = new ConcurrentQueue<string>();
        int compared = 0, rows = 0;

        async Task<Dictionary<string, WorldAnswer>> AskAsync(CatalogWorld world, string name, bool withRows)
        {
            var answers = new Dictionary<string, WorldAnswer>();
            await using var apart = await world.StartAsync(sidecar.CreatePlanner());
            await using var one = withRows ? await (world.Loosened() with { Apart = false }).StartAsync(sidecar.CreatePlanner()) : null;
            foreach (var sql in statements)
            {
                var answer = answers[sql] = await apart.AskAsync(sql);
                if (answer.Refused is not null && answer.Asked.Values.Any(queries => queries.Length > 0))
                {
                    wrong.Enqueue($"{name}: refused, and yet asked\n    {sql}\n    {answer.Refused.Message}");
                }

                if (one is null)
                {
                    continue;
                }

                var expected = await one.AskAsync(sql);
                if (expected.Refused is null && answer.Refused is not null && !AlsoInOne.Any(answer.Refused.Message.Contains))
                {
                    wrong.Enqueue($"{name}: refused, and not in one catalog\n    {sql}\n    {answer.Refused.Message}");
                }

                if (expected.Refused is null && answer.Refused is null)
                {
                    Interlocked.Increment(ref rows);
                    if (!answer.Rows.SequenceEqual(expected.Rows))
                    {
                        wrong.Enqueue($"{name}: other rows\n    {sql}\n    gave {string.Join(" ; ", answer.Rows.Take(20))}\n    not  {string.Join(" ; ", expected.Rows.Take(20))}");
                    }
                }
            }

            return answers;
        }

        var before = await AskAsync(World, "unchanged", withRows: true);
        await Parallel.ForEachAsync(
            CatalogsAskedApartTests.Variations.Where(v => (CatalogSweep.Whole ? VariedInASweep : Varied).Contains(v.Name)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (variation, _) =>
            {
                var name = $"{variation.Name} of {variation.Of}";
                var after = await AskAsync(variation.Change(World), name, VariedRows.Contains(variation.Name));
                foreach (var sql in statements.Where(sql => before[sql].Refused is null && after[sql].Refused is null))
                {
                    foreach (var (database, queries) in after[sql].Asked.Where(a => a.Key != variation.Of))
                    {
                        Interlocked.Increment(ref compared);
                        if (queries != before[sql].Asked[database])
                        {
                            wrong.Enqueue($"{name}: changed what {database} is asked\n    {sql}\n    from {before[sql].Asked[database]}\n    to   {queries}");
                        }
                    }
                }
            });

        TestContext.Current.TestOutputHelper?.WriteLine($"{statements.Length} statements, {compared} queries compared, {rows} answers");
        Assert.True(wrong.IsEmpty, $"{wrong.Count} of {compared} and {rows}\n" + string.Join('\n', wrong.Take(20)));
        Assert.True(compared > statements.Length * 10 && rows > statements.Length, $"only {compared} and {rows}");
    }
}
