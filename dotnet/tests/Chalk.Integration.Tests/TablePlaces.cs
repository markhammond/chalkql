using System.Globalization;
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
/// One table in each place a statement may run: in process under both executors, and in each database these
/// tests can start. A place is asked the same statement and must give the same answer.
/// </summary>
internal sealed class TablePlaces(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private static int _databases;

    private readonly List<string> _files = [];

    public static TheoryData<string> All => ["vectorised", "reference", "sqlite", "duckdb", "duckdb-arrow", "postgresql"];

    /// <summary>An engine over <paramref name="rows"/> in <paramref name="place"/>, which SQL creates in a database.</summary>
    public async Task<ChalkEngine> EngineAsync<T>(string place, string table, IReadOnlyList<T> rows, string sql) =>
        await EngineAsync(place, null, await SourceAsync(place, table, rows, sql));

    public async Task<ChalkEngine> EngineAsync(string place, CrossSourceJoinPolicy? joins, params ISourceRuntime[] sources)
    {
        SkipUnless(place);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"places-{place}-{Guid.NewGuid():N}",
                Sources = sources,
                JoinPolicy = joins is null ? null : new Fixed(joins),
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);
    }

    private sealed class Fixed(CrossSourceJoinPolicy policy) : ICrossSourceJoinPolicy
    {
        public CrossSourceJoinPolicy Build(CatalogContext catalog) => policy;
    }

    public async Task<ISourceRuntime> SourceAsync<T>(string place, string table, IReadOnlyList<T> rows, string sql)
    {
        SkipUnless(place);
        return place switch
        {
            "sqlite" => Sqlite(await SqliteFileAsync(sql)),
            "duckdb" => await DuckAsync(sql, arrow: false),
            "duckdb-arrow" => await DuckAsync(sql, arrow: true),
            "postgresql" => await PostgresAsync(sql),
            _ => new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable(table, rows).Build(),
        };
    }

    public static ISourceRuntime Sqlite(string path) =>
        new AdoSourceBuilder("db", SqliteFactory.Instance, "Data Source=" + path)
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();

    /// <summary>A new SQLite file that <paramref name="sql"/> has been run in.</summary>
    public async Task<string> SqliteFileAsync(string sql)
    {
        var path = NewFile("sqlite");
        await using var connection = new SqliteConnection("Data Source=" + path);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText = sql;
        await create.ExecuteNonQueryAsync();
        return path;
    }

    /// <summary>The first column of a statement's answer, in order, or its refusal.</summary>
    public static Task<string> AnswerAsync(ChalkEngine engine, string sql, params object?[] values) =>
        AnswerAsync(engine, null, sql, values);

    /// <summary>The same, of a statement prepared with <paramref name="options"/>.</summary>
    public static async Task<string> AnswerAsync(ChalkEngine engine, PrepareOptions? options, string sql, params object?[] values)
    {
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var prepared = await engine.PrepareAsync(sql, options, ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)values, ct: ct);
            var rows = new List<string>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => Text(row[0])));
                }
            }

            return string.Join(" ", rows);
        }
        catch (Exception failure) when (failure is ChalkException or InvalidCastException or OverflowException)
        {
            return "ERROR " + failure.Message.Split('\n')[0];
        }
    }

    /// <summary>Adds what a statement answered to <paramref name="wrong"/> where it is not <paramref name="answer"/>.</summary>
    public static async Task ExpectAsync(ChalkEngine engine, List<string> wrong, string sql, string answer, params object?[] values)
    {
        var got = await AnswerAsync(engine, sql, values);
        if (got != answer)
        {
            wrong.Add($"{sql} [{string.Join(", ", values.Select(Shown))}]\n   answered {got}\n   not      {answer}");
        }
    }

    public static void AssertNone(List<string> wrong) =>
        Assert.True(wrong.Count == 0, wrong.Count + " wrong\n" + string.Join("\n", wrong));

    /// <summary>A value as a database's own literal.</summary>
    public static string Sql(IFormattable? value) => value?.ToString(null, CultureInfo.InvariantCulture) ?? "NULL";

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _files)
        {
            File.Delete(file);
        }

        return ValueTask.CompletedTask;
    }

    private static string Shown(object? value) =>
        value is System.Collections.IEnumerable and not string
            ? "(" + string.Join(", ", ((System.Collections.IEnumerable)value).Cast<object?>().Select(Text)) + ")"
            : Text(value);

    /// <summary>A number without the zeros at its end, so a scale is not part of the answer.</summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        decimal d => (d / 1.0000000000000000000000000000m).ToString("0.############################", CultureInfo.InvariantCulture),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture)!,
    };

    private void SkipUnless(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(place == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    private async Task<ISourceRuntime> PostgresAsync(string sql)
    {
        var connection = postgres.Fixture.CreateDatabase(
            "places_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var create = new NpgsqlCommand(sql, db);
        await create.ExecuteNonQueryAsync();
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }

    private async Task<ISourceRuntime> DuckAsync(string sql, bool arrow)
    {
        var path = NewFile("duckdb");
        await using (var connection = new DuckDBConnection("DataSource=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = sql;
            await create.ExecuteNonQueryAsync();
        }

        var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables();
        return (arrow ? builder.UseArrowReader() : builder).Build();
    }

    private string NewFile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-places-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }
}
