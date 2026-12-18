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
/// The functions each preset claims for its own database (F323), run there and compared with Chalk
/// running them itself over the same rows in process. Each statement also says what the database
/// was sent: the function in that database's spelling, or nothing at all where it stays in Chalk.
/// </summary>
/// <remarks>
/// The rows are the edges the claims were measured at: a combining accent, a character outside the
/// Basic Multilingual Plane, case, a tab and a no-break space beside spaces, the empty string, NULL,
/// strings that go on past a prefix with U+10FFFF, the last code point,
/// and every character one of the three pattern languages reads specially — <c>%</c> and
/// <c>_</c> for <c>LIKE</c>, <c>!</c> for PostgreSQL's escape, <c>*</c>, <c>?</c> and <c>[</c>
/// for SQLite's <c>GLOB</c>. PostgreSQL runs twice: on the fixture's own database, and on one
/// created under en_US.UTF-8, where its <c>LIKE</c> still matches code points (D315).
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class FunctionPushdownTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private sealed record Word(int Id, string? S, double? N, decimal? D);

    private static readonly Word[] Rows =
    [
        new(1, "abc", 4.0, 1.5m), new(2, "xabcx", 2.5, -1.5m), new(3, "", 0.0, 2.5m), new(4, "  pad  ", -1.0, 0.5m),
        new(5, "üz\U0001D11Eab", 1.0, -2.5m), new(6, "ABC", 100.0, 3.0m), new(7, null, null, null), new(8, "a_b%c", 0.5, 0.4999m),
        new(9, "\tx\t", 3.0, -0.5m), new(10, "éb", 9.0, 1.0m), new(11, " y ", 7.0, 1.75m),
        new(12, "a*[b?", 1.5, -1.75m), new(13, "aXb%c", 2.0, 0.0m), new(14, "x!%c", 3.0, 9.5m), new(15, "a!b", 6.0, -9.5m),
        new(16, "a\U0010FFFF", 5.0, 0.25m), new(17, "a\U0010FFFFb", 8.0, 2.0m), new(18, "a\U0010FFFF\U0010FFFF", 0.25, 7.25m),

        // Doubles whose decimal digits round otherwise than their exact value: 655.925 is 655.92499999999995…
        // and 0.12499999999999999 is 0.12499999999999998612…; and DECIMAL midpoints at two places.
        new(19, "q", 655.925, 0.125m), new(20, "r", 0.12499999999999999, -0.125m),
    ];

    /// <summary>A statement, its parameter values, and what each dialect is sent; null where nothing is.</summary>
    private sealed record Case(string Sql, string? Sqlite, string? DuckDb, string? Postgres, params object?[][] Values)
    {
        public string? Sent(string engine) => engine switch
        {
            "sqlite" => Sqlite,
            "duckdb" => DuckDb,
            _ => Postgres,
        };
    }

    private static readonly Case[] StringCases =
    [
        new("SELECT id FROM words WHERE STARTS_WITH(s, 'a_')",
            "(\"s\" GLOB 'a_*')", "STARTS_WITH(\"s\", 'a_')", "(\"s\" LIKE 'a!_%' ESCAPE '!')"),
        new("SELECT id FROM words WHERE STARTS_WITH(s, 'a*[')",
            "(\"s\" GLOB 'a[*][[]*')", "STARTS_WITH(\"s\", 'a*[')", "(\"s\" LIKE 'a*[%' ESCAPE '!')"),
        new("SELECT id FROM words WHERE STARTS_WITH(s, 'a!')",
            "(\"s\" GLOB 'a!*')", "STARTS_WITH(\"s\", 'a!')", "(\"s\" LIKE 'a!!%' ESCAPE '!')"),
        new("SELECT id FROM words WHERE STARTS_WITH(s, 'a')",
            "(\"s\" GLOB 'a*')", "STARTS_WITH(\"s\", 'a')", "(\"s\" LIKE 'a%' ESCAPE '!')"),
        new("SELECT id FROM words WHERE STARTS_WITH(s, '')",
            "(\"s\" GLOB '*')", "STARTS_WITH(\"s\", '')", "(\"s\" LIKE '%' ESCAPE '!')"),
        new("SELECT id FROM words WHERE ENDS_WITH(s, '%c')",
            "(\"s\" GLOB '*%c')", "ENDS_WITH(\"s\", '%c')", "(\"s\" LIKE '%!%c' ESCAPE '!')"),
        new("SELECT id FROM words WHERE ENDS_WITH(s, 'b?')",
            "(\"s\" GLOB '*b[?]')", "ENDS_WITH(\"s\", 'b?')", "(\"s\" LIKE '%b?' ESCAPE '!')"),
        new("SELECT id FROM words WHERE ENDS_WITH(s, 'b')",
            "(\"s\" GLOB '*b')", "ENDS_WITH(\"s\", 'b')", "(\"s\" LIKE '%b' ESCAPE '!')"),
        new("SELECT id FROM words WHERE NOT STARTS_WITH(s, 'a') OR id = 7",
            "NOT (\"s\" GLOB 'a*')", "NOT STARTS_WITH(\"s\", 'a')", "NOT (\"s\" LIKE 'a%' ESCAPE '!')"),
        // SQLite: a range its index can seek, bounded by the byte FF, which UTF-8 never uses, so the
        // strings that go on past "a" with U+10FFFF are inside it.
        new("SELECT id FROM words WHERE STARTS_WITH(s, CAST(? AS VARCHAR))",
            "(\"s\" >= CAST(? AS VARCHAR) AND \"s\" < CAST(? AS VARCHAR) || CAST(X'FF' AS VARCHAR))",
            "STARTS_WITH(\"s\", CAST(? AS VARCHAR))", "LIKE REPLACE(REPLACE(REPLACE(",
            ["a_"], ["a*["], ["a!"], ["A"], [""], ["%"], ["a"], ["a\U0010FFFF"]),
        new("SELECT id FROM words WHERE ENDS_WITH(s, CAST(? AS VARCHAR))",
            "GLOB '*' || REPLACE(", "ENDS_WITH(\"s\", CAST(? AS VARCHAR))", "LIKE '%' || REPLACE(",
            ["%c"], ["b?"], ["!%c"], ["_c"], [""], ["́b"]),
        new("SELECT id, STARTS_WITH(s, 'x') FROM words",
            "(\"s\" GLOB 'x*')", "STARTS_WITH(\"s\", 'x')", "(\"s\" LIKE 'x%' ESCAPE '!')"),
        new("SELECT id FROM words WHERE POSITION('b' IN s) > 0",
            "INSTR(\"s\", 'b') > 0", "POSITION('b' IN \"s\") > 0", "POSITION('b' IN \"s\") > 0"),
        new("SELECT id, POSITION('b' IN s), POSITION('' IN s) FROM words",
            "INSTR(\"s\", 'b')", "POSITION('b' IN \"s\")", "POSITION('b' IN \"s\")"),
        new("SELECT id, REPLACE(s, 'a', 'zz'), REPLACE(s, '', 'q') FROM words",
            "REPLACE(\"s\", 'a', 'zz')", "REPLACE(\"s\", 'a', 'zz')", "REPLACE(\"s\", 'a', 'zz')"),
        new("SELECT id, LTRIM(s), RTRIM(s) FROM words",
            "LTRIM(\"s\")", "TRIM(LEADING ' ' FROM \"s\")", "TRIM(LEADING ' ' FROM \"s\")"),
    ];

    private static readonly Case[] ArithmeticCases =
    [
        // SQRT is written as POWER(x, 0.5). SQLite answers NULL for its NaN, PostgreSQL raises.
        new("SELECT id, SQRT(n), POWER(n, -1) FROM words", null, "POWER(\"n\", 0.5)", null),
        new("SELECT id, EXP(n * 1000) FROM words", "EXP(\"n\" * 1000)", "EXP(\"n\" * 1000)", null),
        new("SELECT id FROM words WHERE EXP(n) > 10", "EXP(\"n\") >", "EXP(\"n\") >", null),
        new("SELECT id, LN(n), LOG10(n) FROM words", null, null, null),
        new("SELECT id, SIGN(n) FROM words", null, null, null),
    ];

    /// <summary>
    /// F336, D388: a cast to an integer that drops a fraction rounds a decimal half away from zero and
    /// a double half to even in Chalk, as PostgreSQL and DuckDB cast them, so both are sent it as
    /// written; SQLite truncates, so it keeps the cast. TRUNCATE is claimed nowhere and stays in Chalk.
    /// The rows hold halves, quarters and their negatives, where the rules part company.
    /// </summary>
    private static readonly Case[] CastCases =
    [
        new("SELECT id, CAST(d AS INTEGER) FROM words",
            null, "CAST(\"d\" AS INTEGER)", "CAST(\"d\" AS INTEGER)"),
        new("SELECT id FROM words WHERE CAST(d AS INTEGER) = 1",
            null, "WHERE CAST(\"d\" AS INTEGER) = 1", "WHERE CAST(\"d\" AS INTEGER) = 1"),
        new("SELECT id FROM words WHERE CAST(d AS BIGINT) < 0",
            null, "CAST(\"d\" AS BIGINT) < 0", "CAST(\"d\" AS BIGINT) < 0"),
        new("SELECT id, CAST(n AS BIGINT) FROM words",
            null, "CAST(\"n\" AS BIGINT)", "CAST(\"n\" AS BIGINT)"),
        new("SELECT id FROM words WHERE CAST(n AS INTEGER) = 2",
            null, "WHERE CAST(\"n\" AS INTEGER) = 2", "WHERE CAST(\"n\" AS INTEGER) = 2"),
        // TRUNCATE is TRUNC in both, over a decimal to any digit count and a double to none (D388). A
        // decimal is read as a double, so each database's DECIMAL scale prints alike.
        new("SELECT id, CAST(TRUNCATE(d, 1) AS DOUBLE) FROM words",
            null, "TRUNC(\"d\", 1)", "TRUNC(\"d\", 1)"),
        new("SELECT id, CAST(TRUNCATE(d * 1000, -2) AS DOUBLE) FROM words",
            null, "TRUNC(\"d\" * 1000, -2)", "TRUNC(\"d\" * 1000, -2)"),
        new("SELECT id FROM words WHERE TRUNCATE(d) = -1",
            null, "WHERE TRUNC(\"d\") = -1.0000", "WHERE TRUNC(\"d\") = -1.0000"),
        new("SELECT id, TRUNCATE(n) FROM words",
            null, "TRUNC(\"n\")", "TRUNC(\"n\")"),
        new("SELECT id, CAST(TRUNCATE(d) AS INTEGER) FROM words",
            null, "CAST(TRUNC(\"d\") AS INTEGER)", "CAST(TRUNC(\"d\") AS INTEGER)"),
        // A double to a digit count stays here: PostgreSQL has no TRUNC for it, and DuckDB scales it
        // by a power of ten first, where ChalkQL truncates the exact value.
        new("SELECT id, TRUNCATE(n, 1) FROM words", null, null, null),

        // F354: a double cast to a DECIMAL stays here: both cast its decimal digits, 655.925 to 655.93 and
        // 0.12499999999999999 to 0.13, where ChalkQL casts its exact value, to 655.92 and 0.12.
        new("SELECT id, CAST(n AS DECIMAL(10, 2)) FROM words", null, null, null),
        new("SELECT id FROM words WHERE CAST(n AS DECIMAL(10, 2)) = 655.92", null, null, null),
        new("SELECT id, CAST(n AS DECIMAL(24, 18)) FROM words", null, null, null),

        // F355: a DECIMAL cast to a narrower scale is sent where it is rounded half away from zero, as in
        // ChalkQL (-0.125 to -0.13, 0.4999 to 0.50); SQLite does not round it, so it stays here.
        new("SELECT id, CAST(d AS DECIMAL(10, 2)) FROM words",
            null, "CAST(\"d\" AS DECIMAL(10, 2))", "CAST(\"d\" AS DECIMAL(10, 2))"),

        // F363, D390: PostgreSQL is sent a comparison of rows as written, which it seeks an index to;
        // SQLite and DuckDB the comparisons of its values, the first pair's bound in front.
        new("SELECT id FROM words WHERE (n, id) > (2.0, 5)",
            "WHERE \"n\" >= 2.0E0 AND (\"n\" > 2.0E0 OR \"n\" = 2.0E0 AND \"id\" > 5)",
            "WHERE \"n\" >= 2.0E0 AND (\"n\" > 2.0E0 OR \"n\" = 2.0E0 AND \"id\" > 5)",
            "WHERE (\"n\", \"id\") > (2.0E0, 5)"),
        new("SELECT id FROM words WHERE (id, n) <> (3, 0.0)", "WHERE \"id\" <> 3 OR \"n\" <> 0E0", "WHERE \"id\" <> 3 OR \"n\" <> 0E0", "WHERE \"id\" <> 3 OR \"n\" <> 0E0"),

        // FLOOR and CEIL are claimed nowhere and stay here. Written with TRUNCATE, as numbers.md suggests,
        // a select list's FLOOR or CEIL is sent to PostgreSQL and DuckDB, over a decimal and a double;
        // SQLite has no TRUNC and keeps it. A decimal is read as a double, as above.
        new("SELECT id, CAST(CASE WHEN d < TRUNCATE(d) THEN TRUNCATE(d) - 1 ELSE TRUNCATE(d) END AS DOUBLE) FROM words",
            null, "CASE WHEN \"d\" < TRUNC(\"d\") THEN TRUNC(\"d\") - 1", "CASE WHEN \"d\" < TRUNC(\"d\") THEN TRUNC(\"d\") - 1"),
        new("SELECT id, CAST(CASE WHEN d > TRUNCATE(d) THEN TRUNCATE(d) + 1 ELSE TRUNCATE(d) END AS DOUBLE) FROM words",
            null, "CASE WHEN \"d\" > TRUNC(\"d\") THEN TRUNC(\"d\") + 1", "CASE WHEN \"d\" > TRUNC(\"d\") THEN TRUNC(\"d\") + 1"),
        new("SELECT id, CASE WHEN n < TRUNCATE(n) THEN TRUNCATE(n) - 1 ELSE TRUNCATE(n) END FROM words",
            null,
            "CASE WHEN \"n\" < TRUNC(\"n\") THEN TRUNC(\"n\") - 1 ELSE TRUNC(\"n\") END",
            "CASE WHEN \"n\" < TRUNC(\"n\") THEN TRUNC(\"n\") - 1 ELSE TRUNC(\"n\") END"),
        new("SELECT id, CASE WHEN n > TRUNCATE(n) THEN TRUNCATE(n) + 1 ELSE TRUNCATE(n) END FROM words",
            null,
            "CASE WHEN \"n\" > TRUNC(\"n\") THEN TRUNC(\"n\") + 1 ELSE TRUNC(\"n\") END",
            "CASE WHEN \"n\" > TRUNC(\"n\") THEN TRUNC(\"n\") + 1 ELSE TRUNC(\"n\") END"),
        // F361: in a WHERE, the planner makes the comparison a CASE of comparisons, which PostgreSQL
        // and DuckDB are sent whole; SQLite has no TRUNC and keeps it. A range in its place is sent to
        // every database.
        new("SELECT id FROM words WHERE CASE WHEN d < TRUNCATE(d) THEN TRUNCATE(d) - 1 ELSE TRUNCATE(d) END = -2",
            null,
            "WHERE CASE WHEN \"d\" < TRUNC(\"d\") THEN TRUNC(\"d\") - 1",
            "WHERE CASE WHEN \"d\" < TRUNC(\"d\") THEN TRUNC(\"d\") - 1"),
        // F361: a CASE that answers a constant becomes a truth test over a nullable column, true for
        // the row whose column is NULL, and every database is sent it. A CASE over EXP stays a CASE,
        // sent whole to SQLite and DuckDB; PostgreSQL is not sent EXP, and keeps it.
        new("SELECT id FROM words WHERE CASE WHEN d < 1 THEN 1 ELSE 2 END = 2",
            "WHERE \"d\" < 1.0000 IS NOT TRUE",
            "WHERE \"d\" < 1.0000 IS NOT TRUE",
            "WHERE \"d\" < 1.0000 IS NOT TRUE"),
        new("SELECT id FROM words WHERE CASE WHEN n < 1 THEN 1 ELSE 2 END = 2",
            "WHERE \"n\" < 1.0E0 IS NOT TRUE", "WHERE \"n\" < 1.0E0 IS NOT TRUE", "WHERE \"n\" < 1.0E0 IS NOT TRUE"),
        new("SELECT id FROM words WHERE CASE WHEN n < 3 THEN EXP(n) ELSE n END > 2",
            "WHERE CASE WHEN \"n\" < 3.0E0 THEN EXP(\"n\") > 2.0E0 ELSE \"n\" > 2.0E0 END",
            "WHERE CASE WHEN \"n\" < 3.0E0 THEN EXP(\"n\") > 2.0E0 ELSE \"n\" > 2.0E0 END",
            null),
        new("SELECT id FROM words WHERE CASE WHEN n < 3 THEN EXP(n) > 2 ELSE n IS NULL END",
            "WHERE CASE WHEN \"n\" < 3.0E0 THEN EXP(\"n\") > 2.0E0 ELSE \"n\" IS NULL END",
            "WHERE CASE WHEN \"n\" < 3.0E0 THEN EXP(\"n\") > 2.0E0 ELSE \"n\" IS NULL END",
            null),
        // F362, D389: a comparison with a constant is sent over the column, the constant moved to the
        // column's type, and FLOOR and CEIL compared with one are sent as the range they stand for.
        new("SELECT id FROM words WHERE id >= 2.5", "WHERE \"id\" >= 3", "WHERE \"id\" >= 3", "WHERE \"id\" >= 3"),
        new("SELECT id FROM words WHERE FLOOR(d) = -2", "WHERE \"d\" >= -2.0000 AND \"d\" < -1.0000", "WHERE \"d\" >= -2.0000 AND \"d\" < -1.0000", "WHERE \"d\" >= -2.0000 AND \"d\" < -1.0000"),
        new("SELECT id FROM words WHERE CEIL(n) <= 2", "WHERE \"n\" <= 2.0E0", "WHERE \"n\" <= 2.0E0", "WHERE \"n\" <= 2.0E0"),
        new("SELECT id FROM words WHERE d >= -2 AND d < -1",
            "WHERE \"d\" >= -2.0000 AND \"d\" < -1.0000",
            "WHERE \"d\" >= -2.0000 AND \"d\" < -1.0000",
            "WHERE \"d\" >= -2.0000 AND \"d\" < -1.0000"),
        new("SELECT id FROM words WHERE n > 0 AND n <= 1",
            "WHERE \"n\" > 0E0 AND \"n\" <= 1.0E0", "WHERE \"n\" > 0E0 AND \"n\" <= 1.0E0", "WHERE \"n\" > 0E0 AND \"n\" <= 1.0E0"),
    ];

    [Fact]
    public Task The_string_functions_run_in_each_database_and_answer_as_chalk() =>
        CheckAsync(StringCases, "strings", locale: false);

    /// <summary>
    /// The same under en_US.UTF-8, where PostgreSQL orders strings by language but its LIKE, and
    /// its POSITION and REPLACE, still compare code points. Skips, saying so, where the server has
    /// no such locale.
    /// </summary>
    [Fact]
    public Task The_string_functions_answer_as_chalk_in_postgresql_under_a_locale() =>
        CheckAsync(StringCases, "locale", locale: true);

    [Fact]
    public Task Arithmetic_runs_only_where_it_answers_as_chalk() =>
        CheckAsync(ArithmeticCases, "arithmetic", locale: false);

    [Fact]
    public Task A_cast_to_an_integer_rounds_in_each_database_as_in_chalk() =>
        CheckAsync(CastCases, "casts", locale: false);

    /// <summary>
    /// F363, D390: a comparison of rows answers as SQL defines it, in process and over each database:
    /// left to right, the first pair that differs decides, a NULL in that pair leaves the answer
    /// unknown, and <c>&lt;&gt;</c> holds where any pair differs. Each statement's rows are held to the
    /// rows <see cref="RowComparison"/> picks from the same data, NULLs, ties and parameters among them.
    /// </summary>
    [Fact]
    public async Task A_comparison_of_rows_answers_as_sql_defines_it_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = await RowEnginesAsync("rows");

        (string Where, object?[] Values, Func<Word, IComparable?[]> Row, IComparable?[] Than, string Op)[] cases =
        [
            ("(n, id) > (2.0, 5)", [], r => [r.N, r.Id], [2.0, 5], ">"),
            ("(n, id) >= (2.0, 13)", [], r => [r.N, r.Id], [2.0, 13], ">="),
            ("(n, id) < (1.0, 5)", [], r => [r.N, r.Id], [1.0, 5], "<"),
            ("(d, id) <= (0.5, 4)", [], r => [r.D, r.Id], [0.5m, 4], "<="),
            ("(n, d, id) > (3.0, 9.5, 14)", [], r => [r.N, r.D, r.Id], [3.0, 9.5m, 14], ">"),
            ("(n, d, id) >= (3.0, -0.5, 9)", [], r => [r.N, r.D, r.Id], [3.0, -0.5m, 9], ">="),
            ("(id, n) <> (3, 0.0)", [], r => [r.Id, r.N], [3, 0.0], "<>"),
            ("(n, id) <> (2.0, 13)", [], r => [r.N, r.Id], [2.0, 13], "<>"),
            ("(n, id) > (?, ?)", [2.0, 5], r => [r.N, r.Id], [2.0, 5], ">"),
            ("(n, id) <= (?, ?)", [3.0, 9], r => [r.N, r.Id], [3.0, 9], "<="),
            // Rows of constants are folded while planning, as the comparisons they stand for: a NULL
            // in the deciding pair leaves the answer unknown, and it is not TRUE.
            ("(CAST(NULL AS INTEGER), 3) > (0, 0)", [], _ => [null, 3], [0, 0], ">"),
            ("(1, 2) < (1, 3)", [], _ => [1, 2], [1, 3], "<"),
            ("(CAST(NULL AS DOUBLE), id) > (2.0, 5)", [], r => [null, r.Id], [2.0, 5], ">"),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (where, values, row, than, op) in cases)
            {
                var expected = string.Join(
                    " ",
                    Rows.Where(r => RowComparison(row(r), than, op) == true)
                        .Select(r => r.Id.ToString(CultureInfo.InvariantCulture))
                        .Order(StringComparer.Ordinal));
                foreach (var (name, engine) in engines)
                {
                    var answer = await AnswerAsync(engine, "SELECT id FROM words WHERE " + where, values, ct);
                    if (answer != expected)
                    {
                        failures.Add($"{name}: WHERE {where} answered [{answer}] where [{expected}] was expected");
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// F363, D390: keyset paging, the use a row comparison is for. Each page asks for the rows after
    /// the last one the page before ended on, <c>(n, id) &gt; (?, ?)</c> in <c>ORDER BY n, id</c>, and
    /// the pages together are the whole ordered list, ties on <c>n</c> broken by <c>id</c>, with
    /// nothing skipped and nothing twice, in process and over each database.
    /// </summary>
    [Fact]
    public async Task Keyset_pages_over_a_row_comparison_join_up_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = await RowEnginesAsync("pages");
        var whole = Rows.Where(r => r.N is not null).OrderBy(r => r.N).ThenBy(r => r.Id).Select(r => r.Id).ToList();
        var failures = new List<string>();
        try
        {
            foreach (var (name, engine) in engines)
            {
                var first = await engine.PrepareAsync(
                    "SELECT id, n FROM words WHERE n IS NOT NULL ORDER BY n, id LIMIT 4", ct: ct);
                var next = await engine.PrepareAsync(
                    "SELECT id, n FROM words WHERE n IS NOT NULL AND (n, id) > (?, ?) ORDER BY n, id LIMIT 4", ct: ct);
                var seen = new List<int>();
                var page = await PageAsync(engine, first, [], ct);
                while (page.Count > 0 && seen.Count <= Rows.Length)
                {
                    seen.AddRange(page.Select(p => p.Id));
                    var (id, n) = page[^1];
                    page = await PageAsync(engine, next, [n, id], ct);
                }

                if (!seen.SequenceEqual(whole))
                {
                    failures.Add($"{name}: pages gave [{string.Join(" ", seen)}] where [{string.Join(" ", whole)}] was expected");
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// F363, D390: where the statement pins a row's first value to the constant it is compared with,
    /// PostgreSQL is sent the rest of the row, which it seeks an index to from the pin; and the rows
    /// are those SQL's row comparison picks. A parameter is not pinned so: each placeholder, a named
    /// one written twice included, is a parameter of its own.
    /// </summary>
    [Fact]
    public async Task A_value_the_statement_pins_is_dropped_from_the_row_it_is_compared_in()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await PostgresEngineAsync(
            "pg-pinned", postgres.Fixture.CreateDatabase($"function_pushdown_pinned_{Environment.ProcessId}"));
        const string sql = "SELECT id FROM words WHERE n = 3.0 AND (n, id) > (3.0, @i)";
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        var sent = string.Join(
            " | ",
            PlanWalker.Rels(prepared.Plan.Root)
                .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                .Select(r => r.RemoteQuery.QueryText));
        Assert.Contains("\"id\" > ?", sent);
        Assert.DoesNotContain("(\"n\", \"id\")", sent);

        var ids = new List<int>();
        await using (var run = await engine.ExecuteAsync(prepared, new { i = 9 }, ct: ct))
        {
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    ids.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)));
                }
            }
        }

        Assert.Equal(
            Rows.Where(r => r.N == 3.0 && RowComparison([r.N, r.Id], [3.0, 9], ">") == true).Select(r => r.Id).Order(),
            ids.Order());
    }

    /// <summary>
    /// F363, D390: keyset paging backwards, as a Relay <c>last</c>/<c>before</c> page asks: the rows
    /// before the first one the page after began on, <c>(n, id) &lt; (?, ?)</c> in <c>ORDER BY n DESC,
    /// id DESC</c>, starting from the end. The pages together are the whole ordered list read from its
    /// end, nothing skipped and nothing twice, in process, over an index read backwards, and over each
    /// database.
    /// </summary>
    [Fact]
    public async Task Keyset_pages_backwards_over_a_row_comparison_join_up_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = await RowEnginesAsync("back");
        var whole = Rows.Where(r => r.N is not null).OrderByDescending(r => r.N).ThenByDescending(r => r.Id).Select(r => r.Id).ToList();
        var failures = new List<string>();
        try
        {
            foreach (var (name, engine) in engines)
            {
                var last = await engine.PrepareAsync(
                    "SELECT id, n FROM words WHERE n IS NOT NULL ORDER BY n DESC, id DESC LIMIT 4", ct: ct);
                var before = await engine.PrepareAsync(
                    "SELECT id, n FROM words WHERE n IS NOT NULL AND (n, id) < (?, ?) ORDER BY n DESC, id DESC LIMIT 4", ct: ct);
                var seen = new List<int>();
                var page = await PageAsync(engine, last, [], ct);
                while (page.Count > 0 && seen.Count <= Rows.Length)
                {
                    seen.AddRange(page.Select(p => p.Id));
                    var (id, n) = page[^1];
                    page = await PageAsync(engine, before, [n, id], ct);
                }

                if (!seen.SequenceEqual(whole))
                {
                    failures.Add($"{name}: pages gave [{string.Join(" ", seen)}] where [{string.Join(" ", whole)}] was expected");
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// F364: keyset paging over a nullable key, by <c>COALESCE(n, 0)</c> written the same way in the
    /// row and in <c>ORDER BY</c>. The pages together are every row in that order, NULLs at zero, in
    /// process and over each database, and PostgreSQL is sent the <c>COALESCE</c> as written, which an
    /// index on it matches, and not the <c>CASE</c> it stands for.
    /// </summary>
    [Fact]
    public async Task Keyset_pages_over_a_coalesce_join_up_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = await RowEnginesAsync("coalesce");
        var whole = Rows.OrderBy(r => r.N ?? 0).ThenBy(r => r.Id).Select(r => r.Id).ToList();
        var failures = new List<string>();
        try
        {
            foreach (var (name, engine) in engines)
            {
                var first = await engine.PrepareAsync(
                    "SELECT id, COALESCE(n, 0) AS n FROM words ORDER BY COALESCE(n, 0), id LIMIT 4", ct: ct);
                var next = await engine.PrepareAsync(
                    "SELECT id, COALESCE(n, 0) AS n FROM words WHERE (COALESCE(n, 0), id) > (@n, @id)"
                    + " ORDER BY COALESCE(n, 0), id LIMIT 4",
                    ct: ct);
                var seen = new List<int>();
                var page = await PageAsync(engine, first, [], ct);
                while (page.Count > 0 && seen.Count <= Rows.Length)
                {
                    seen.AddRange(page.Select(p => p.Id));
                    var (id, n) = page[^1];
                    page = await PageAsync(engine, next, [n, id], ct);
                }

                if (!seen.SequenceEqual(whole))
                {
                    failures.Add($"{name}: pages gave [{string.Join(" ", seen)}] where [{string.Join(" ", whole)}] was expected");
                }

                if (name == "postgresql")
                {
                    var text = string.Join(
                        " | ",
                        PlanWalker.Rels(next.Plan.Root)
                            .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                            .Select(r => r.RemoteQuery.QueryText));
                    if (!text.Contains("(COALESCE(\"n\", ", StringComparison.Ordinal) || text.Contains("CASE", StringComparison.Ordinal))
                    {
                        failures.Add($"{name}: the page was sent as {text}");
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// F365: a row comparison written out as the comparisons of its values, each named value written
    /// in every place it is compared, as a grid library and HotChocolate's <c>ToPageAsync</c> page by
    /// keyset: with the first pair's bound in front, flat, including equality last, with a pair
    /// compared the other way, and HotChocolate's own page as EF Core sent it. Each answers as the row comparison it is, in process and over each
    /// database, and PostgreSQL is sent the row.
    /// </summary>
    [Fact]
    public async Task A_row_comparison_written_out_answers_as_the_row_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = await RowEnginesAsync("written");
        (string Where, Func<int, double?, bool?> Oracle, object?[] Values, string Sent)[] cases =
        [
            ("n >= @n AND (n > @n OR (n = @n AND id > @id))",
                (id, n) => RowComparison([n, id], [3.0, 9], ">"), [3.0, 9], "(\"n\", \"id\") > (?, ?)"),
            ("n > @n OR (n = @n AND id > @id)",
                (id, n) => RowComparison([n, id], [3.0, 9], ">"), [3.0, 9], "(\"n\", \"id\") > (?, ?)"),
            ("n < @n OR (n = @n AND id <= @id)",
                (id, n) => RowComparison([n, id], [3.0, 9], "<="), [3.0, 9], "(\"n\", \"id\") <= (?, ?)"),
            ("n > @n OR (n = @n AND id < @id)",
                (id, n) => RowComparison([n, 9], [3.0, id], ">"), [3.0, 9], "(\"n\", ?) > (?, \"id\")"),
            // HotChocolate's page for ORDER BY n DESC, id with the key added again, as EF Core sent it.
            ("n < @value OR (n = @value AND id > @value3) OR (n = @value AND id = @value3 AND id > @value6)",
                (id, n) => RowComparison([n, 9, 9], [3.0, id, id], "<"), [3.0, 9, 9], "(\"n\", ?, ?) < (?, \"id\", \"id\")"),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (name, engine) in engines)
            {
                foreach (var (where, oracle, values, sent) in cases)
                {
                    var expected = string.Join(
                        " ",
                        Rows.Where(r => oracle(r.Id, r.N) == true)
                            .Select(r => r.Id.ToString(CultureInfo.InvariantCulture))
                            .Order(StringComparer.Ordinal));
                    var sql = "SELECT id FROM words WHERE " + where;
                    var answer = await AnswerAsync(engine, sql, values, ct);
                    if (answer != expected)
                    {
                        failures.Add($"{name}: {where} answered [{answer}] where [{expected}] was expected");
                    }

                    if (name == "postgresql")
                    {
                        var prepared = await engine.PrepareAsync(sql, ct: ct);
                        var text = string.Join(
                            " | ",
                            PlanWalker.Rels(prepared.Plan.Root)
                                .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                                .Select(r => r.RemoteQuery.QueryText));
                        if (!text.Contains(sent, StringComparison.Ordinal) || text.Contains(" OR ", StringComparison.Ordinal))
                        {
                            failures.Add($"{name}: {where} was sent as {text}, not as {sent}");
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// F363, D390: keyset paging over a mixed order, <c>ORDER BY n, id DESC</c>, written as a row
    /// comparison with each parameter on the side its column is not, <c>(n, ?) &gt; (?, id)</c>. Each
    /// parameter takes the type of the value it is paired with, so the statement plans with plain
    /// parameters; its rows are the ones SQL's rule picks, and the pages together are the whole list in
    /// that order, in process and over each database.
    /// </summary>
    [Fact]
    public async Task Keyset_pages_over_a_mixed_order_join_up_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = await RowEnginesAsync("mixed");
        var whole = Rows.Where(r => r.N is not null).OrderBy(r => r.N).ThenByDescending(r => r.Id).Select(r => r.Id).ToList();
        var expected = string.Join(
            " ",
            Rows.Where(r => RowComparison([r.N, 13], [2.0, r.Id], ">") == true)
                .Select(r => r.Id.ToString(CultureInfo.InvariantCulture))
                .Order(StringComparer.Ordinal));
        var failures = new List<string>();
        try
        {
            foreach (var (name, engine) in engines)
            {
                var answer = await AnswerAsync(engine, "SELECT id FROM words WHERE (n, ?) > (?, id)", [13, 2.0], ct);
                if (answer != expected)
                {
                    failures.Add($"{name}: (n, 13) > (2.0, id) answered [{answer}] where [{expected}] was expected");
                }

                var first = await engine.PrepareAsync(
                    "SELECT id, n FROM words WHERE n IS NOT NULL ORDER BY n, id DESC LIMIT 4", ct: ct);
                var next = await engine.PrepareAsync(
                    "SELECT id, n FROM words WHERE n IS NOT NULL AND (n, ?) > (?, id) ORDER BY n, id DESC LIMIT 4", ct: ct);
                var seen = new List<int>();
                var page = await PageAsync(engine, first, [], ct);
                while (page.Count > 0 && seen.Count <= Rows.Length)
                {
                    seen.AddRange(page.Select(p => p.Id));
                    var (id, n) = page[^1];
                    page = await PageAsync(engine, next, [id, n], ct);
                }

                if (!seen.SequenceEqual(whole))
                {
                    failures.Add($"{name}: pages gave [{string.Join(" ", seen)}] where [{string.Join(" ", whole)}] was expected");
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static async Task<List<(int Id, double N)>> PageAsync(
        ChalkEngine engine, PreparedQuery query, object?[] values, CancellationToken ct)
    {
        var rows = new List<(int Id, double N)>();
        await using var run = await engine.ExecuteAsync(query, values, ct: ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                foreach (var row in Chalk.Arrow.RecordBatchExtensions.ToRows(batch))
                {
                    rows.Add((Convert.ToInt32(row[0], CultureInfo.InvariantCulture), Convert.ToDouble(row[1], CultureInfo.InvariantCulture)));
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// SQL's comparison of two rows, as PostgreSQL documents it: left to right, the first pair that
    /// differs or holds a NULL decides, a NULL leaving the answer unknown. <c>&lt;&gt;</c> is any pair
    /// differing: true if one does, unknown if none does but one holds a NULL.
    /// </summary>
    private static bool? RowComparison(IComparable?[] left, IComparable?[] right, string op)
    {
        if (op == "<>")
        {
            var unknown = false;
            for (var i = 0; i < left.Length; i++)
            {
                if (left[i] is null || right[i] is null)
                {
                    unknown = true;
                }
                else if (left[i]!.CompareTo(right[i]) != 0)
                {
                    return true;
                }
            }

            return unknown ? null : false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] is null || right[i] is null)
            {
                return null;
            }

            var order = left[i]!.CompareTo(right[i]);
            if (order != 0)
            {
                return op is ">" or ">=" ? order > 0 : order < 0;
            }
        }

        return op is ">=" or "<=";
    }

    private async Task<List<(string Name, ChalkEngine Engine)>> RowEnginesAsync(string id)
    {
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("poco", await EngineAsync(
                $"poco-{id}", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build())),
            // The same rows under an ordered index on (n, id): a row comparison over them seeks the
            // index to its leading bound, and the row comparison checks the ties (F363, D390).
            ("poco indexed", await EngineAsync(
                $"poco-indexed-{id}",
                new PocoSourceBuilder("db")
                    .NamingPolicy(PocoNamingPolicy.SnakeCase)
                    .AddTable("words", Rows, t => t.Index(r => r.N, r => r.Id))
                    .Build())),
            ("sqlite", await EngineAsync($"sqlite-{id}", Sqlite())),
            ("duckdb", await EngineAsync(
                $"duckdb-{id}",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                $"pg-{id}", postgres.Fixture.CreateDatabase($"function_pushdown_{id}_{Environment.ProcessId}"))));
        }

        return engines;
    }

    /// <summary>
    /// F362, D389: a comparison with a constant is planned over the column, not over a cast of it or
    /// its FLOOR or CEIL, and answers exactly as the comparison it replaces. Each statement's rows are
    /// held to the rows a C# predicate picks from the same data, in process and over each database:
    /// an INTEGER against fractions, a nullable DECIMAL against a longer scale, and FLOOR and CEIL over
    /// a DECIMAL, a double and an expression, NULLs and negatives among them.
    /// </summary>
    [Fact]
    public async Task A_comparison_with_a_constant_answers_as_computed_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("poco", await EngineAsync(
                "poco-compare", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build())),
            ("sqlite", await EngineAsync("sqlite-compare", Sqlite())),
            ("duckdb", await EngineAsync(
                "duckdb-compare",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                "pg-compare", postgres.Fixture.CreateDatabase($"function_pushdown_compare_{Environment.ProcessId}"))));
        }

        (string Where, Func<Word, bool> Picks)[] cases =
        [
            ("id >= 2.5", r => r.Id >= 2.5m),
            ("id > 2.5", r => r.Id > 2.5m),
            ("id <= 2.5", r => r.Id <= 2.5m),
            ("id < 2.5", r => r.Id < 2.5m),
            ("id = 2.5", _ => false),
            ("id <> 2.5", _ => true),
            ("NOT (id = 2.5)", _ => true),
            ("id IN (2.5, 3, 4.0)", r => r.Id is 3 or 4),
            ("id BETWEEN 2.5 AND 7.5", r => r.Id is >= 3 and <= 7),
            ("id < 1E20", _ => true),
            ("d >= 0.12345", r => r.D is { } d && d >= 0.12345m),
            ("d < -0.12345", r => r.D is { } d && d < -0.12345m),
            ("d = 0.12345", _ => false),
            ("NOT (d = 0.12345)", r => r.D is not null),
            ("FLOOR(d) = -2", r => r.D is { } d && Math.Floor(d) == -2m),
            ("FLOOR(d) <> -2", r => r.D is { } d && Math.Floor(d) != -2m),
            ("NOT (FLOOR(d) = 1)", r => r.D is { } d && Math.Floor(d) != 1m),
            ("FLOOR(d) >= 2.5", r => r.D is { } d && Math.Floor(d) >= 2.5m),
            ("FLOOR(d) < 1", r => r.D is { } d && Math.Floor(d) < 1m),
            ("CEIL(d) = 2", r => r.D is { } d && Math.Ceiling(d) == 2m),
            ("CEIL(d) <= -1", r => r.D is { } d && Math.Ceiling(d) <= -1m),
            ("CEIL(d) > 0.5", r => r.D is { } d && Math.Ceiling(d) > 0.5m),
            ("FLOOR(d) IN (0, 9)", r => r.D is { } d && Math.Floor(d) is 0m or 9m),
            ("FLOOR(d) BETWEEN -2 AND 1", r => r.D is { } d && Math.Floor(d) is >= -2m and <= 1m),
            ("FLOOR(n) = 2", r => r.N is { } n && Math.Floor(n) == 2),
            ("FLOOR(n) <> 2", r => r.N is { } n && Math.Floor(n) != 2),
            ("CEIL(n) > 3", r => r.N is { } n && Math.Ceiling(n) > 3),
            ("CEIL(n) >= 2.5", r => r.N is { } n && Math.Ceiling(n) >= 2.5),
            ("FLOOR(n) < 1", r => r.N is { } n && Math.Floor(n) < 1),
            ("FLOOR(n - 3) = -3", r => r.N is { } n && Math.Floor(n - 3) == -3),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (where, picks) in cases)
            {
                var expected = string.Join(
                    " ",
                    Rows.Where(picks).Select(r => r.Id.ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));
                foreach (var (name, engine) in engines)
                {
                    var answer = await AnswerAsync(engine, "SELECT id FROM words WHERE " + where, [], ct);
                    if (answer != expected)
                    {
                        failures.Add($"{name}: WHERE {where} answered [{answer}] where [{expected}] was expected");
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// FLOOR and CEIL written with TRUNCATE, as numbers.md suggests for sending them to a database,
    /// answer as FLOOR and CEIL do, over a decimal and over a double, negatives and whole numbers
    /// among them; and each range it suggests in their place in a WHERE keeps the same rows.
    /// </summary>
    [Fact]
    public async Task Floor_and_ceil_written_with_truncate_or_as_a_range_answer_as_floor_and_ceil()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync(
            "poco-floor", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build());

        static string Floor(string x) => $"CASE WHEN {x} < TRUNCATE({x}) THEN TRUNCATE({x}) - 1 ELSE TRUNCATE({x}) END";
        static string Ceil(string x) => $"CASE WHEN {x} > TRUNCATE({x}) THEN TRUNCATE({x}) + 1 ELSE TRUNCATE({x}) END";

        (string BuiltIn, string Written)[] pairs =
        [
            ("SELECT id, CAST(FLOOR(d) AS DOUBLE), CAST(CEIL(d) AS DOUBLE) FROM words",
                $"SELECT id, CAST({Floor("d")} AS DOUBLE), CAST({Ceil("d")} AS DOUBLE) FROM words"),
            ("SELECT id, FLOOR(n - 3), CEIL(n - 3) FROM words",
                $"SELECT id, {Floor("(n - 3)")}, {Ceil("(n - 3)")} FROM words"),
            ("SELECT id FROM words WHERE FLOOR(d) = -2", "SELECT id FROM words WHERE d >= -2 AND d < -1"),
            ("SELECT id FROM words WHERE CEIL(d) = 2", "SELECT id FROM words WHERE d > 1 AND d <= 2"),
            ("SELECT id FROM words WHERE FLOOR(n) < 1", "SELECT id FROM words WHERE n < 1"),
            ("SELECT id FROM words WHERE FLOOR(n) >= 5", "SELECT id FROM words WHERE n >= 5"),
            ("SELECT id FROM words WHERE CEIL(n) > 3", "SELECT id FROM words WHERE n > 3"),
            ("SELECT id FROM words WHERE CEIL(n) <= 2", "SELECT id FROM words WHERE n <= 2"),
        ];
        foreach (var (builtIn, written) in pairs)
        {
            var expected = await AnswerAsync(engine, builtIn, [], ct);
            Assert.NotEqual(string.Empty, expected);
            Assert.Equal(expected, await AnswerAsync(engine, written, [], ct));
        }
    }

    /// <summary>
    /// D388: what ChalkQL answers itself, over constants as over a column. A cast to an integer and
    /// ROUND round a decimal half away from zero and a double half to even, on its exact value, folded
    /// by ChalkQL's rule and not Calcite's (F351); TRUNCATE drops the digits.
    /// </summary>
    [Fact]
    public async Task A_cast_to_an_integer_rounds_half_away_from_zero_and_truncate_drops_the_fraction()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(
            "poco", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build());

        var answer = await AnswerAsync(
            engine,
            "SELECT CAST(1.5 AS INTEGER), CAST(-2.5 AS INTEGER), CAST(2.5E0 AS INTEGER), "
                + "CAST(0.49999999999999994E0 AS INTEGER), CAST(d AS INTEGER), TRUNCATE(-1.57, 1), TRUNCATE(d), "
                + "ROUND(655.925E0, 2), ROUND(2.5E0), CAST(n AS INTEGER), ROUND(n) "
                + "FROM words WHERE id = 12",
            [],
            TestContext.Current.CancellationToken);

        // d is -1.75 and n is 1.5 on row 12; each TRUNCATE keeps its operand's scale.
        Assert.Equal("2:-3:2:0:-2:-1.50:-1.0000000000:655.92:2:2:2", answer);
    }

    /// <summary>
    /// F348: a zero divisor is answered as ChalkQL answers it whichever database holds the column: an error
    /// for an integer, a DECIMAL and a MOD, and an infinity or NaN for a double, and a sum over them as one
    /// over ChalkQL's. A division whose divisor may be zero is sent only where the database answers so,
    /// PostgreSQL for an integer or a DECIMAL and DuckDB for a double; SQLite, and DuckDB for an integer,
    /// would answer NULL, which an aggregate drops without saying so. One over <c>NULLIF(x, 0)</c> cannot
    /// divide by zero, is sent to every database, and answers NULL alike.
    /// </summary>
    [Fact]
    public async Task A_zero_divisor_is_answered_alike_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var reference = await EngineAsync(
            "poco-zero", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build());
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("sqlite", await EngineAsync("sqlite-zero", Sqlite())),
            ("duckdb", await EngineAsync(
                "duckdb-zero",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                "pg-zero", postgres.Fixture.CreateDatabase($"function_pushdown_zero_{Environment.ProcessId}"))));
        }

        (string Sql, string? Expected, bool SentEverywhere)[] cases =
        [
            ("SELECT id, id / (id - id) FROM words", "ERROR", false),
            ("SELECT id, MOD(id, id - id) FROM words", "ERROR", false),
            ("SELECT id, d / (d - d) FROM words", "ERROR", false),
            ("SELECT id, n / (n - n) FROM words", null, false),
            ("SELECT SUM(n / (n - n)) FROM words", "NaN", false),
            ("SELECT SUM(id / NULLIF(id - 12, 0)), COUNT(id / NULLIF(id - 12, 0)) FROM words", null, true),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (sql, expected, sentEverywhere) in cases)
            {
                var chalk = Normal(await AnswerAsync(reference, sql, [], ct));
                if (expected is not null && chalk != expected)
                {
                    failures.Add($"chalk: {sql} answered {chalk} where {expected} was expected");
                }

                foreach (var (name, engine) in engines)
                {
                    var answer = Normal(await AnswerAsync(engine, sql, [], ct));
                    if (answer != chalk)
                    {
                        failures.Add($"{name}: {sql} answered {answer} where ChalkQL answers {chalk}");
                    }

                    var prepared = await engine.PrepareAsync(sql, ct: ct);
                    var sent = string.Join(" | ", PlanWalker.Rels(prepared.Plan.Root)
                        .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).Select(r => r.RemoteQuery.QueryText));
                    if (sentEverywhere && !sent.Contains("CASE WHEN", StringComparison.Ordinal))
                    {
                        failures.Add($"{name}: {sql} was not sent its division: {sent}");
                    }
                }
            }

            // Doubles divided by zero are infinities and NaN, not NULL: 4.0 / 0.0, -1.0 / 0.0 and 0.0 / 0.0.
            var doubles = await AnswerAsync(reference, "SELECT id, n / (n - n) FROM words", [], ct);
            Assert.Contains("1:Infinity", doubles, StringComparison.Ordinal);
            Assert.Contains("4:-Infinity", doubles, StringComparison.Ordinal);
            Assert.Contains("3:NaN", doubles, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        static string Normal(string answer) => answer.StartsWith("ERROR", StringComparison.Ordinal) ? "ERROR" : answer;
    }

    /// <summary>
    /// An average of integers keeps its fraction: it is a DECIMAL(38, 6), as SQL Server types a DECIMAL's
    /// average, and as PostgreSQL, MySQL, DuckDB and SQLite give it a fraction, where an INTEGER, Calcite's
    /// default, dropped it (1 and 2 averaged 1). A midpoint at the sixth place rounds half away from zero,
    /// as every DECIMAL does. The same in process and over each database.
    /// </summary>
    [Fact]
    public async Task An_average_of_integers_keeps_its_fraction_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("poco", await EngineAsync(
                "poco-avg", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build())),
            ("sqlite", await EngineAsync("sqlite-avg", Sqlite())),
            ("duckdb", await EngineAsync(
                "duckdb-avg",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                "pg-avg", postgres.Fixture.CreateDatabase($"function_pushdown_avg_{Environment.ProcessId}"))));
        }

        (string Sql, string Expected)[] cases =
        [
            ("SELECT AVG(id) FROM words WHERE id IN (1, 2)", "1.500000"),
            ("SELECT AVG(-id) FROM words WHERE id IN (1, 2)", "-1.500000"),
            ("SELECT AVG(id) FROM words WHERE id IN (1, 2, 4)", "2.333333"),
            ("SELECT AVG(CAST(CASE WHEN id = 1 THEN 0.000002 ELSE 0.000003 END AS DECIMAL(10, 6))) FROM words WHERE id IN (1, 2)", "0.000003"),
            ("SELECT AVG(CAST(CASE WHEN id = 1 THEN -0.000002 ELSE -0.000003 END AS DECIMAL(10, 6))) FROM words WHERE id IN (1, 2)", "-0.000003"),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (sql, expected) in cases)
            {
                foreach (var (name, engine) in engines)
                {
                    var answer = await AnswerAsync(engine, sql, [], ct);
                    if (answer != expected)
                    {
                        failures.Add($"{name}: {sql} answered {answer} where {expected} was expected");
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private sealed record Number(int Id, double Three, double Eighth, double Half, decimal DecimalEighth, string Text, string Exponent);

    /// <summary>
    /// F352: a constant cast to a DECIMAL answers as the same cast over a column does: into the DECIMAL's
    /// scale away from zero, and a double from its exact value. 0.3 as a double is 0.29999999999999998889…,
    /// and 0.125 and 2.5 are exact midpoints. Planning made a literal of a double's written digits where they
    /// fit, and rounded the rest, a DECIMAL's and text's too, to even.
    /// </summary>
    [Fact]
    public async Task A_constant_cast_to_a_decimal_answers_as_over_a_column()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync(
            "poco-casts",
            new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("numbers", new[] { new Number(1, 0.3, 0.125, 2.5, 0.125m, "0.125", "1.23e-4") })
                .Build());

        (string Constant, string Column, string Expected)[] pairs =
        [
            ("CAST(0.3E0 AS DECIMAL(20, 18))", "CAST(three AS DECIMAL(20, 18))", "0.299999999999999989"),
            ("CAST(0.125E0 AS DECIMAL(10, 2))", "CAST(eighth AS DECIMAL(10, 2))", "0.13"),
            ("CAST(-0.125E0 AS DECIMAL(10, 2))", "CAST(-eighth AS DECIMAL(10, 2))", "-0.13"),
            ("CAST(2.5E0 AS DECIMAL(2, 0))", "CAST(half AS DECIMAL(2, 0))", "3"),
            ("CAST(0.125 AS DECIMAL(10, 2))", "CAST(decimal_eighth AS DECIMAL(10, 2))", "0.13"),
            ("CAST('0.125' AS DECIMAL(10, 2))", "CAST(text AS DECIMAL(10, 2))", "0.13"),

            // F353: text with an exponent reads as a number from a column, as it does as a constant.
            ("CAST('1.23e-4' AS DECIMAL(10, 6))", "CAST(exponent AS DECIMAL(10, 6))", "0.000123"),
        ];
        foreach (var (constant, column, expected) in pairs)
        {
            Assert.Equal(expected, await AnswerAsync(engine, $"SELECT {constant} FROM numbers", [], ct));
            Assert.Equal(expected, await AnswerAsync(engine, $"SELECT {column} FROM numbers", [], ct));
        }
    }

    /// <summary>
    /// F336: a dialect Chalk has not measured is not sent such a cast, since its cast may round
    /// (MySQL's does). It is sent the column, and Chalk casts it. Planned only: no database is asked.
    /// </summary>
    [Fact]
    public async Task A_cast_to_an_integer_stays_in_chalk_for_a_dialect_it_has_not_measured()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        foreach (var dialect in new[] { "mysql", "mssql", "ansi" })
        {
            var ansi = DialectProfiles.Ansi;
            var profile = new DialectProfileDescriptor
            {
                Dialect = dialect,
                Quoting = ansi.Quoting,
                QuotedCasing = ansi.QuotedCasing,
                UnquotedCasing = ansi.UnquotedCasing,
                CaseSensitiveIdentifiers = ansi.CaseSensitiveIdentifiers,
                MaxNumericPrecision = ansi.MaxNumericPrecision,
                MaxTimestampPrecision = ansi.MaxTimestampPrecision,
                HasBoolean = ansi.HasBoolean,
                DefaultNullCollation = ansi.DefaultNullCollation,
                SupportsNullOrderingClause = ansi.SupportsNullOrderingClause,
                StringCollation = ansi.StringCollation,
                ParameterPlaceholder = ansi.ParameterPlaceholder,
            };
            var builder = new AdoSourceBuilder("db", () => throw new InvalidOperationException("planning only"), "db")
                .Dialect(profile)
                .Capabilities(AdoCapabilities.For(profile));
            builder.AddTable(
                "words",
                [
                    new() { Name = "id", Type = ChalkType.Int32() },
                    new() { Name = "n", Type = ChalkType.Float64(nullable: true) },
                    new() { Name = "d", Type = ChalkType.Decimal(10, 4, nullable: true) },
                ]);
            await using var engine = await EngineAsync("untuned-" + dialect, builder.Build());

            var prepared = await engine.PrepareAsync(
                "SELECT id, CAST(d AS INTEGER) AS di, CAST(n AS BIGINT) AS ni FROM words", ct: ct);
            var sent = string.Join(
                " | ",
                PlanWalker.Rels(prepared.Plan.Root)
                    .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                    .Select(r => r.RemoteQuery.QueryText));

            Assert.Contains("\"d\"", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("CAST(\"d\"", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("CAST(\"n\"", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("TRUNC", sent, StringComparison.Ordinal);
        }
    }

    private async Task CheckAsync(IReadOnlyList<Case> cases, string database, bool locale)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var reference = await EngineAsync(
            "poco", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build());
        var engines = new List<(string Name, string Dialect, ChalkEngine Engine)>();
        if (locale)
        {
            Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
            var en = await LocaleDatabaseAsync();
            Assert.SkipWhen(en is null, "no en_US.UTF-8 locale on this PostgreSQL server");
            engines.Add(("postgresql en_US.UTF-8", "postgresql", await PostgresEngineAsync("pg-locale", en!)));
        }
        else
        {
            engines.Add(("sqlite", "sqlite", await EngineAsync("sqlite", Sqlite())));
            engines.Add(("duckdb", "duckdb", await EngineAsync(
                "duckdb",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())));
            if (postgres.Fixture.SkipReason is null)
            {
                engines.Add(("postgresql", "postgresql", await PostgresEngineAsync(
                    "pg", postgres.Fixture.CreateDatabase($"function_pushdown_{database}_{Environment.ProcessId}"))));
            }
        }

        var failures = new List<string>();
        try
        {
            foreach (var test in cases)
            {
                object?[][] runs = test.Values.Length == 0 ? [[]] : test.Values;
                foreach (var values in runs)
                {
                    var expected = await AnswerAsync(reference, test.Sql, values, ct);
                    foreach (var (name, dialect, engine) in engines)
                    {
                        var label = $"{name}: {test.Sql} [{string.Join(", ", values)}]";
                        var prepared = await engine.PrepareAsync(test.Sql, ct: ct);
                        var sent = string.Join(
                            " | ",
                            PlanWalker.Rels(prepared.Plan.Root)
                                .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                                .Select(r => r.RemoteQuery.QueryText));
                        var spelling = test.Sent(dialect);
                        if (spelling is not null && !sent.Contains(spelling, StringComparison.Ordinal))
                        {
                            failures.Add($"{label}: expected the database to be sent {spelling}, but it was sent {sent}");
                        }

                        if (spelling is null && Function(test.Sql) is { } function
                            && sent.Contains(function, StringComparison.OrdinalIgnoreCase))
                        {
                            failures.Add($"{label}: expected {function} to stay in Chalk, but it was sent {sent}");
                        }

                        var answer = await AnswerAsync(engine, test.Sql, values, ct);
                        if (answer != expected)
                        {
                            failures.Add($"{label}: answered {answer} where Chalk answers {expected}; sent {sent}");
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, _, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// The function a statement that stays in Chalk is about: its first call but SQRT, which arrives as
    /// POWER; or, for a cast, a cast of a column, which a database that would answer it otherwise is not
    /// sent (F336).
    /// </summary>
    private static string? Function(string sql)
    {
        var call = sql.Split(' ', ',', '(').FirstOrDefault(
            w => w is "SQRT" or "LN" or "LOG10" or "EXP" or "SIGN" or "POWER" or "TRUNCATE" or "CAST");
        return call switch
        {
            "SQRT" => "POWER",
            "TRUNCATE" => "TRUNC(",
            "CAST" => "CAST(\"",
            _ => call,
        };
    }

    /// <summary>
    /// An aggregate over a correlated sub-query beside each row, <c>CROSS JOIN LATERAL (SELECT MAX(…) …
    /// WHERE v.key = w.key)</c>, which Calcite's 2026-12-18 snapshot decorrelates into joins where the
    /// earlier one could not. An aggregate with no <c>GROUP BY</c> gives one row for every outer row:
    /// NULL for <c>MAX</c> and 0 for <c>COUNT(*)</c> where nothing matches. The keys repeat, and some
    /// are NULL, whose rows match nothing, not one another. Each answer is held to the rows SQL's rules
    /// give, in process and over each database, under <c>CROSS JOIN LATERAL</c> and under <c>LEFT JOIN
    /// LATERAL … ON TRUE</c>, correlated by equality and by an ordering.
    /// </summary>
    [Fact]
    public async Task An_aggregate_beside_each_row_answers_once_for_every_row_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("poco", await EngineAsync(
                "poco-lateral", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build())),
            ("sqlite", await EngineAsync("sqlite-lateral", Sqlite())),
            ("duckdb", await EngineAsync(
                "duckdb-lateral",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                "pg-lateral", postgres.Fixture.CreateDatabase($"function_pushdown_lateral_{Environment.ProcessId}"))));
        }

        // FLOOR(n) repeats (3.0 and 3.0, 0.0 and 0.25 and 0.5 …) and is NULL once; s is NULL once.
        static bool SameFloor(Word v, Word w) => v.N is { } a && w.N is { } b && Math.Floor(a) == Math.Floor(b);
        static bool SameText(Word v, Word w) => v.S is { } a && w.S is { } b && string.CompareOrdinal(a, b) == 0;
        (string Inner, Func<Word, string> Expected)[] cases =
        [
            ("SELECT MAX(v.id) AS m FROM words v WHERE FLOOR(v.n) = FLOOR(w.n) AND v.id > 10",
                w => Rows.Where(v => SameFloor(v, w) && v.Id > 10).Select(v => (int?)v.Id).Max()?.ToString(CultureInfo.InvariantCulture) ?? "NULL"),
            ("SELECT COUNT(*) AS m FROM words v WHERE FLOOR(v.n) = FLOOR(w.n) AND v.id > 10",
                w => Rows.Count(v => SameFloor(v, w) && v.Id > 10).ToString(CultureInfo.InvariantCulture)),
            ("SELECT MAX(v.id) AS m FROM words v WHERE v.s = w.s",
                w => Rows.Where(v => SameText(v, w)).Select(v => (int?)v.Id).Max()?.ToString(CultureInfo.InvariantCulture) ?? "NULL"),
            ("SELECT COUNT(v.id) AS m FROM words v WHERE v.s = w.s",
                w => Rows.Count(v => SameText(v, w)).ToString(CultureInfo.InvariantCulture)),

            // Correlated by an ordering, not an equality: refused by the earlier snapshot.
            ("SELECT MAX(v.id) AS m FROM words v WHERE v.n > w.n",
                w => Rows.Where(v => v.N is { } a && w.N is { } b && a > b).Select(v => (int?)v.Id).Max()?.ToString(CultureInfo.InvariantCulture) ?? "NULL"),
            ("SELECT COUNT(*) AS m FROM words v WHERE v.n > w.n",
                w => Rows.Count(v => v.N is { } a && w.N is { } b && a > b).ToString(CultureInfo.InvariantCulture)),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (inner, expectedFor) in cases)
            {
                var expected = string.Join(" ", Rows.Select(w => w.Id.ToString(CultureInfo.InvariantCulture) + ":" + expectedFor(w)).Order(StringComparer.Ordinal));
                foreach (var form in new[] { $"FROM words w CROSS JOIN LATERAL ({inner}) x", $"FROM words w LEFT JOIN LATERAL ({inner}) x ON TRUE" })
                {
                    var sql = "SELECT w.id, x.m " + form;
                    foreach (var (name, engine) in engines)
                    {
                        var answer = await AnswerAsync(engine, sql, [], ct);
                        if (answer != expected)
                        {
                            failures.Add($"{name}: {sql}\n  answered [{answer}]\n  expected [{expected}]");
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// A comparison quantified over a sub-query, <c>n &gt; ANY (…)</c>, <c>n = ALL (…)</c> and the rest,
    /// each also under <c>NOT</c>, over a sub-query that is empty, holds two values, holds three of
    /// which one is NULL, and holds only a NULL: 64 statements, each held to the rows SQL's rules give,
    /// in process and over each database. <c>n &lt;&gt; ANY</c> and <c>NOT (n = ALL)</c> were wrong in
    /// every engine on Calcite's 2026-09-15 snapshot, which read its own count <c>d</c> as the table's
    /// column of that name (CALCITE-7943).
    /// </summary>
    [Fact]
    public async Task A_quantified_comparison_answers_as_sql_defines_it_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("poco", await EngineAsync(
                "poco-quantified", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build())),
            ("sqlite", await EngineAsync("sqlite-quantified", Sqlite())),
            ("duckdb", await EngineAsync(
                "duckdb-quantified",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                "pg-quantified", postgres.Fixture.CreateDatabase($"function_pushdown_quantified_{Environment.ProcessId}"))));
        }

        (string Where, Func<Word, bool> Picks)[] sets =
        [
            ("id > 100", _ => false),
            ("id BETWEEN 2 AND 3", w => w.Id is >= 2 and <= 3),
            ("id BETWEEN 6 AND 8", w => w.Id is >= 6 and <= 8),
            ("id = 7", w => w.Id == 7),
        ];
        var failures = new List<string>();
        try
        {
            foreach (var (where, picks) in sets)
            {
                var set = Rows.Where(picks).Select(w => w.N).ToList();
                foreach (var op in new[] { ">", "<=", "=", "<>" })
                {
                    foreach (var all in new[] { false, true })
                    {
                        foreach (var negated in new[] { false, true })
                        {
                            var quantified = $"n {op} {(all ? "ALL" : "ANY")} (SELECT n FROM words WHERE {where})";
                            var sql = "SELECT id FROM words WHERE " + (negated ? $"NOT ({quantified})" : quantified);
                            var expected = string.Join(
                                " ",
                                Rows.Where(r => Quantified(r.N, set, op, all) == !negated)
                                    .Select(r => r.Id.ToString(CultureInfo.InvariantCulture))
                                    .Order(StringComparer.Ordinal));
                            foreach (var (name, engine) in engines)
                            {
                                var answer = await AnswerAsync(engine, sql, [], ct);
                                if (answer != expected)
                                {
                                    failures.Add($"{name}: {sql} answered [{answer}] where [{expected}] was expected");
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// SQL's quantified comparison: <c>ANY</c> is true if the comparison holds for some value, false
    /// over no values or where it fails for every one, and unknown otherwise; <c>ALL</c> is false if it
    /// fails for some value, true over no values or where it holds for every one, and unknown otherwise.
    /// </summary>
    private static bool? Quantified(double? x, List<double?> set, string op, bool all)
    {
        bool? answer = all;
        foreach (var value in set)
        {
            bool? holds = x is null || value is null ? null : op switch
            {
                ">" => x > value,
                "<=" => x <= value,
                "=" => x == value,
                _ => x != value,
            };
            if (all && holds == false)
            {
                return false;
            }

            if (!all && holds == true)
            {
                return true;
            }

            if (holds is null)
            {
                answer = null;
            }
        }

        return answer;
    }

    /// <summary>
    /// F367: a comparison with a <c>VALUES</c> list of parameters, <c>n = ANY (VALUES (@a), (@b))</c> and
    /// its kin, plans, each parameter taking <c>n</c>'s type, and answers as SQL defines it, a NULL
    /// among the values included, in process and over each database. PostgreSQL is sent the comparison,
    /// not the whole table.
    /// </summary>
    [Fact]
    public async Task A_comparison_with_a_values_list_of_parameters_answers_in_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var engines = new List<(string Name, ChalkEngine Engine)>
        {
            ("poco", await EngineAsync(
                "poco-values", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build())),
            ("sqlite", await EngineAsync("sqlite-values", Sqlite())),
            ("duckdb", await EngineAsync(
                "duckdb-values",
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build())),
        };
        if (postgres.Fixture.SkipReason is null)
        {
            engines.Add(("postgresql", await PostgresEngineAsync(
                "pg-values", postgres.Fixture.CreateDatabase($"function_pushdown_values_{Environment.ProcessId}"))));
        }

        // Each comparison and SQL's answer for one value: true, false or unknown.
        (string Where, Func<double, double, bool> Holds, bool All)[] comparisons =
        [
            ("n = ANY (VALUES (@a), (@b))", (x, v) => x == v, false),
            ("n IN (VALUES (@a), (@b))", (x, v) => x == v, false),
            ("n > ALL (VALUES (@a), (@b))", (x, v) => x > v, true),
            ("n < ANY (VALUES (@a), (@b))", (x, v) => x < v, false),
            ("n <> ALL (VALUES (@a), (@b))", (x, v) => x != v, true),
        ];
        object?[][] bindings = [[3.0, 2.5], [3.0, null], [1.0, null]];
        var failures = new List<string>();
        try
        {
            foreach (var (where, holds, all) in comparisons)
            {
                foreach (var values in bindings)
                {
                    var expected = string.Join(
                        " ",
                        Rows.Where(r => Quantified(r.N, values.Select(v => (double?)v).ToList(), holds, all) == true)
                            .Select(r => r.Id.ToString(CultureInfo.InvariantCulture))
                            .Order(StringComparer.Ordinal));
                    var sql = "SELECT id FROM words WHERE " + where;
                    foreach (var (name, engine) in engines)
                    {
                        var answer = await AnswerAsync(engine, sql, values, ct);
                        if (answer != expected)
                        {
                            failures.Add($"{name}: {where} with [{string.Join(", ", values)}] answered [{answer}] where [{expected}] was expected");
                        }

                        if (name == "postgresql")
                        {
                            var prepared = await engine.PrepareAsync(sql, ct: ct);
                            var sent = string.Join(
                                " | ",
                                PlanWalker.Rels(prepared.Plan.Root)
                                    .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                                    .Select(r => r.RemoteQuery.QueryText));
                            if (!sent.Contains("WHERE", StringComparison.Ordinal))
                            {
                                failures.Add($"{name}: {where} was sent as {sent}, the whole table");
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var (_, engine) in engines)
            {
                await engine.DisposeAsync();
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// A comparison quantified over values, as SQL defines it: <c>ANY</c> true if it holds for some value,
    /// unknown if it holds for none but one is NULL, false otherwise; <c>ALL</c> false if it fails for some
    /// value, unknown if it fails for none but one is NULL, true otherwise.
    /// </summary>
    private static bool? Quantified(double? x, List<double?> values, Func<double, double, bool> holds, bool all)
    {
        bool? answer = all;
        foreach (var value in values)
        {
            bool? one = x is null || value is null ? null : holds(x.Value, value.Value);
            if (all && one == false)
            {
                return false;
            }

            if (!all && one == true)
            {
                return true;
            }

            if (one is null)
            {
                answer = null;
            }
        }

        return answer;
    }

    private static async Task<string> AnswerAsync(
        ChalkEngine engine, string sql, object?[] values, CancellationToken ct)
    {
        try
        {
            var prepared = await engine.PrepareAsync(sql, ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, values, ct: ct);
            var rows = new List<string>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(
                        ":",
                        row.Select(v => v switch
                        {
                            null => "NULL",
                            double d => d.ToString("R", CultureInfo.InvariantCulture),
                            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                            _ => "'" + v + "'",
                        }))));
                }
            }

            rows.Sort(StringComparer.Ordinal);
            return string.Join(" ", rows);
        }
        catch (ChalkException failure)
        {
            return "ERROR " + failure.Message;
        }
    }

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "functions-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });

    private Task<ChalkEngine> PostgresEngineAsync(string id, string connection)
    {
        Load(connection);
        return EngineAsync(
            id,
            new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
                .Dialect(DialectProfiles.PostgreSql)
                .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
                .DiscoverTables("public")
                .Build());
    }

    private static readonly List<SqliteConnection> Alive = [];

    private static AdoSource Sqlite()
    {
        var connection = $"Data Source=chalk-functions-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        keep.Open();
        lock (Alive)
        {
            Alive.Add(keep);
        }

        using (var create = keep.CreateCommand())
        {
            // REAL, as SQLite's own users declare it: every float SQLite stores is a double (F356), so 655.925
            // reads back as itself, not as the 4-byte float 655.9249877929688.
            create.CommandText = "CREATE TABLE words (id INTEGER NOT NULL, s TEXT NULL, n REAL NULL, d DECIMAL(10,4) NULL)";
            create.ExecuteNonQuery();
        }

        foreach (var row in Rows)
        {
            using var insert = keep.CreateCommand();
            insert.CommandText = "INSERT INTO words VALUES ($id, $s, $n, $d)";
            insert.Parameters.AddWithValue("$id", row.Id);
            insert.Parameters.AddWithValue("$s", (object?)row.S ?? DBNull.Value);
            insert.Parameters.AddWithValue("$n", (object?)row.N ?? DBNull.Value);
            insert.Parameters.AddWithValue("$d", (object?)row.D ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }

        return new AdoSourceBuilder("db", () => new SqliteConnection(connection))
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private static async Task<string> DuckFileAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-functions-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE words(id INTEGER NOT NULL, s VARCHAR, n DOUBLE, d DECIMAL(10,4))";
            await create.ExecuteNonQueryAsync();
        }

        foreach (var row in Rows)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO words VALUES ($1, $2, $3, $4)";
            insert.Parameters.Add(new DuckDBParameter(row.Id));
            insert.Parameters.Add(new DuckDBParameter((object?)row.S ?? DBNull.Value));
            insert.Parameters.Add(new DuckDBParameter((object?)row.N ?? DBNull.Value));
            insert.Parameters.Add(new DuckDBParameter((object?)row.D ?? DBNull.Value));
            await insert.ExecuteNonQueryAsync();
        }

        return path;
    }

    private static void Load(string connection)
    {
        using var db = new NpgsqlConnection(connection);
        db.Open();
        using (var create = new NpgsqlCommand(
            "DROP TABLE IF EXISTS words; CREATE TABLE words(id integer NOT NULL, s text, n double precision, d numeric(10,4))", db))
        {
            create.ExecuteNonQuery();
        }

        foreach (var row in Rows)
        {
            using var insert = new NpgsqlCommand("INSERT INTO words VALUES (@id, @s, @n, @d)", db);
            insert.Parameters.AddWithValue("id", row.Id);
            insert.Parameters.AddWithValue("s", (object?)row.S ?? DBNull.Value);
            insert.Parameters.AddWithValue("n", (object?)row.N ?? DBNull.Value);
            insert.Parameters.AddWithValue("d", (object?)row.D ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// A database created under en_US.UTF-8, or null where the server has no such locale. Its
    /// collation is checked to be a locale's, so the run means what it says.
    /// </summary>
    private async Task<string?> LocaleDatabaseAsync()
    {
        var fixture = postgres.Fixture;
        var name = "function_pushdown_locale_" + Environment.ProcessId;
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @n", admin);
            exists.Parameters.AddWithValue("n", name);
            if (await exists.ExecuteScalarAsync() is null)
            {
                try
                {
                    await using var create = new NpgsqlCommand(
                        $"CREATE DATABASE {name} TEMPLATE template0 ENCODING 'UTF8' LOCALE 'en_US.UTF-8'", admin);
                    await create.ExecuteNonQueryAsync();
                }
                catch (PostgresException)
                {
                    return null;
                }
            }
        }

        var connection = fixture.ConnectionString!.Replace(
            "Database=postgres", "Database=" + name, StringComparison.Ordinal);
        await using var check = new NpgsqlConnection(connection);
        await check.OpenAsync();
        await using var ordered = new NpgsqlCommand("SELECT 'a' < 'B'", check);
        Assert.True((bool)(await ordered.ExecuteScalarAsync())!, "the database's collation is not a locale's");
        return connection;
    }
}
