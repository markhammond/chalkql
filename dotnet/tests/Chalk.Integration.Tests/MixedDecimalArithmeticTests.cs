using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// Arithmetic between an integer and a DECIMAL, and between DECIMALs of different scales (F453). In process,
/// <c>n * 1.5</c> failed for any <c>n</c> of ten or more, "12 does not fit in DECIMAL(2,1)", since the
/// integer was first cast to the literal's own type; and <c>price * 0.0825</c> failed for a price of a
/// thousand, since both were cast to a type with the more digits of the one and the more places of the
/// other. A database that did the arithmetic hid it, except SQLite's <c>%</c>, which answered over whole
/// numbers. Each operand now keeps its own digits.
/// </summary>
/// <remarks>No value has more than the fifteen digits a double holds, as SQLite keeps a DECIMAL as one.</remarks>
[Collection(SidecarCollection.Name)]
public sealed class MixedDecimalArithmeticTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Lot(
        int Id,
        short Small,
        int? N,
        long Big,
        [property: ChalkColumn(Precision = 10, Scale = 2)] decimal? Price,
        [property: ChalkColumn(Precision = 9, Scale = 6)] decimal Rate);

    private static readonly Lot[] Lots =
    [
        new(1, 7, 7, 7, 1.25m, 0.082500m),
        new(2, 7369, 12, 9_876_543_210, 1600.00m, 1.000001m),
        new(3, -7369, -7369, -9_876_543_210, -1600.55m, -0.500000m),
        new(4, 32767, 2_147_483_647, 1_234_567_890_123, 98_765_432.10m, 12.345678m),
        new(5, 1, null, 1, null, 2.000000m),
    ];

    public static TheoryData<string> Places => ["vectorised", "reference", "sqlite", "duckdb", "duckdb-arrow", "postgresql"];

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _files)
        {
            File.Delete(file);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Each sum, difference, product, quotient and remainder, either way round, of every width of integer and
    /// of DECIMALs of other scales. The answer is worked out here from the row, and rounded half away from zero
    /// to the scale the column is declared at.
    /// </summary>
    private static readonly (string Sql, Func<Lot, decimal?> Answer)[] Arithmetic =
    [
        ("n * 1.5", l => l.N * 1.5m),
        ("1.5 * n", l => 1.5m * l.N),
        ("n + 0.25", l => l.N + 0.25m),
        ("n - 0.25", l => l.N - 0.25m),
        ("0.25 - n", l => 0.25m - l.N),
        ("n / 2.5", l => l.N / 2.5m),
        ("2.5 / n", l => 2.5m / l.N),
        ("MOD(n, 2.5)", l => l.N % 2.5m),
        ("MOD(2.5, n)", l => 2.5m % l.N),
        ("n % 0.75", l => l.N % 0.75m),
        ("small * 1.5", l => l.Small * 1.5m),
        ("small / 0.8", l => l.Small / 0.8m),
        ("MOD(small, 1.5)", l => l.Small % 1.5m),
        ("big * 1.5", l => l.Big * 1.5m),
        ("big - 0.01", l => l.Big - 0.01m),
        ("MOD(big, 0.7)", l => l.Big % 0.7m),
        ("CAST(MOD(id, 5) + 95 AS TINYINT) * 1.5", l => ((l.Id % 5) + 95) * 1.5m),
        ("price * 0.0825", l => l.Price * 0.0825m),
        ("price + 0.0825", l => l.Price + 0.0825m),
        ("0.0825 - price", l => 0.0825m - l.Price),
        ("price / 0.0825", l => l.Price / 0.0825m),
        ("MOD(price, 0.0825)", l => l.Price % 0.0825m),
        ("MOD(0.0825, price)", l => 0.0825m % l.Price),
        ("price * rate", l => l.Price * l.Rate),
        ("price + rate", l => l.Price + l.Rate),
        ("rate - price", l => l.Rate - l.Price),
        ("price / rate", l => l.Price / l.Rate),
        ("MOD(price, rate)", l => l.Price % l.Rate),
        ("price * small", l => l.Price * l.Small),
        ("price + big", l => l.Price + l.Big),
        ("small - rate", l => l.Small - l.Rate),
        ("MOD(price, n)", l => l.Price % l.N),
        ("price % n", l => l.Price % l.N),
        ("MOD(n, price)", l => l.N % l.Price),
        ("(big + 1) * 1.5 - price * 0.0825", l => ((l.Big + 1m) * 1.5m) - (l.Price * 0.0825m)),
        ("-(small * 1.5)", l => -(l.Small * 1.5m)),
        ("ABS(small * 1.5)", l => Math.Abs(l.Small * 1.5m)),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Each_operand_keeps_its_digits_in(string place)
    {
        await using var engine = await EngineAsync(place);

        var wrong = new List<string>();
        foreach (var (sql, answer) in Arithmetic)
        {
            // One row that is refused refuses the statement, so each row is asked for on its own too.
            foreach (var lots in Lots.Select(l => new[] { l }).Append(Lots))
            {
                var where = lots.Length == 1 ? $" WHERE id = {lots[0].Id}" : string.Empty;
                var (got, scale) = await AnswerAsync(engine, $"SELECT {sql} AS v FROM lots{where} ORDER BY id");
                var wanted = string.Join(" ", lots.Select(l => Text(Rounded(answer(l), scale))));
                if (got != wanted)
                {
                    wrong.Add($"{sql}{where}\n   answered {got}\n   not      {wanted}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>And in every clause that takes a value, and as an aggregate's argument.</summary>
    private static readonly (string Sql, string Answer)[] Clauses =
    [
        ("SELECT id FROM lots WHERE n * 1.5 > 17 ORDER BY id", "2 4"),
        ("SELECT id FROM lots WHERE n * 1.5 = 18 ORDER BY id", "2"),
        ("SELECT id FROM lots WHERE price * 0.0825 BETWEEN 100 AND 200 ORDER BY id", "2"),
        ("SELECT id FROM lots WHERE n * 1.5 IN (10.5, 18) ORDER BY id", "1 2"),
        ("SELECT id FROM lots WHERE NOT (small + 0.5 < 8) ORDER BY id", "2 4"),
        ("SELECT COUNT(*) FROM lots GROUP BY MOD(small, 1.5) ORDER BY MOD(small, 1.5)", "1 4"),
        ("SELECT SUM(n * 1.5) FROM lots WHERE id < 4", "-11025.0"),
        ("SELECT MAX(price * 0.0825) FROM lots WHERE id < 4", "132.0000"),
        ("SELECT AVG(small + 0.5) FROM lots WHERE id < 4", "2.833333"),
        ("SELECT SUM(n * 1.5) FILTER (WHERE price * 0.0825 > 1) FROM lots WHERE id < 4", "18.0"),
        ("SELECT id FROM lots GROUP BY id HAVING SUM(n * 1.5) > 17 ORDER BY id", "2 4"),
        ("SELECT id FROM lots ORDER BY small * -1.5, id", "4 2 1 5 3"),
        ("SELECT a.id FROM lots a JOIN lots b ON a.n * 1.5 = b.n + 6.0 ORDER BY a.id", "2"),
        ("SELECT CASE WHEN n * 1.5 > 17 THEN n * 0.5 ELSE price * 0.0825 END FROM lots WHERE id < 4 ORDER BY id", "0.103125 6.0 -132.045375"),
        ("SELECT COALESCE(n * 1.5, small * 2.5) FROM lots WHERE id <> 4 ORDER BY id", "10.5 18.0 -11053.5 2.5"),
        ("SELECT SUM(n * 1.5) OVER (ORDER BY id) FROM lots WHERE id < 4 ORDER BY id", "10.5 28.5 -11025.0"),
        ("SELECT v FROM (SELECT id, small * 1.5 AS v FROM lots) t WHERE v > 100 ORDER BY id", "11053.5 49150.5"),
        ("SELECT id FROM lots a WHERE EXISTS (SELECT 1 FROM lots b WHERE b.n * 0.5 = a.n - 6.0) ORDER BY id", "2"),
        ("SELECT n * 1.5 FROM lots WHERE id = 2 UNION ALL SELECT price * 0.0825 FROM lots WHERE id = 2", "18.0 132.0000"),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task And_in_every_clause_in(string place)
    {
        await using var engine = await EngineAsync(place);

        var wrong = new List<string>();
        foreach (var (sql, answer) in Clauses)
        {
            var got = (await AnswerAsync(engine, sql)).Answer;
            if (Plain(got) != Plain(answer))
            {
                wrong.Add($"{sql}\n   answered {got}\n   not      {answer}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));

        static string Plain(string rows) => string.Join(" ", rows.Split(' ').Select(v =>
            decimal.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Text(d) : v));
    }

    /// <summary>A value bound to a parameter is as one written in the statement.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_parameter_answers_as_its_value_does_in(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Equal("10.5 18 -11053.5 3221225470.5 null", (await AnswerAsync(engine, "SELECT n * CAST(@x AS DECIMAL(2, 1)) FROM lots ORDER BY id", 1.5m)).Answer);
        Assert.Equal("0.103125 132 -132.045375 8148148.14825 null", (await AnswerAsync(engine, "SELECT price * CAST(@x AS DECIMAL(5, 4)) FROM lots ORDER BY id", 0.0825m)).Answer);
        Assert.Equal("1.3325 1600.0825 -1600.4675 98765432.1825 null", (await AnswerAsync(engine, "SELECT price + CAST(@x AS DECIMAL(5, 4)) FROM lots ORDER BY id", 0.0825m)).Answer);
        Assert.Equal("2 4", (await AnswerAsync(engine, "SELECT id FROM lots WHERE n * CAST(@x AS DECIMAL(2, 1)) > 17 ORDER BY id", 1.5m)).Answer);
    }

    /// <summary>A root or a power answers as a double, whatever its operands are.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_root_or_a_power_of_an_integer_is_a_double_in(string place)
    {
        await using var engine = await EngineAsync(place);

        foreach (var (sql, answer) in new (string, Func<Lot, double>)[]
        {
            ("SQRT(ABS(small))", l => Math.Sqrt(Math.Abs((double)l.Small))),
            ("SQRT(ABS(big))", l => Math.Sqrt(Math.Abs((double)l.Big))),
            ("SQRT(ABS(price))", l => Math.Sqrt((double)Math.Abs(l.Price!.Value))),
            ("POWER(ABS(small), 0.5)", l => Math.Sqrt(Math.Abs((double)l.Small))),
            ("POWER(1.0001, small)", l => Math.Pow(1.0001, l.Small)),
            ("POWER(price, 2)", l => Math.Pow((double)l.Price!.Value, 2)),
            ("POWER(1600.25, 0.0825 + id)", l => Math.Pow(1600.25, 0.0825 + l.Id)),
        })
        {
            var got = await DoublesAsync(engine, $"SELECT {sql} FROM lots WHERE id < 5 ORDER BY id");

            Assert.Equal(4, got.Count);
            Assert.All(got.Zip(Lots), pair => Assert.Equal(answer(pair.Second), pair.First, Math.Abs(answer(pair.Second)) * 1e-14));
        }
    }

    /// <summary>
    /// The result has the type it has always had, and the rules of <c>docs/numbers.md</c>: only what is
    /// done to the operands changed.
    /// </summary>
    [Theory]
    [InlineData("n * 1.5", 13, 1)]
    [InlineData("n + 0.25", 13, 2)]
    [InlineData("n / 2.5", 17, 6)]
    [InlineData("MOD(n, 2.5)", 2, 1)]
    [InlineData("MOD(2.5, n)", 2, 1)]
    [InlineData("small * 1.5", 8, 1)]
    [InlineData("big * 1.5", 22, 1)]
    [InlineData("price * 0.0825", 16, 6)]
    [InlineData("price + 0.0825", 13, 4)]
    [InlineData("price / 0.0825", 20, 8)]
    [InlineData("MOD(price, 0.0825)", 5, 4)]
    public async Task The_result_has_the_type_it_had(string sql, int precision, int scale)
    {
        foreach (var place in new[] { "vectorised", "reference" })
        {
            await using var engine = await EngineAsync(place);

            var (batchType, _) = await FirstAsync(engine, $"SELECT {sql} FROM lots WHERE id = 1");

            Assert.Equal((precision, scale), (batchType.Precision, batchType.Scale));
        }
    }

    private sealed record Holding(
        int Id,
        [property: ChalkColumn(Precision = 28, Scale = 18)] decimal Fine,
        [property: ChalkColumn(Precision = 28, Scale = 2)] decimal Coarse,
        long N);

    /// <summary>
    /// Operands no shared type of 38 digits would hold, one with 26 whole digits and one with 18 places, are
    /// computed exactly and rounded to the result's scale. A result that does not fit is still refused.
    /// </summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    public async Task Operands_too_far_apart_for_one_type_are_exact(string place)
    {
        SkipUnless(place);
        await using var engine = await CreateAsync(place, new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("holdings", new[] { new Holding(1, 1.000000000000000001m, 89_999_999_999_999_999_999_999_999.99m, long.MaxValue) })
            .Build());

        async Task<string> One(string sql) => (await FirstAsync(engine, $"SELECT {sql} FROM holdings")).Value;

        Assert.Equal("90000000000000000000000000.990000000000", await One("coarse + fine"));
        Assert.Equal("89999999999999999999999998.990000000000", await One("coarse - fine"));
        Assert.Equal("90000000000000000089999999.990000", await One("coarse * fine"));
        Assert.Equal("0.990000000090000001", await One("MOD(coarse, fine)"));
        Assert.Equal("1.000000000000000001", await One("MOD(fine, coarse)"));
        Assert.Equal("9223372036854775808.000000000000000001", await One("n + fine"));
        Assert.Equal("9223372036854775807.0000000", (await One("n * CAST(1 AS DECIMAL(28, 18))"))[..27]);
        Assert.Equal("9223372036854775807", (await One("MOD(n, coarse)")).Split('.')[0]);

        var refused = await Assert.ThrowsAsync<ExecutionException>(() => One("coarse * coarse"));
        Assert.Contains("does not fit in DECIMAL(38,", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ExecutionException>(() => One("CAST(n * 1.5 AS DECIMAL(5, 1))"));
    }

    private static decimal? Rounded(decimal? value, int scale) =>
        value is { } v ? Math.Round(v, scale, MidpointRounding.AwayFromZero) : null;

    /// <summary>A number without the zeros at its end, so a scale is not part of the answer.</summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        decimal d => (d / 1.0000000000000000000000000000m).ToString("0.############################", CultureInfo.InvariantCulture),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture)!,
    };

    private static async Task<(string Answer, int Scale)> AnswerAsync(ChalkEngine engine, string sql, params object?[] values)
    {
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var prepared = await engine.PrepareAsync(sql, ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)values, ct: ct);
            var (rows, scale) = (new List<string>(), 0);
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    scale = batch.Column(0).Data.DataType is Decimal128Type type ? type.Scale : 0;
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => Text(row[0])));
                }
            }

            return (string.Join(" ", rows), scale);
        }
        catch (ChalkException failure)
        {
            return ("ERROR " + failure.Message, 0);
        }
    }

    private static async Task<List<double>> DoublesAsync(ChalkEngine engine, string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var values = new List<double>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                values.AddRange(((DoubleArray)batch.Column(0)).Select(v => v!.Value));
            }
        }

        return values;
    }

    /// <summary>The first value in full, which may have more digits than a .NET decimal, and its type.</summary>
    private static async Task<(Decimal128Type Type, string Value)> FirstAsync(ChalkEngine engine, string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                var column = (Decimal128Array)batch.Column(0);
                return ((Decimal128Type)column.Data.DataType, column.GetString(0));
            }
        }

        throw new InvalidOperationException("No rows.");
    }

    private void SkipUnless(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(place == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    private async Task<ChalkEngine> EngineAsync(string place)
    {
        SkipUnless(place);
        return await CreateAsync(place, place switch
        {
            "sqlite" => await SqliteAsync(),
            "duckdb" => await DuckAsync(arrow: false),
            "duckdb-arrow" => await DuckAsync(arrow: true),
            "postgresql" => await PostgresAsync(),
            _ => new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("lots", Lots).Build(),
        });
    }

    private async Task<ChalkEngine> CreateAsync(string place, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "mixed-decimals-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);

    private static readonly string Table =
        "CREATE TABLE lots(id INTEGER NOT NULL, small SMALLINT NOT NULL, n INTEGER, big BIGINT NOT NULL, price DECIMAL(10,2), rate DECIMAL(9,6) NOT NULL);"
        + " INSERT INTO lots VALUES "
        + string.Join(", ", Lots.Select(l => $"({l.Id}, {l.Small}, {Sql(l.N)}, {l.Big}, {Sql(l.Price)}, {Sql(l.Rate)})"));

    private static string Sql(IFormattable? value) => value?.ToString(null, CultureInfo.InvariantCulture) ?? "NULL";

    private static int _databases;

    private async Task<ISourceRuntime> PostgresAsync()
    {
        var connection = postgres.Fixture.CreateDatabase(
            "lots_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var create = new NpgsqlCommand(Table, db);
        await create.ExecuteNonQueryAsync();
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }

    private async Task<ISourceRuntime> DuckAsync(bool arrow)
    {
        var path = NewFile("duckdb");
        await using (var connection = new DuckDBConnection("DataSource=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync();
        }

        var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables();
        return (arrow ? builder.UseArrowReader() : builder).Build();
    }

    private async Task<ISourceRuntime> SqliteAsync()
    {
        var path = NewFile("sqlite");
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync();
        }

        return new AdoSourceBuilder("db", SqliteFactory.Instance, "Data Source=" + path, "main")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private string NewFile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-lots-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }
}
