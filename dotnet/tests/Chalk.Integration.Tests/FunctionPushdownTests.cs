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
    private sealed record Word(int Id, string? S, double? N);

    private static readonly Word[] Rows =
    [
        new(1, "abc", 4.0), new(2, "xabcx", 2.5), new(3, "", 0.0), new(4, "  pad  ", -1.0),
        new(5, "üz\U0001D11Eab", 1.0), new(6, "ABC", 100.0), new(7, null, null), new(8, "a_b%c", 0.5),
        new(9, "\tx\t", 3.0), new(10, "éb", 9.0), new(11, " y ", 7.0),
        new(12, "a*[b?", 1.5), new(13, "aXb%c", 2.0), new(14, "x!%c", 3.0), new(15, "a!b", 6.0),
        new(16, "a\U0010FFFF", 5.0), new(17, "a\U0010FFFFb", 8.0), new(18, "a\U0010FFFF\U0010FFFF", 0.25),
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

    /// <summary>The function a statement that stays in Chalk is about: its first call but SQRT, which arrives as POWER.</summary>
    private static string? Function(string sql)
    {
        var call = sql.Split(' ', ',', '(').FirstOrDefault(w => w is "SQRT" or "LN" or "LOG10" or "EXP" or "SIGN" or "POWER");
        return call == "SQRT" ? "POWER" : call;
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
            create.CommandText = "CREATE TABLE words (id INTEGER NOT NULL, s TEXT NULL, n REAL NULL)";
            create.ExecuteNonQuery();
        }

        foreach (var row in Rows)
        {
            using var insert = keep.CreateCommand();
            insert.CommandText = "INSERT INTO words VALUES ($id, $s, $n)";
            insert.Parameters.AddWithValue("$id", row.Id);
            insert.Parameters.AddWithValue("$s", (object?)row.S ?? DBNull.Value);
            insert.Parameters.AddWithValue("$n", (object?)row.N ?? DBNull.Value);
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
            create.CommandText = "CREATE TABLE words(id INTEGER NOT NULL, s VARCHAR, n DOUBLE)";
            await create.ExecuteNonQueryAsync();
        }

        foreach (var row in Rows)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO words VALUES ($1, $2, $3)";
            insert.Parameters.Add(new DuckDBParameter(row.Id));
            insert.Parameters.Add(new DuckDBParameter((object?)row.S ?? DBNull.Value));
            insert.Parameters.Add(new DuckDBParameter((object?)row.N ?? DBNull.Value));
            await insert.ExecuteNonQueryAsync();
        }

        return path;
    }

    private static void Load(string connection)
    {
        using var db = new NpgsqlConnection(connection);
        db.Open();
        using (var create = new NpgsqlCommand(
            "DROP TABLE IF EXISTS words; CREATE TABLE words(id integer NOT NULL, s text, n double precision)", db))
        {
            create.ExecuteNonQuery();
        }

        foreach (var row in Rows)
        {
            using var insert = new NpgsqlCommand("INSERT INTO words VALUES (@id, @s, @n)", db);
            insert.Parameters.AddWithValue("id", row.Id);
            insert.Parameters.AddWithValue("s", (object?)row.S ?? DBNull.Value);
            insert.Parameters.AddWithValue("n", (object?)row.N ?? DBNull.Value);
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
