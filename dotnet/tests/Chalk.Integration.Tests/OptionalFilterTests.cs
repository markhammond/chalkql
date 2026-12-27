using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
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
/// A parameter of every type, in every place that gives it none of its own (F447): tested by
/// <c>IS NULL</c>, in <c>COALESCE</c>, and on the left of <c>IN</c>; and inside a text function or
/// <c>NULLIF</c> (F451). The commonest is the optional
/// filter, <c>@id IS NULL OR id = @id</c>, which took the test's parameter for text and refused a
/// number or a date bound to it. Each statement runs with a value and with NULL, in process and over
/// every database, against rows chosen by the rule written out here. And in every clause a statement has,
/// not its filter alone, a parameter answers as its value written out would (F493-F496).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OptionalFilterTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private sealed record Deal(
        int Id, long? Qty, decimal? Price, double? Score, string? Code, DateOnly? Day, DateTime? AtTime, bool? Flag);

    // The last deal has nothing but its id.
    private static readonly Deal[] Deals =
    [
        new(1, 5_000_000_000, 1.50m, 0.5, "a", new(2026, 1, 1), new(2026, 1, 1, 9, 0, 0), true),
        new(2, 20, 2.50m, 1.5, "b", new(2026, 1, 2), new(2026, 1, 2, 9, 30, 0), false),
        new(3, 20, 2.50m, 2.5, "b", new(2026, 1, 2), new(2026, 1, 3, 10, 0, 0), true),
        new(4, null, null, null, null, null, null, null),
    ];

    /// <summary>Each column, its cell, and the value looked for in it.</summary>
    private static readonly (string Column, Func<Deal, object?> Cell, object Value)[] Columns =
    [
        ("id", d => d.Id, 2),
        ("qty", d => d.Qty, 5_000_000_000),
        ("price", d => d.Price, 2.50m),
        ("score", d => d.Score, 1.5),
        ("code", d => d.Code, "b"),
        ("day", d => d.Day, new DateOnly(2026, 1, 2)),
        ("at_time", d => d.AtTime, new DateTime(2026, 1, 3, 10, 0, 0)),
        ("flag", d => d.Flag, true),
    ];

    /// <summary>
    /// Each place, with <c>{0}</c> for the column, and SQL's answer there for a cell and a value:
    /// null where a NULL leaves it unknown, which keeps no row.
    /// </summary>
    private static readonly (string Where, Func<object?, object?, bool?> Keeps)[] Places =
    [
        ("@x IS NULL OR {0} = @x", (cell, x) => x is null ? true : Same(cell, x)),
        ("{0} = @x OR @x IS NULL", (cell, x) => x is null ? true : Same(cell, x)),
        ("@x IS NOT NULL AND {0} <> @x", (cell, x) => x is null ? false : !Same(cell, x)),
        ("CASE WHEN @x IS NULL THEN {0} IS NULL ELSE {0} = @x END", (cell, x) => x is null ? cell is null : Same(cell, x)),
        ("@x IS NULL OR id IN (SELECT id FROM db.deals WHERE {0} = @x)", (cell, x) => x is null ? true : Same(cell, x)),
        ("{0} = COALESCE(@x, {0})", (cell, x) => Same(cell, x ?? cell)),
        ("COALESCE(@x, {0}) = {0}", (cell, x) => Same(cell, x ?? cell)),
        ("@x IN ({0}, NULL)", (cell, x) => Same(cell, x) is true ? true : null),
        ("@x NOT IN ({0})", (cell, x) => !Same(cell, x)),
        ("@x IN (SELECT {0} FROM db.deals) AND {0} = @x", (cell, x) => Same(cell, x)),
    ];

    /// <summary>
    /// A parameter inside a text function, and inside <c>NULLIF</c> (F451), with SQL's answer for a deal
    /// and a value: null where a NULL leaves it unknown.
    /// </summary>
    private static readonly (string Where, Func<Deal, string?, bool?> Keeps)[] TextPlaces =
    [
        ("code = LOWER(@x)", (d, x) => Same(d.Code, x?.ToLowerInvariant())),
        ("UPPER(code) = UPPER(@x)", (d, x) => Same(d.Code?.ToUpperInvariant(), x?.ToUpperInvariant())),
        ("code = TRIM(@x)", (d, x) => Same(d.Code, x?.Trim(' '))),
        ("code = UPPER(TRIM(@x)) OR code = LTRIM(RTRIM(@x))", (d, x) => Same(d.Code, x?.Trim(' '))),
        ("code = REPLACE(@x, ' ', '')", (d, x) => Same(d.Code, x?.Replace(" ", string.Empty, StringComparison.Ordinal))),
        ("code = SUBSTRING(@x, 2, 1)", (d, x) => Same(d.Code, x is null ? null : x.Length > 1 ? x[1..2] : string.Empty)),
        ("CHAR_LENGTH(@x) = 1", (_, x) => Same(x?.Length, 1)),
        ("POSITION(code IN @x) > 0", (d, x) => Both(d.Code, x, (code, given) => given.Contains(code, StringComparison.Ordinal))),
        ("code LIKE @x || '%'", (d, x) => Both(d.Code, x, (code, given) => code.StartsWith(given, StringComparison.Ordinal))),
        ("code LIKE '%' || LOWER(@x) || '%'", (d, x) => Both(d.Code, x, (code, given) => code.Contains(given.ToLowerInvariant(), StringComparison.Ordinal))),
        ("@x IS NULL OR code LIKE @x || '%'", (d, x) => x is null ? true : Both(d.Code, x, (code, given) => code.StartsWith(given, StringComparison.Ordinal))),
        ("@x LIKE @x", (_, x) => Same(x, x)),
        ("UPPER(@x) LIKE LOWER(@x) || '%'", (_, x) => Both(x, x, (_, given) => given.All(c => !char.IsLetter(c)))),
        ("CASE WHEN id < 3 THEN code LIKE @x || '%' ELSE code NOT LIKE @x || '%' END",
            (d, x) => Both(d.Code, x, (code, given) => code.StartsWith(given, StringComparison.Ordinal) == d.Id < 3)),
        ("code = NULLIF(@x, '')", (d, x) => Same(d.Code, x is "" ? null : x)),
        ("code = COALESCE(NULLIF(TRIM(@x), ''), 'a')", (d, x) => Same(d.Code, x?.Trim(' ') is null or "" ? "a" : x.Trim(' '))),
    ];

    private static bool? Both(string? cell, string? x, Func<string, string, bool> holds) =>
        cell is null || x is null ? null : holds(cell, x);

    /// <summary>What a parameter may be part of, with <c>{0}</c> for a column: a value, or a condition.</summary>
    private static readonly string[] Values =
    [
        "COALESCE(@x, {0})",
        "CASE WHEN @x IS NULL THEN {0} ELSE @x END",
        "CASE WHEN {0} = @x THEN @x ELSE {0} END",
        "CASE WHEN @x IS NOT NULL AND {0} <> @x THEN {0} END",
        "NULLIF({0}, @x)",
    ];

    private static readonly string[] Conditions =
    [
        "(@x IS NULL) = ({0} = @x)",
        "@x IS NOT NULL AND {0} <> @x",
        "@x IS NULL OR {0} = @x",
        "@x IN ({0}, NULL)",
        "{0} IS NOT DISTINCT FROM @x",
    ];

    /// <summary>Uses in arithmetic, which only a number has. What stands around it says nothing of its type.</summary>
    private static readonly string[] NumberValues = ["{0} * @x + 1", "MOD({0}, @x)"];

    private static readonly string[] NumberConditions =
    [
        "{0} * @x > 4",
        "{0} + @x BETWEEN 3 AND 5",
        "ABS({0} - @x) IN (0, 1)",
        "@x + {0} = {0} * @x",
    ];

    private static readonly string[] Numbers = ["id", "qty", "price", "score"];

    /// <summary>Uses in a text function, which only text has.</summary>
    private static readonly string[] TextValues =
        ["{0} || UPPER(@x)", "REPLACE({0}, @x, '-')", "COALESCE(NULLIF(TRIM(@x), ''), {0})"];

    private static readonly string[] TextConditions =
        ["{0} LIKE @x || '%'", "@x IS NULL OR UPPER({0}) = UPPER(@x)", "CHAR_LENGTH(@x) = CHAR_LENGTH({0})"];

    private static readonly string[] Dates = ["day", "at_time"];

    /// <summary>Uses in a function over dates, which only a date or a timestamp has (F500).</summary>
    private static readonly string[] DateValues = ["TIMESTAMPDIFF(DAY, @x, {0})", "TIMESTAMPDIFF(HOUR, {0}, @x)"];

    private static readonly string[] DateConditions =
    [
        "{0} >= DATE_TRUNC('month', @x)",
        "DATE_TRUNC('month', @x) = DATE_TRUNC('month', \"{0}\")", // unquoted, day is the unit, not the column
        "{0} < TIMESTAMPADD(DAY, 1, @x)",
        "FLOOR(@x TO MONTH) <= {0}",
        "{0} >= DATE_TRUNC('month', @x) - INTERVAL '2' DAY",
        "TIMESTAMPDIFF(HOUR, @x - INTERVAL '1' DAY, {0}) BETWEEN 0 AND 30",
    ];

    /// <summary>Every clause that takes an expression, with <c>{1}</c> for it.</summary>
    private static readonly string[] Clauses =
    [
        "SELECT id, {1} AS e FROM db.deals",
        "SELECT *, @x IS NULL AS o, {1} AS e FROM db.deals",
        "SELECT DISTINCT {1} AS e FROM db.deals",
        "SELECT DISTINCT {1} AS e FROM db.deals ORDER BY {1}",
        "SELECT id FROM db.deals ORDER BY {1}, id",
        "SELECT id FROM db.deals ORDER BY {1} DESC, id DESC",
        "SELECT id, {1} AS e FROM db.deals ORDER BY e, id",
        "SELECT {1} AS e, COUNT(*) AS n FROM db.deals GROUP BY {1}",
        "SELECT {1} AS e, COUNT({1}) AS n FROM db.deals GROUP BY {1} HAVING COUNT(*) > 0 ORDER BY {1}",
        "SELECT flag, {1} AS e, COUNT(*) AS n FROM db.deals GROUP BY ROLLUP(flag, {1})",
        "SELECT COUNT({1}) AS e FROM db.deals",
        "SELECT id, COUNT({1}) OVER (PARTITION BY flag) AS e FROM db.deals",
        "SELECT id, ROW_NUMBER() OVER (ORDER BY {1}, id) AS e FROM db.deals",
        "SELECT q.e FROM (SELECT {1} AS e FROM db.deals) AS q",
        "WITH q AS (SELECT id, {1} AS e FROM db.deals) SELECT id, e FROM q",
        "SELECT id, (SELECT COUNT({1}) FROM db.deals) AS e FROM db.deals",
        "SELECT {1} AS e FROM db.deals UNION ALL SELECT {1} FROM db.deals",
    ];

    /// <summary>Every clause that takes a condition, with <c>{1}</c> for it.</summary>
    private static readonly string[] ConditionClauses =
    [
        "SELECT id FROM db.deals WHERE {1}",
        "SELECT id FROM db.deals WHERE NOT ({1})",
        "SELECT a.id FROM db.deals a JOIN (SELECT id AS other FROM db.deals) b ON a.id = b.other AND ({1})",
        "SELECT {0} AS k, COUNT(*) AS n FROM db.deals GROUP BY {0} HAVING {1}",
        "SELECT COUNT(*) FILTER (WHERE {1}) AS n FROM db.deals",
        "SELECT id FROM db.deals WHERE id IN (SELECT id FROM db.deals WHERE {1})",
    ];

    private static bool? Same(object? cell, object? x) => cell is null || x is null ? null : cell.Equals(x);

    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task A_parameter_takes_its_type_from_beside_it_in_process(ExecutionEngine executor)
    {
        await using var engine = await EngineAsync("poco", Poco(), executor);
        await CheckAsync(engine);
    }

    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task A_parameter_answers_as_its_value_would_in_every_clause_in_process(ExecutionEngine executor)
    {
        await using var engine = await EngineAsync("poco", Poco(), executor);
        await CheckClausesAsync(engine, "id", "price", "code", "at_time");
    }

    [Fact]
    public async Task A_parameter_answers_as_its_value_would_in_every_clause_in_sqlite()
    {
        await using var engine = await EngineAsync("sqlite", await SqliteAsync());
        await CheckClausesAsync(engine, "id", "code", "day");
    }

    [Fact]
    public async Task A_parameter_answers_as_its_value_would_in_every_clause_in_duckdb()
    {
        await using var engine = await EngineAsync("duckdb", await DuckDbAsync());
        await CheckClausesAsync(engine, "id", "price", "code", "day", "at_time");
    }

    [Fact]
    public async Task A_parameter_answers_as_its_value_would_in_every_clause_in_postgresql()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync("postgresql", await PostgresAsync());
        await CheckClausesAsync(engine, "id", "price", "code", "day", "at_time");
    }

    [Fact]
    public async Task A_parameter_takes_its_type_from_beside_it_in_sqlite()
    {
        await using var engine = await EngineAsync("sqlite", await SqliteAsync());
        await CheckAsync(engine);
        await SentAsync(engine);
    }

    [Fact]
    public async Task A_parameter_takes_its_type_from_beside_it_in_duckdb()
    {
        await using var engine = await EngineAsync("duckdb", await DuckDbAsync());
        await CheckAsync(engine);
        await SentAsync(engine);
    }

    [Fact]
    public async Task A_parameter_takes_its_type_from_beside_it_in_postgresql()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync("postgresql", await PostgresAsync());
        await CheckAsync(engine);
        await SentAsync(engine);
    }

    /// <summary>
    /// <c>NULLIF</c> of a number takes the type its comparison gives it, wherever it stands, and a text
    /// function counts in whole numbers.
    /// </summary>
    [Fact]
    public async Task A_number_in_nullif_or_a_text_function_takes_its_type()
    {
        await using var engine = await EngineAsync("poco", Poco());
        var ratio = await engine.PrepareAsync("SELECT id FROM db.deals WHERE 10 / NULLIF(@x, 0) > 3 ORDER BY id");
        var rest = await engine.PrepareAsync("SELECT id FROM db.deals WHERE SUBSTRING(code FROM @x) = code ORDER BY id");

        Assert.Equal(["I32?", "I32?"], ratio.ParameterTypes.Concat(rest.ParameterTypes).Select(t => t.ToString()));
        Assert.Equal([1, 2, 3, 4], await IdsAsync(engine, ratio, new { x = 2 }));
        Assert.Empty(await IdsAsync(engine, ratio, new { x = 5 }));
        Assert.Empty(await IdsAsync(engine, ratio, new { x = 0 }));
        Assert.Empty(await IdsAsync(engine, ratio, new { x = (int?)null }));
        Assert.Equal([1, 2, 3], await IdsAsync(engine, rest, new { x = 1 }));
        Assert.Empty(await IdsAsync(engine, rest, new { x = 2 }));
    }

    /// <summary>
    /// A function over numbers takes any of them, so it does not say what its parameter is, and the
    /// refusal says how to. A number is still not text.
    /// </summary>
    [Fact]
    public async Task A_parameter_in_a_function_over_numbers_is_told_its_type()
    {
        await using var engine = await EngineAsync("poco", Poco());

        var refused = await Assert.ThrowsAsync<PlanningException>(
            async () => await engine.PrepareAsync("SELECT id FROM db.deals WHERE ABS(@x) = 1"));
        Assert.Contains("Write CAST(@x AS", refused.Message, StringComparison.Ordinal);

        var upper = await engine.PrepareAsync("SELECT id FROM db.deals WHERE code = UPPER(@x)");
        await Assert.ThrowsAsync<ParameterBindingException>(() => IdsAsync(engine, upper, new { x = 1 }));
    }

    /// <summary>Two filters, each optional, in the four ways a host can leave them out.</summary>
    [Fact]
    public async Task Two_optional_filters_are_each_optional()
    {
        await using var engine = await EngineAsync("poco", Poco());
        var page = await engine.PrepareAsync(
            "SELECT id FROM db.deals WHERE (@from IS NULL OR day >= @from) AND (@max IS NULL OR price < @max) ORDER BY id");
        var from = new DateOnly(2026, 1, 2);

        Assert.Equal([1, 2, 3, 4], await IdsAsync(engine, page, new { from = (DateOnly?)null, max = (decimal?)null }));
        Assert.Equal([2, 3], await IdsAsync(engine, page, new { from = (DateOnly?)from, max = (decimal?)null }));
        Assert.Equal([1], await IdsAsync(engine, page, new { from = (DateOnly?)null, max = (decimal?)2m }));
        Assert.Empty(await IdsAsync(engine, page, new { from = (DateOnly?)from, max = (decimal?)2m }));
        Assert.Equal(["DATE?", "DATE?", "DECIMAL", "DECIMAL"], page.ParameterTypes.Select(t => t.ToString().Split('(')[0]));
    }

    /// <summary>
    /// A date less a number of days, both of them parameters. The first is a date or a time as what it
    /// is compared with is, and each source answers alike, wherever the days are taken away (F499).
    /// </summary>
    [Theory]
    [InlineData("poco")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task A_date_parameter_is_moved_by_a_number_of_days(string source)
    {
        Assert.SkipWhen(source == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(source, source switch
        {
            "sqlite" => await SqliteAsync(),
            "duckdb" => await DuckDbAsync(),
            "postgresql" => await PostgresAsync(),
            _ => Poco(),
        });
        const string Days = "CAST(@n AS INTEGER) * INTERVAL '1' DAY";
        foreach (var (column, to) in new (string, object)[] { ("day", new DateOnly(2026, 1, 4)), ("at_time", new DateTime(2026, 1, 4)) })
        {
            foreach (var where in new[]
            {
                $"{column} >= @to - {Days}",
                $"@to - {Days} <= {column}",
                $"@to IS NULL OR {column} >= @to - {Days}",
                $"{column} BETWEEN @to - {Days} AND @to",
            })
            {
                var query = await engine.PrepareAsync($"SELECT id FROM db.deals WHERE {where} ORDER BY id");
                foreach (var n in new[] { 1, 2, 30 })
                {
                    var written = await engine.PrepareAsync(
                        $"SELECT id FROM db.deals WHERE {column} >= {(to is DateOnly ? "DATE '2026-01-04'" : "TIMESTAMP '2026-01-04 00:00:00'")} - INTERVAL '{n}' DAY"
                        + (where.Contains("BETWEEN", StringComparison.Ordinal) ? $" AND {column} <= DATE '2026-01-04'" : string.Empty) + " ORDER BY id");
                    var expected = await IdsAsync(engine, written, new { });
                    Assert.True(n < 30 || expected.Count > 1, $"{where} keeps {expected.Count}");
                    Assert.Equal(expected, await IdsAsync(engine, query, new { to, n }));
                }
            }
        }
    }

    /// <summary>
    /// A use that does give the parameter a type keeps it, and the test takes the first of them, so a
    /// value must still suit every use (D408).
    /// </summary>
    [Fact]
    public async Task A_value_must_still_suit_every_use()
    {
        await using var engine = await EngineAsync("poco", Poco());
        var either = await engine.PrepareAsync(
            "SELECT id FROM db.deals WHERE @x IS NULL OR id = @x OR score = @x ORDER BY id");

        Assert.Equal(["I32?", "I32?", "FP64?"], either.ParameterTypes.Select(t => t.ToString()));
        Assert.Equal([2], await IdsAsync(engine, either, new { x = 2 }));
        await Assert.ThrowsAsync<ParameterBindingException>(() => IdsAsync(engine, either, new { x = 1.5 }));
    }

    /// <summary>
    /// Where parameters stand on both sides of <c>IN</c> nothing says what any is. The refusal says
    /// how to tell it, and a <c>CAST</c> or a declared type is enough.
    /// </summary>
    [Fact]
    public async Task A_parameter_among_parameters_is_told_its_type()
    {
        await using var engine = await EngineAsync("poco", Poco());

        var refused = await Assert.ThrowsAsync<PlanningException>(
            async () => await engine.PrepareAsync("SELECT id FROM db.deals WHERE @me IN (@one, @two)"));
        Assert.Contains("@me has nothing beside it to give it a type. Write CAST(@me AS", refused.Message, StringComparison.Ordinal);

        var cast = await engine.PrepareAsync(
            "SELECT id FROM db.deals WHERE CAST(@me AS VARCHAR) IN (@one, @two) AND id < 3 ORDER BY id");
        Assert.Equal([1, 2], await IdsAsync(engine, cast, new { me = "b", one = "a", two = "b" }));
        Assert.Empty(await IdsAsync(engine, cast, new { me = "c", one = "a", two = "b" }));
    }

    /// <summary>A declared type reaches a parameter in <c>COALESCE</c>, which counts it once.</summary>
    [Fact]
    public async Task A_declared_type_holds_in_coalesce()
    {
        await using var engine = await EngineAsync("poco", Poco());
        var declared = await engine.PrepareAsync(
            "SELECT id FROM db.deals WHERE score = COALESCE(@least, 0) OR id = @id ORDER BY id",
            new PrepareOptions { ParameterTypes = [ChalkType.Float64(nullable: true), ChalkType.Int32()] });

        Assert.Equal(["FP64?", "I32"], declared.ParameterTypes.Select(t => t.ToString()));
        Assert.Equal([1, 2], await IdsAsync(engine, declared, new { least = 1.5, id = 1 }));
    }

    /// <summary>
    /// Every type in every place, and text in every function: one plan prepared without values serves a
    /// value and NULL, and a plan prepared with either gives the same rows.
    /// </summary>
    private static async Task CheckAsync(ChalkEngine engine)
    {
        var wrong = new List<string>();
        foreach (var (where, keeps) in Places)
        {
            foreach (var (column, cell, value) in Columns)
            {
                await CheckAsync(
                    engine, string.Format(CultureInfo.InvariantCulture, where, column), [value, null], (d, x) => keeps(cell(d), x), wrong);
            }
        }

        foreach (var (where, keeps) in TextPlaces)
        {
            await CheckAsync(engine, where, ["b", "B", " b ", "bb", string.Empty, null], (d, x) => keeps(d, (string?)x), wrong);
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong:\n" + string.Join("\n", wrong));
    }

    private static async Task CheckAsync(
        ChalkEngine engine, string where, object?[] values, Func<Deal, object?, bool?> keeps, List<string> wrong)
    {
        var sql = $"SELECT id FROM db.deals WHERE {where} ORDER BY id";
        try
        {
            var plain = await engine.PrepareAsync(sql);
            foreach (var x in values)
            {
                var parameters = new Dictionary<string, object?> { ["x"] = x };
                var expected = Deals.Where(d => keeps(d, x) is true).Select(d => d.Id).ToList();
                var hinted = await engine.PrepareAsync(sql, parameters);
                foreach (var prepared in new[] { plain, hinted })
                {
                    var actual = await IdsAsync(engine, prepared, parameters);
                    if (!expected.SequenceEqual(actual))
                    {
                        wrong.Add($"{sql} with {(x is string text ? $"'{text}'" : x ?? "NULL")}: "
                            + $"[{string.Join(",", actual)}] for [{string.Join(",", expected)}]");
                    }
                }
            }
        }
        catch (Exception refused) when (refused is ChalkException or ParameterBindingException)
        {
            wrong.Add($"{sql}: {refused.Message.ReplaceLineEndings(" ")}");
        }
    }

    /// <summary>
    /// A parameter answers as its value written out would, in every clause: each use of it above, over
    /// each of <paramref name="columns"/>, with a value and with NULL. The rows, and for <c>ORDER BY</c>
    /// their order, are those of the statement with a literal in its place.
    /// </summary>
    private static async Task CheckClausesAsync(ChalkEngine engine, params string[] columns)
    {
        var forms =
            from place in Columns
            where columns.Contains(place.Column)
            let number = Numbers.Contains(place.Column)
            let text = place.Column == "code"
            let date = Dates.Contains(place.Column)
            let values = Values.Concat(number ? NumberValues : text ? TextValues : date ? DateValues : [])
            let conditions = Conditions.Concat(number ? NumberConditions : text ? TextConditions : date ? DateConditions : [])
            from form in Clauses.SelectMany(clause => values.Concat(conditions).Select(use => (Clause: clause, Use: use)))
                .Concat(ConditionClauses.SelectMany(clause => conditions.Select(use => (Clause: clause, Use: use))))
            select (place.Column, place.Value, form.Clause, form.Use);
        var wrong = new System.Collections.Concurrent.ConcurrentBag<string>();
        var ran = 0;

        // A parameter beside price takes price's type, which a C# decimal and a column in a database differ in.
        var price = (await engine.PrepareAsync("SELECT id FROM db.deals WHERE price = @x")).ParameterTypes[0];

        await Parallel.ForEachAsync(forms, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (form, _) =>
        {
            var use = string.Format(CultureInfo.InvariantCulture, form.Use, form.Column);
            var sql = string.Format(CultureInfo.InvariantCulture, form.Clause, form.Column, use);
            foreach (var x in new[] { form.Value, null })
            {
                List<string> expected;
                try
                {
                    expected = await TextAsync(engine, await engine.PrepareAsync(WrittenOut(sql, form.Column, x, price)), null);
                }
                catch (ChalkException unsupported) when (unsupported.Message.Contains("window call", StringComparison.Ordinal))
                {
                    // A window over what a literal folds to, a constant, which has no plan of its own.
                    continue;
                }
                catch (ChalkException refusal)
                {
                    wrong.Add($"{WrittenOut(sql, form.Column, x, price)}: {refusal.Message.ReplaceLineEndings(" ")}");
                    continue;
                }

                try
                {
                    var actual = await TextAsync(
                        engine, await engine.PrepareAsync(sql), new Dictionary<string, object?> { ["x"] = x });
                    Interlocked.Increment(ref ran);
                    if (!expected.SequenceEqual(actual))
                    {
                        wrong.Add($"{sql} with {x ?? "NULL"}: [{string.Join(", ", actual)}] for [{string.Join(", ", expected)}]");
                    }
                }
                catch (Exception refusal) when (refusal is ChalkException or ParameterBindingException)
                {
                    wrong.Add($"{sql} with {x ?? "NULL"}: {refusal.Message.ReplaceLineEndings(" ")}");
                }
            }
        });

        Assert.True(wrong.IsEmpty, $"{wrong.Count} wrong, {ran} ran:\n" + string.Join("\n", wrong.Order(StringComparer.Ordinal)));
        Assert.True(ran > 200 * columns.Length, $"only {ran} ran");
    }

    /// <summary>The statement with its parameter written as a literal of the column's type.</summary>
    private static string WrittenOut(string sql, string column, object? x, ChalkType price)
    {
        var type = column switch
        {
            "id" => "INTEGER",
            "qty" => "BIGINT",
            "price" => $"DECIMAL({price.Precision}, {price.Scale})",
            "score" => "DOUBLE",
            "code" => "VARCHAR(10)",
            "day" => "DATE",
            "at_time" => "TIMESTAMP",
            _ => "BOOLEAN",
        };
        var literal = x switch
        {
            null => "NULL",
            string s => $"'{s}'",
            bool b => b ? "TRUE" : "FALSE",
            DateOnly d => $"DATE '{d:yyyy-MM-dd}'",
            DateTime t => $"TIMESTAMP '{t:yyyy-MM-dd HH:mm:ss}'",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => throw new ArgumentOutOfRangeException(nameof(x)),
        };
        return sql.Replace("@x", $"CAST({literal} AS {type})", StringComparison.Ordinal);
    }

    /// <summary>Every row as text, in the statement's order where it states one.</summary>
    private static async Task<List<string>> TextAsync(
        ChalkEngine engine, PreparedQuery prepared, IReadOnlyDictionary<string, object?>? parameters)
    {
        var rows = new List<string>();
        await using var run = parameters is null
            ? await engine.ExecuteAsync(prepared)
            : await engine.ExecuteAsync(prepared, parameters);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch)
                    .Select(row => string.Join('|', row.Select(v => v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v ?? "NULL"))));
            }
        }

        if (!prepared.Sql.Contains("ORDER BY", StringComparison.Ordinal))
        {
            rows.Sort(StringComparer.Ordinal);
        }

        return rows;
    }

    /// <summary>The database is sent the optional filter, and answers it.</summary>
    private static async Task SentAsync(ChalkEngine engine)
    {
        var prepared = await engine.PrepareAsync("SELECT code FROM db.deals WHERE @id IS NULL OR id = @id");

        var sent = Assert.Single(
            PlanWalker.Rels(prepared.Plan.Root), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;
        Assert.Contains("WHERE", sent, StringComparison.Ordinal);
        Assert.Contains("IS NULL OR", sent, StringComparison.Ordinal);
        Assert.Equal(["I32?", "I32?"], prepared.ParameterTypes.Select(t => t.ToString()));
    }

    private static async Task<List<int>> IdsAsync(ChalkEngine engine, PreparedQuery prepared, object parameters)
    {
        await using var run = await engine.ExecuteAsync(prepared, parameters);
        var ids = new List<int>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                ids.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch)
                    .Select(row => Convert.ToInt32(row[0], CultureInfo.InvariantCulture)));
            }
        }

        return ids;
    }

    private async Task<ChalkEngine> EngineAsync(
        string id, ISourceRuntime source, ExecutionEngine executor = ExecutionEngine.Vectorised)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "optional-filters-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = executor },
        });
    }

    private static PocoSource Poco() =>
        new PocoSourceBuilder("db", "db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("deals", Deals, t => t.UniqueKey(d => d.Id))
            .Build();

    /// <summary>The deals as a script every database here reads.</summary>
    private static string Script(string score, string atTime)
    {
        static string Text(object? value) => value switch
        {
            null => "NULL",
            string s => $"'{s}'",
            bool b => b ? "TRUE" : "FALSE",
            DateOnly d => $"'{d:yyyy-MM-dd}'",
            DateTime t => $"'{t:yyyy-MM-dd HH:mm:ss}'",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

        return "CREATE TABLE deals (id INTEGER NOT NULL PRIMARY KEY, qty BIGINT, price DECIMAL(10, 2), "
            + $"score {score}, code VARCHAR(10), day DATE, at_time {atTime}, flag BOOLEAN);"
            + string.Concat(Deals.Select(d =>
                $"INSERT INTO deals VALUES ({string.Join(", ", Columns.Select(c => Text(c.Cell(d))))});"));
    }

    private static readonly List<SqliteConnection> Alive = [];

    private static async Task<AdoSource> SqliteAsync()
    {
        var connection = $"Data Source=chalk-optional-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        await keep.OpenAsync();
        lock (Alive)
        {
            Alive.Add(keep);
        }

        await using var create = keep.CreateCommand();
        create.CommandText = Script("DOUBLE", "TIMESTAMP");
        await create.ExecuteNonQueryAsync();
        return new AdoSourceBuilder("db", () => new SqliteConnection(connection), "db")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private static async Task<ISourceRuntime> DuckDbAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-optional-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText = Script("DOUBLE", "TIMESTAMP");
        await create.ExecuteNonQueryAsync();
        return DuckDbSources.AddDuckDbSource("db", "DataSource=" + path, "db")
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables()
            .Build();
    }

    private static int databases;

    private async Task<AdoSource> PostgresAsync()
    {
        var connectionString = postgres.Fixture.CreateDatabase(
            $"optional_filters_{Environment.ProcessId}_{Interlocked.Increment(ref databases)}");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand(
            "DROP TABLE IF EXISTS deals; " + Script("DOUBLE PRECISION", "TIMESTAMP"), connection);
        await create.ExecuteNonQueryAsync();
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connectionString, "db")
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }
}
