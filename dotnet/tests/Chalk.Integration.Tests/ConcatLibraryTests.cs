using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>CONCAT</c> treats a NULL as the library it comes from does (F349). PostgreSQL's and SQL Server's skip
/// one, Oracle's skips one and is NULL where both are, and MySQL's, BigQuery's and Redshift's are NULL if any
/// argument is, as <c>||</c> is. Before, all of them were read as MySQL's.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConcatLibraryTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Word(int Id, string? A, string? B);

    private static readonly Word[] Words = [new(1, "BTC", null), new(2, null, "x"), new(3, null, null), new(4, "a", "b")];

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string, string, string> Statements => new()
    {
        { "POSTGRESQL", "SELECT id, CONCAT(a, b, '!') FROM words", "1:BTC! 2:x! 3:! 4:ab!" },
        { "POSTGRESQL", "SELECT id, CONCAT(a, CAST(NULL AS VARCHAR), '!') FROM words", "1:BTC! 2:! 3:! 4:a!" },
        { "POSTGRESQL", "SELECT id FROM words WHERE CONCAT(a, b) = 'x'", "2" },
        { "POSTGRESQL", "SELECT CONCAT(a, b), COUNT(*) FROM words GROUP BY CONCAT(a, b)", ":1 BTC:1 ab:1 x:1" },
        { "POSTGRESQL", "SELECT id, a || b FROM words", "1:NULL 2:NULL 3:NULL 4:ab" },
        { "MSSQL", "SELECT id, CONCAT(a, b, '!') FROM words", "1:BTC! 2:x! 3:! 4:ab!" },
        { "ORACLE", "SELECT id, CONCAT(a, b) FROM words", "1:BTC 2:x 3:NULL 4:ab" },
        { "ORACLE", "SELECT id, CONCAT(a, '!') FROM words", "1:BTC! 2:! 3:! 4:a!" },
        { "MYSQL", "SELECT id, CONCAT(a, b, '!') FROM words", "1:NULL 2:NULL 3:NULL 4:ab!" },
        { "BIG_QUERY", "SELECT id, CONCAT(a, b, '!') FROM words", "1:NULL 2:NULL 3:NULL 4:ab!" },
        { "REDSHIFT", "SELECT id, CONCAT(a, b) FROM words", "1:NULL 2:NULL 3:NULL 4:ab" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_null_argument_is_treated_as_the_library_treats_it(string library, string sql, string answer)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);

        foreach (var place in (string[])["vectorised", "reference", "sqlite", "postgresql"])
        {
            await using var engine = await EngineAsync(place);
            var got = await AnswerAsync(engine, sql, library);
            Assert.True(got == answer, $"{library} in {place}: {sql} answered {got} where {answer} was expected");
        }
    }

    /// <summary>PostgreSQL itself, given the same text, answers what ChalkQL does under its library.</summary>
    [Fact]
    public async Task PostgreSql_answers_the_same_text_alike()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        await using var here = await EngineAsync("vectorised");
        await using var db = new NpgsqlConnection(await PostgresDatabaseAsync());
        await db.OpenAsync(TestContext.Current.CancellationToken);

        foreach (var row in Statements.Select(row => row.Data).Where(d => d.Item1 == "POSTGRESQL"))
        {
            await using var command = new NpgsqlCommand(row.Item2, db);
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            var rows = new List<string>();
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                rows.Add(string.Join(":", Enumerable.Range(0, reader.FieldCount).Select(i => Text(reader.IsDBNull(i) ? null : reader.GetValue(i)))));
            }

            rows.Sort(StringComparer.Ordinal);
            Assert.Equal(await AnswerAsync(here, row.Item2, "POSTGRESQL"), string.Join(" ", rows));
        }
    }

    private static SqlLibrary Library(string name) => name switch
    {
        "POSTGRESQL" => SqlLibrary.Postgresql,
        "MSSQL" => SqlLibrary.Mssql,
        "ORACLE" => SqlLibrary.Oracle,
        "MYSQL" => SqlLibrary.Mysql,
        "BIG_QUERY" => SqlLibrary.BigQuery,
        _ => SqlLibrary.Redshift,
    };

    private static string Text(object? value) => Convert.ToString(value ?? "NULL", CultureInfo.InvariantCulture)!;

    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql, string library)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, new PrepareOptions { Libraries = [Library(library)] }, ct);
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(":", row.Select(Text))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return string.Join(" ", rows);
    }

    private static readonly string Table = "CREATE TABLE words(id INTEGER NOT NULL, a VARCHAR(10), b VARCHAR(10)); INSERT INTO words VALUES "
        + string.Join(", ", Words.Select(w => $"({w.Id}, {Quoted(w.A)}, {Quoted(w.B)})"));

    private static string Quoted(string? text) => text is null ? "NULL" : $"'{text}'";

    private static int _databases;

    private async Task<string> PostgresDatabaseAsync()
    {
        var connection = postgres.Fixture.CreateDatabase(
            "words_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var create = new NpgsqlCommand(Table, db);
        await create.ExecuteNonQueryAsync();
        return connection;
    }

    private async Task<ChalkEngine> EngineAsync(string place)
    {
        ISourceRuntime source;
        switch (place)
        {
            case "sqlite":
                var path = Path.Combine(Path.GetTempPath(), $"chalk-words-{Environment.ProcessId}-{Guid.NewGuid():N}.sqlite");
                _files.Add(path);
                await using (var db = new SqliteConnection("Data Source=" + path))
                {
                    await db.OpenAsync();
                    await using var create = db.CreateCommand();
                    create.CommandText = Table;
                    await create.ExecuteNonQueryAsync();
                }

                source = new AdoSourceBuilder("db", SqliteFactory.Instance, "Data Source=" + path, "main")
                    .Dialect(DialectProfiles.Sqlite)
                    .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
                    .DiscoverTables()
                    .Build();
                break;
            case "postgresql":
                source = new AdoSourceBuilder("db", NpgsqlFactory.Instance, await PostgresDatabaseAsync())
                    .Dialect(DialectProfiles.PostgreSql)
                    .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
                    .DiscoverTables("public")
                    .Build();
                break;
            default:
                source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("words", Words).Build();
                break;
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "concat-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);
    }
}
