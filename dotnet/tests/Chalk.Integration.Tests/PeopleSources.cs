using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Execution;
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
/// A few names, numbers, dates and codes of bytes held four ways: .NET objects, under each executor, SQLite, DuckDB and
/// PostgreSQL. For tests that ask one question of every source.
/// </summary>
internal sealed class PeopleSources(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Person(int Id, string? Name, long? Qty, DateOnly? Joined, [property: ChalkColumn(Precision = 6)] DateTime? Seen, byte[]? Code);

    private static readonly Person[] People =
    [
        new(1, "SMITH", 12345, new(2024, 2, 10), new(2024, 2, 10, 10, 20, 30), [0xAB, 0xCD, 0xEF]),
        new(2, "ab", 7, new(2023, 12, 31), new(2023, 12, 31, 23, 59, 59), [0xAB]),
        new(3, "abc", -45, new(2024, 3, 31), new(2024, 3, 31, 0, 0, 0), [0x61, 0x62, 0x63]),
        new(4, "a\U0001F600bc", 0, new(1969, 12, 30), new(1969, 12, 30, 6, 0, 0), [0x00, 0xCD, 0x00]),
        new(5, "", 1, new(2100, 2, 28), new(2100, 2, 28, 12, 0, 0), []),
        new(6, " x y", 2, new(9999, 12, 31), new(9999, 12, 31, 23, 59, 59), [0xCD, 0xCD, 0xAB, 0xCD]),
        new(7, null, null, null, null, null),
    ];

    private readonly List<IAsyncDisposable> _held = [];
    private readonly List<string> _files = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> All => ["poco", "poco-reference", "sqlite", "duckdb", "postgres"];

    public async ValueTask DisposeAsync()
    {
        foreach (var held in _held)
        {
            await held.DisposeAsync();
        }

        _files.ForEach(File.Delete);
    }

    /// <summary>A text in quotes, or <c>NULL</c>.</summary>
    public static string Shown(string? value) => value is null ? "NULL" : "'" + value + "'";

    public static async Task<List<object?[]>> RowsAsync(ChalkEngine engine, PreparedQuery statement, object? parameters = null)
    {
        await using var result = parameters is null ? await engine.ExecuteAsync(statement, ct: Ct) : await engine.ExecuteAsync(statement, parameters, ct: Ct);
        var rows = new List<object?[]>();
        await foreach (var batch in result.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        return rows;
    }

    /// <summary>The SQL a plan sends its database, if any.</summary>
    public static IEnumerable<string> Sent(PreparedQuery statement) =>
        PlanWalker.Rels(statement.Plan.Root).Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).Select(r => r.RemoteQuery.QueryText);

    /// <summary>An engine over one source, under the executor its name says or <paramref name="executor"/>.</summary>
    public async Task<ChalkEngine> EngineAsync(string source, ExecutionEngine? executor = null) => await ChalkEngine.CreateAsync(
        new ChalkEngineOptions
        {
            ContextId = "people-" + source,
            Sources =
            [
                source switch
                {
                    "sqlite" => await SqliteAsync(),
                    "duckdb" => await DuckDbAsync(),
                    "postgres" => await PostgresAsync(),
                    _ => PocoSource(),
                },
            ],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions
            {
                Engine = executor ?? (source == "poco-reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised),
            },
        },
        Ct);

    private static PocoSource PocoSource() => new PocoSourceBuilder("db", "db")
        .NamingPolicy(PocoNamingPolicy.SnakeCase)
        .AddTable("people", People, t => t.UniqueKey(p => p.Id))
        .Build();

    /// <summary>Each database has its own name for a type of bytes, and its own way to write some.</summary>
    private static string Script(string bytes, Func<string, string> written) =>
        $"CREATE TABLE people (id INTEGER NOT NULL PRIMARY KEY, name VARCHAR(10), qty BIGINT, joined DATE, seen TIMESTAMP(6), code {bytes});"
        + string.Concat(People.Select(p => string.Create(
            CultureInfo.InvariantCulture, $"INSERT INTO people VALUES ({p.Id}, {Shown(p.Name)}, {(p.Qty is null ? "NULL" : p.Qty)}, {Shown(p.Joined?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}, {Shown(p.Seen?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}, {(p.Code is null ? "NULL" : written(Convert.ToHexString(p.Code)))});")));

    private async Task<ISourceRuntime> SqliteAsync()
    {
        var connection = $"Data Source=chalk-people-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        _held.Add(keep);
        await keep.OpenAsync(Ct);
        await using var create = keep.CreateCommand();
        create.CommandText = Script("BLOB", hex => $"X'{hex}'");
        await create.ExecuteNonQueryAsync(Ct);
        return new AdoSourceBuilder("db", () => new SqliteConnection(connection), "db")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private async Task<ISourceRuntime> DuckDbAsync()
    {
        var file = Path.Combine(Path.GetTempPath(), $"chalk-people-{Guid.NewGuid():N}.duckdb");
        _files.Add(file);
        await using var connection = new DuckDBConnection("DataSource=" + file);
        await connection.OpenAsync(Ct);
        await using var create = connection.CreateCommand();
        create.CommandText = Script("BLOB", hex => $"unhex('{hex}')");
        await create.ExecuteNonQueryAsync(Ct);
        return DuckDbSources.AddDuckDbSource("db", "DataSource=" + file, "db")
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables()
            .Build();
    }

    private async Task<ISourceRuntime> PostgresAsync()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        // Each test has a database of its own, whose pool would keep a connection open after it and
        // leave the server none to give.
        var connectionString = postgres.Fixture.CreateDatabase("people_" + Guid.NewGuid().ToString("N")[..8]) + ";Pooling=false";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var create = new NpgsqlCommand("DROP TABLE IF EXISTS people; " + Script("BYTEA", hex => $"'\\x{hex}'"), connection);
        await create.ExecuteNonQueryAsync(Ct);
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connectionString, "db")
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }
}
