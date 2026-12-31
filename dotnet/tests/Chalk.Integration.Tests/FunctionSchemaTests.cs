using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// Two schemas may each have a function of one name, and a call that names its schema is of that one: its body,
/// its parameters and their types. ChalkQL took the first schema's, whatever the call said.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class FunctionSchemaTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private readonly TablePlaces _places = new(sidecar, postgres);

    private sealed record Staff(int Id, int Dept);

    private static readonly Staff[] Rows = [new(1, 10), new(2, 20), new(3, 10)];

    private const string Table = "CREATE TABLE staff(id INTEGER NOT NULL, dept INTEGER NOT NULL); INSERT INTO staff VALUES (1, 10), (2, 20), (3, 10)";

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    /// <summary>The functions of one desk. Each multiplies by its own number, so an answer says whose it was.</summary>
    private static readonly Dictionary<string, Func<FunctionBuilder, FunctionBuilder>> Paris = new()
    {
        ["rate"] = f => f.Scalar<int, int>("x").Sql("x * 10"),
        ["total"] = f => f.Aggregate<int, long>("x").Sql("SUM(x) * 10"),
        ["less"] = f => f.Scalar().Parameter<int>("a").Parameter<int>("b").Returns<int>().Sql("a - b"),
        ["times"] = f => f.Scalar().Parameter<int>("x").Optional("n", ChalkType.Int32(), 10).Returns<int>().Sql("x * n"),
        ["twice"] = f => f.Scalar<int, int>("x").Sql("rate(x) * 2"),
        ["host"] = f => f.Scalar<int, int>("x").Strict().Client("paris_host"),
        ["host_times"] = f => f.Scalar().Parameter<int>("x").Optional("n", ChalkType.Int32(), 10).Returns<int>().Strict().Client("times"),
        ["rows_of"] = f => f.TableFunction().Parameter<int>("d").Column<int>("id").Sql("SELECT id * 10 AS id FROM staff WHERE dept = d"),
    };

    private static readonly Dictionary<string, Func<FunctionBuilder, FunctionBuilder>> Boston = new()
    {
        ["rate"] = f => f.Scalar<int, int>("x").Sql("x * 1000"),
        ["total"] = f => f.Aggregate<int, long>("x").Sql("SUM(x) * 1000"),
        ["less"] = f => f.Scalar().Parameter<int>("b").Parameter<int>("a").Returns<int>().Sql("(a - b) * 1000"),
        ["times"] = f => f.Scalar().Parameter<int>("x").Optional("n", ChalkType.Int32(), 1000).Returns<int>().Sql("x * n"),
        ["twice"] = f => f.Scalar<int, int>("x").Sql("boston.rate(x) * 2"),
        ["host"] = f => f.Scalar<double, double>("x").Strict().Client("boston_host"),
        ["host_times"] = f => f.Scalar().Parameter<int>("x").Optional("n", ChalkType.Int32(), 1000).Returns<int>().Strict().Client("times"),
        ["rows_of"] = f => f.TableFunction().Parameter<int>("d").Column<int>("id").Sql("SELECT id * 1000 AS id FROM staff WHERE dept = d"),
        ["lost"] = f => f.Scalar<int, int>("x").Sql("nosuch.rate(x)"),
        ["solo"] = f => f.Scalar<int, int>("x").Sql("x * 1000"),
    };

    private async Task<ISourceRuntime> DeskAsync(string place, string name, Dictionary<string, Func<FunctionBuilder, FunctionBuilder>> functions)
    {
        if (place == "sqlite")
        {
            var database = new AdoSourceBuilder(name, SqliteFactory.Instance, "Data Source=" + await _places.SqliteFileAsync(Table), name)
                .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite)).DiscoverTables();
            return functions.Aggregate(database, (source, f) => source.AddFunction(f.Key, b => _ = f.Value(b))).Build();
        }

        var memory = new PocoSourceBuilder(name, name).NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("staff", Rows);
        return functions.Aggregate(memory, (source, f) => source.AddFunction(f.Key, b => _ = f.Value(b))).Build();
    }

    private async Task<ChalkEngine> EngineAsync(string place, bool catalogs)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var paris = await DeskAsync(place, "paris", Paris);
        var boston = await DeskAsync(place, "boston", Boston);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"function-schemas-{Guid.NewGuid():N}",
                Sources = catalogs ? [] : [paris, boston],
                Catalogs = catalogs ? [new ChalkCatalog("eu", [paris]), new ChalkCatalog("us", [boston])] : [],
                Functions = registry =>
                {
                    registry.AddScalar<int, int>("paris_host", static x => x * 10);
                    registry.AddScalar<double, double>("boston_host", static x => x * 1000);
                    registry.AddScalar<int, int, int>("times", static (x, by) => x * by);
                },
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised },
            },
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("vectorised", false)]
    [InlineData("reference", false)]
    [InlineData("sqlite", false)]
    [InlineData("vectorised", true)]
    [InlineData("reference", true)]
    [InlineData("sqlite", true)]
    public async Task A_call_is_of_the_schema_it_names(string place, bool catalogs)
    {
        await using var engine = await EngineAsync(place, catalogs);
        var wrong = new List<string>();

        // Each clause, by the schema's name.
        await Expect("SELECT paris.rate(id) FROM boston.staff ORDER BY id", "10 20 30");
        await Expect("SELECT boston.rate(id) FROM boston.staff ORDER BY id", "1000 2000 3000");
        await Expect("SELECT BOSTON.Rate(id) FROM paris.staff ORDER BY id", "1000 2000 3000");
        await Expect("SELECT \"boston\".\"rate\"(id) FROM paris.staff ORDER BY id", "1000 2000 3000");
        await Expect("SELECT boston.rate(id) - paris.rate(id) FROM boston.staff ORDER BY 1", "990 1980 2970");
        await Expect("SELECT id FROM boston.staff WHERE boston.rate(id) > 1500 ORDER BY id", "2 3");
        await Expect("SELECT id FROM boston.staff ORDER BY paris.less(3000, boston.rate(id)), id", "3 2 1");
        await Expect("SELECT COUNT(*) FROM boston.staff GROUP BY boston.rate(dept) ORDER BY boston.rate(dept) DESC", "1 2");
        await Expect("SELECT dept FROM boston.staff GROUP BY dept HAVING SUM(boston.rate(id)) > 3000", "10");
        await Expect("SELECT a.id FROM boston.staff AS a JOIN boston.staff AS b ON boston.rate(a.id) = b.id * 1000 AND b.id > 1 ORDER BY 1", "2 3");
        await Expect("SELECT CASE WHEN boston.rate(id) > 1500 THEN boston.rate(id) ELSE paris.rate(id) END FROM boston.staff ORDER BY id", "10 2000 3000");
        await Expect("SELECT SUM(boston.rate(id)) OVER (ORDER BY id) FROM boston.staff ORDER BY id", "1000 3000 6000");
        await Expect("WITH w AS (SELECT boston.rate(id) AS v FROM boston.staff) SELECT MAX(v) FROM w", "3000");
        await Expect("SELECT id FROM paris.staff WHERE id * 1000 IN (SELECT boston.rate(id) FROM boston.staff WHERE id < 3) ORDER BY id", "1 2");

        // Each kind of function, its parameters by name, and what one it leaves out stands for.
        await Expect("SELECT boston.total(id) FROM boston.staff", "6000");
        await Expect("SELECT boston.total(id) FROM boston.staff GROUP BY dept ORDER BY dept", "4000 2000");
        await Expect("SELECT boston.less(1, 5) FROM boston.staff WHERE id = 1", "4000");
        await Expect("SELECT boston.less(a => 5, b => 1) FROM boston.staff WHERE id = 1", "4000");
        await Expect("SELECT boston.times(id) FROM boston.staff ORDER BY id", "1000 2000 3000");
        await Expect("SELECT boston.host_times(id) FROM boston.staff ORDER BY id", "1000 2000 3000");
        await Expect("SELECT boston.host(1.5) FROM boston.staff WHERE id = 1", "1500");
        await Expect("SELECT paris.host(2) FROM boston.staff WHERE id = 1", "20");
        await Expect("SELECT id FROM TABLE(boston.rows_of(10)) ORDER BY id", "1000 3000");
        await Expect("SELECT boston.twice(id) FROM boston.staff ORDER BY id", "2000 4000 6000");
        await Expect("SELECT paris.twice(id) FROM boston.staff ORDER BY id", "20 40 60");

        // Without a schema: the first one's, or else that of the schema that has it.
        await Expect("SELECT rate(id) FROM boston.staff ORDER BY id", "10 20 30");
        await Expect("SELECT solo(id) FROM boston.staff ORDER BY id", "1000 2000 3000");
        await Expect("SELECT boston.solo(id) FROM boston.staff ORDER BY id", "1000 2000 3000");

        // A schema that has none, and one that is not there.
        foreach (var call in new[]
        {
            "paris.solo(id)", "nosuch.rate(id)", "nosuch.total(id)", "nosuch.host(id)", "nosuch.times(id)", "nosuch.host_times(id)",
            "nosuch.boston.rate(id)", "nosuch.boston.host(id)", "boston.lost(id)",
        })
        {
            await Refused($"SELECT {call} FROM boston.staff");
        }

        await Refused("SELECT id FROM TABLE(nosuch.rows_of(10))");
        await Refused("SELECT id FROM TABLE(nosuch.boston.rows_of(10))");

        // The catalog, where there is one, comes first.
        foreach (var (call, answer) in new[] { ("us.boston.rate(id)", "1000 2000 3000"), ("us.boston.host_times(id)", "1000 2000 3000"), ("eu.paris.rate(id)", "10 20 30") })
        {
            var sql = $"SELECT {call} FROM boston.staff ORDER BY id";
            await (catalogs ? Expect(sql, answer) : Refused(sql));
        }

        var there = catalogs ? "us.boston.rows_of(10)" : "boston.rows_of(10)";
        await Expect($"SELECT id FROM TABLE({there}) ORDER BY id", "1000 3000");
        Assert.Contains(
            "there is no function nosuch.rate: a function rate is declared in "
                + (catalogs ? "eu.paris, us.boston" : "paris, boston"),
            await TablePlaces.AnswerAsync(engine, "SELECT nosuch.rate(id) FROM boston.staff"));
        await Refused("SELECT eu.boston.rate(id) FROM boston.staff");
        await Refused("SELECT eu.boston.host_times(id) FROM boston.staff");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        async Task Refused(string sql)
        {
            var answer = await TablePlaces.AnswerAsync(engine, sql);
            if (!answer.Contains("there is no function ", StringComparison.Ordinal))
            {
                wrong.Add($"{sql}\n   answered {answer}\n   not      a refusal");
            }
        }
    }
}
