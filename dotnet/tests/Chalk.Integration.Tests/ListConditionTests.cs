using System.Globalization;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A value compared with a list in process, <c>IN</c> and <c>NOT IN</c>, of literals and of parameters:
/// looked up in the list once for each row, however the condition was written, and answered as SQL answers
/// it for every type, NULLs and NaN included.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ListConditionTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly List<Sample> Samples =
        [.. Enumerable.Range(1, 400).Select(i => new Sample(
            i,
            i % 9 == 0 ? null : i % 60,
            i % 7 == 0 ? null : "s" + i % 60,
            i % 8 == 0 ? null : i % 60 + 0.25m,
            i % 6 == 0 ? null : i % 5 == 0 ? double.NaN : i % 60 + 0.5,
            i % 10 == 0 ? null : new DateOnly(2026, 1, 1).AddDays(i % 60)))];

    /// <summary>A column, the literals of a list of <c>n</c> of its values, the values, and which rows hold one.</summary>
    public static TheoryData<string, int> Columns()
    {
        var cases = new TheoryData<string, int>();
        foreach (var column in new[] { "n", "s", "d", "f", "day" })
        {
            foreach (var length in new[] { 2, 3, 19, 20, 45 })
            {
                cases.Add(column, length);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task A_list_answers_as_sql_does(string column, int length)
    {
        await using var engine = await EngineAsync();
        var (literals, values, held) = List(column, length);

        foreach (var (condition, matches) in new (string, Func<Sample, bool?>)[]
        {
            ($"{column} IN {{0}}", held),
            ($"{column} NOT IN {{0}}", row => !held(row)),
            ($"{column} NOT IN {{0}} AND id <> 5 AND id <> 7", row => row.Id is 5 or 7 ? false : !held(row)),
            ($"{column} IN {{0}} OR id = 5", row => row.Id == 5 ? true : held(row)),
        })
        {
            var expected = Samples.Where(row => matches(row) == true).Select(row => row.Id).ToList();
            var sql = "SELECT id FROM main.samples WHERE " + condition;

            var literal = await engine.PrepareAsync(string.Format(CultureInfo.InvariantCulture, sql, $"({literals})"), ct: Ct);
            Assert.Equal(expected, await IdsAsync(engine, literal, null));
            AssertLookedUp(literal.Plan, column);

            var bound = string.Format(CultureInfo.InvariantCulture, sql, "@xs");
            var hinted = await engine.PrepareAsync(bound, new { xs = values }, ct: Ct);
            Assert.Equal(expected, await IdsAsync(engine, hinted, new { xs = values }));
            AssertLookedUp(hinted.Plan, column);

            var unhinted = await engine.PrepareAsync(bound, ct: Ct);
            Assert.Equal(expected, await IdsAsync(engine, unhinted, new { xs = values }));
        }
    }

    /// <summary>
    /// A NULL in the list leaves <c>NOT IN</c> true for no row, and <c>IN</c> for the rows it was true for.
    /// </summary>
    [Theory]
    [InlineData("n", 3)]
    [InlineData("n", 30)]
    [InlineData("s", 3)]
    [InlineData("s", 30)]
    public async Task A_null_in_the_list_is_unknown(string column, int length)
    {
        await using var engine = await EngineAsync();
        var (literals, _, held) = List(column, length);

        var without = await engine.PrepareAsync($"SELECT id FROM main.samples WHERE {column} NOT IN ({literals}, NULL)", ct: Ct);
        Assert.Empty(await IdsAsync(engine, without, null));

        var within = await engine.PrepareAsync($"SELECT id FROM main.samples WHERE {column} IN ({literals}, NULL)", ct: Ct);
        Assert.Equal(Samples.Where(row => held(row) == true).Select(row => row.Id), await IdsAsync(engine, within, null));
    }

    /// <summary>As a value rather than a filter, where a row's NULL has to come through.</summary>
    [Fact]
    public async Task A_list_condition_selected_is_null_where_the_value_is()
    {
        await using var engine = await EngineAsync();
        var query = await engine.PrepareAsync("SELECT id, n NOT IN @xs AS missing FROM main.samples ORDER BY id", ct: Ct);
        int[] xs = [1, 2, 3, 4];

        await using var execution = await engine.ExecuteAsync(query, new { xs }, ct: Ct);
        var rows = new List<object?>();
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch).Select(row => row[1]));
            }
        }

        Assert.Equal(Samples.Select(row => row.N is { } n ? (object?)!xs.Contains(n) : null), rows);
    }

    /// <summary>
    /// The planner expects a list it knows nothing of to leave some rows, so work over what is left is still
    /// sent to the database: twelve parameters were once expected to leave none (F440).
    /// </summary>
    [Theory]
    [InlineData("sqlite", 3)]
    [InlineData("sqlite", 12)]
    [InlineData("sqlite", 60)]
    [InlineData("duck", 12)]
    public async Task A_count_of_what_is_not_in_a_list_is_the_databases(string source, int length)
    {
        await using var engine = await EngineAsync();
        var query = await engine.PrepareAsync($"SELECT COUNT(*) AS n FROM {source}.orders WHERE o_custkey NOT IN @xs", ct: Ct);

        await using var execution = await engine.ExecuteAsync(query, new { xs = Enumerable.Range(1, length).ToArray() }, ct: Ct);
        await foreach (var batch in execution.Batches)
        {
            batch.Dispose();
        }

        Assert.Equal(Rel.KindOneofCase.RemoteQuery, execution.Plan.Root.KindCase);
        Assert.Contains("COUNT(*)", execution.Plan.Root.RemoteQuery.QueryText, StringComparison.Ordinal);
    }

    // ---- the parts ----

    public sealed record Sample(int Id, int? N, string? S, decimal? D, double? F, DateOnly? Day);

    /// <summary>One lookup in a list for the column, and no comparison of it with each element.</summary>
    private static void AssertLookedUp(Plan plan, string column)
    {
        var expressions = PlanWalker.AllExprs(plan).ToList();
        Assert.Single(expressions, e => e.KindCase == Expr.KindOneofCase.InList && IsColumn(e.InList.Value, column));
        Assert.DoesNotContain(expressions, e => e.KindCase == Expr.KindOneofCase.Call
            && e.Call.Function is FunctionId.Ne or FunctionId.Eq
            && IsColumn(e.Call.Args[0], column));
    }

    private static bool IsColumn(Expr value, string column) => value.Type.Nullable && value.Type.Kind == column switch
    {
        "n" => Ir.TypeKind.I32,
        "s" => Ir.TypeKind.String,
        "d" => Ir.TypeKind.Decimal,
        "f" => Ir.TypeKind.Fp64,
        _ => Ir.TypeKind.Date,
    };

    private static (string Literals, object Values, Func<Sample, bool?> Held) List(string column, int length)
    {
        var numbers = Enumerable.Range(0, length).Select(i => i * 7 % 60).ToArray();
        string Written(Func<int, string> literal) => string.Join(", ", numbers.Select(literal));
        switch (column)
        {
            case "n":
                return (Written(i => $"{i}"), numbers, row => row.N is { } n ? numbers.Contains(n) : null);
            case "s":
                var texts = numbers.Select(i => "s" + i).ToArray();
                return (Written(i => $"'s{i}'"), texts, row => row.S is { } s ? texts.Contains(s) : null);
            case "d":
                var amounts = numbers.Select(i => i + 0.25m).ToArray();
                return (Written(i => $"{i}.25"), amounts, row => row.D is { } d ? amounts.Contains(d) : null);
            case "f":
                var shares = numbers.Select(i => i + 0.5).ToArray();
                return (Written(i => $"CAST({i}.5 AS DOUBLE)"), shares, row => row.F is { } f ? shares.Contains(f) : null);
            default:
                var days = numbers.Select(i => new DateOnly(2026, 1, 1).AddDays(i)).ToArray();
                return (
                    string.Join(", ", days.Select(d => $"DATE '{d:yyyy-MM-dd}'")),
                    days,
                    row => row.Day is { } day ? days.Contains(day) : null);
        }
    }

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "list-conditions",
            Sources =
            [
                new PocoSourceBuilder("samples").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("samples", Samples, t => t.UniqueKey(r => r.Id)).Build(),
                .. RemoteFixture.Shared.Sources.Where(s => s.SourceId is "duck" or "sqlite"),
            ],
            Planner = sidecar.CreatePlanner(),
        });
    }

    private static async Task<List<int>> IdsAsync(ChalkEngine engine, PreparedQuery query, object? values)
    {
        var ids = new List<int>();
        await using var execution = values is null
            ? await engine.ExecuteAsync(query, ct: Ct)
            : await engine.ExecuteAsync(query, values, ct: Ct);
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                ids.AddRange(BatchReader.ToRows(batch).Select(row => Convert.ToInt32(row[0], CultureInfo.InvariantCulture)));
            }
        }

        ids.Sort();
        return ids;
    }
}
