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
/// F325: <c>MIN</c> and <c>MAX</c> of a string answer as Chalk does, which orders strings by code point,
/// over every database. PostgreSQL under a locale orders <c>a</c> before <c>B</c>, so it was answering
/// <c>MIN</c> of <c>a</c>, <c>B</c>, <c>A</c> as <c>a</c>, where Chalk answers <c>A</c>. Under the
/// PostgreSQL preset the aggregate now stays in Chalk; SQLite and DuckDB, whose order is Chalk's, are
/// still sent it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class StringOrderAggregateTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private sealed record Word(int Id, int K, string S, double N);

    // Case, an accent and a letter past the accent's code point: their order differs between a locale
    // and code points.
    private static readonly Word[] Rows =
    [
        new(1, 1, "a", 1.5), new(2, 1, "B", -2.0), new(3, 2, "b", 3.0),
        new(4, 2, "A", 0.5), new(5, 1, "é", 9.0), new(6, 2, "z", -7.25),
    ];

    private static readonly string[] Statements =
    [
        "SELECT MIN(s), MAX(s) FROM words",
        "SELECT k, MIN(s), MAX(s) FROM words GROUP BY k",
        "SELECT MIN(n), MAX(n) FROM words",
    ];

    [Fact]
    public async Task A_string_min_and_max_answer_as_chalk_under_a_locale()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var connection = await LocaleDatabaseAsync();
        Assert.SkipWhen(connection is null, "no en_US.UTF-8 locale on this PostgreSQL server");

        await using var engine = await PostgresEngineAsync("pg-locale", connection!);
        await CheckAsync(engine, "postgresql", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_string_min_and_max_answer_as_chalk_over_every_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        await using (var sqlite = await EngineAsync("sqlite", Sqlite()))
        {
            await CheckAsync(sqlite, "sqlite", ct);
        }

        await using (var duckdb = await EngineAsync(
            "duckdb",
            DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                .DiscoverTables()
                .Build()))
        {
            await CheckAsync(duckdb, "duckdb", ct);
        }

        if (postgres.Fixture.SkipReason is null)
        {
            var connection = postgres.Fixture.CreateDatabase("string_order_" + Environment.ProcessId);
            await using var pg = await PostgresEngineAsync("pg", connection);
            await CheckAsync(pg, "postgresql", ct);
        }
    }

    /// <summary>
    /// Each statement answers as Chalk does over the same rows in process. A string's <c>MIN</c> and
    /// <c>MAX</c> are sent only where the database orders strings as Chalk does; a number's always are.
    /// </summary>
    private async Task CheckAsync(ChalkEngine engine, string dialect, CancellationToken ct)
    {
        await using var reference = await EngineAsync(
            "poco", new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Rows).Build());
        var sendsStringOrder = dialect is "sqlite" or "duckdb";
        foreach (var sql in Statements)
        {
            Assert.Equal(await AnswerAsync(reference, sql, ct), await AnswerAsync(engine, sql, ct));

            var prepared = await engine.PrepareAsync(sql, ct: ct);
            var sent = string.Join(
                " | ",
                PlanWalker.Rels(prepared.Plan.Root)
                    .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                    .Select(r => r.RemoteQuery.QueryText));
            var aggregatesStrings = sql.Contains("(s)", StringComparison.Ordinal);
            Assert.True(
                sent.Contains("MIN(", StringComparison.Ordinal) == (sendsStringOrder || !aggregatesStrings),
                $"{dialect}: {sql} was sent {sent}");
        }
    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(
                    ":",
                    row.Select(v => v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v?.ToString() ?? "NULL"))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return string.Join(" ", rows);
    }

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "string-order-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });

    private async Task<ChalkEngine> PostgresEngineAsync(string id, string connection)
    {
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using (var create = new NpgsqlCommand(
                "DROP TABLE IF EXISTS words; CREATE TABLE words(id integer NOT NULL, k integer NOT NULL, s text NOT NULL, n double precision NOT NULL)", db))
            {
                await create.ExecuteNonQueryAsync();
            }

            foreach (var row in Rows)
            {
                await using var insert = new NpgsqlCommand("INSERT INTO words VALUES (@id, @k, @s, @n)", db);
                insert.Parameters.AddWithValue("id", row.Id);
                insert.Parameters.AddWithValue("k", row.K);
                insert.Parameters.AddWithValue("s", row.S);
                insert.Parameters.AddWithValue("n", row.N);
                await insert.ExecuteNonQueryAsync();
            }
        }

        return await EngineAsync(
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
        var connection = $"Data Source=chalk-string-order-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        keep.Open();
        lock (Alive)
        {
            Alive.Add(keep);
        }

        using (var create = keep.CreateCommand())
        {
            create.CommandText = "CREATE TABLE words (id INTEGER NOT NULL, k INTEGER NOT NULL, s TEXT NOT NULL, n REAL NOT NULL)";
            create.ExecuteNonQuery();
        }

        foreach (var row in Rows)
        {
            using var insert = keep.CreateCommand();
            insert.CommandText = "INSERT INTO words VALUES ($id, $k, $s, $n)";
            insert.Parameters.AddWithValue("$id", row.Id);
            insert.Parameters.AddWithValue("$k", row.K);
            insert.Parameters.AddWithValue("$s", row.S);
            insert.Parameters.AddWithValue("$n", row.N);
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
        var path = Path.Combine(Path.GetTempPath(), $"chalk-string-order-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE words(id INTEGER NOT NULL, k INTEGER NOT NULL, s VARCHAR NOT NULL, n DOUBLE NOT NULL)";
            await create.ExecuteNonQueryAsync();
        }

        foreach (var row in Rows)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO words VALUES ($1, $2, $3, $4)";
            insert.Parameters.Add(new DuckDBParameter(row.Id));
            insert.Parameters.Add(new DuckDBParameter(row.K));
            insert.Parameters.Add(new DuckDBParameter(row.S));
            insert.Parameters.Add(new DuckDBParameter(row.N));
            await insert.ExecuteNonQueryAsync();
        }

        return path;
    }

    /// <summary>
    /// A database created under en_US.UTF-8, or null where the server has no such locale. Its order is
    /// checked to be a locale's, so the test means what it says.
    /// </summary>
    private async Task<string?> LocaleDatabaseAsync()
    {
        var fixture = postgres.Fixture;
        var name = "string_order_locale_" + Environment.ProcessId;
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
