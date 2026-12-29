using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A NULL that nothing in the statement gives a type is an INTEGER, in every clause, and one that meets a value
/// has that value's type. Under both executors, and over databases, which are sent a NULL with its type.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class UntypedNullTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Note(int Id, string Book, string? Text);

    private static readonly Note[] Notes =
    [
        new(1, "A", "two"), new(2, "A", "none"), new(3, "A", "one"), new(4, "A", null),
        new(5, "B", "x"), new(6, "B", "y"), new(7, "C", null), new(8, "C", null),
    ];

    private static readonly string Table =
        "CREATE TABLE notes(id INTEGER NOT NULL, book VARCHAR(9) NOT NULL, text VARCHAR(9)); INSERT INTO notes VALUES "
        + string.Join(", ", Notes.Select(n => $"({n.Id}, '{n.Book}', {(n.Text is null ? "NULL" : $"'{n.Text}'")})"));

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    /// <summary>A NULL nothing gives a type: the column's type, and the rows.</summary>
    public static TheoryData<string, string, string> Untyped => new()
    {
        { "SELECT NULL", "int32?", "NULL" },
        { "SELECT id, NULL AS x, (NULL) AS y FROM notes WHERE id < 3", "int32, int32?, int32?", "1:NULL:NULL 2:NULL:NULL" },
        { "SELECT x FROM (SELECT id, NULL AS x FROM notes) AS t WHERE id < 3", "int32?", "NULL NULL" },
        { "WITH t AS (SELECT id, NULL AS x FROM notes) SELECT id, x FROM t WHERE x IS NULL AND id < 3", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT id, NULL AS x FROM notes ORDER BY x, id LIMIT 2", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT DISTINCT book, NULL AS x FROM notes", "utf8view, int32?", "A:NULL B:NULL C:NULL" },
        { "SELECT book, NULL AS x, COUNT(*) AS n FROM notes GROUP BY book", "utf8view, int32?, int64", "A:NULL:4 B:NULL:2 C:NULL:2" },
        { "SELECT x, COUNT(*) AS n FROM (SELECT NULL AS x FROM notes) AS t GROUP BY x", "int32?, int64", "NULL:8" },
        { "SELECT book FROM notes GROUP BY book HAVING MAX(NULL) IS NULL", "utf8view", "A B C" },
        { "SELECT MIN(x) AS a, COUNT(x) AS b, COUNT(*) AS c FROM (SELECT NULL AS x FROM notes) AS t", "int32?, int64, int64", "NULL:0:8" },
        { "SELECT id, MAX(x) OVER (PARTITION BY book) AS y FROM (SELECT id, book, NULL AS x FROM notes) AS t WHERE id < 3", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT id, LAG(NULL) OVER (ORDER BY id) AS y, SUM(id) OVER (ORDER BY id) AS s FROM notes WHERE id < 3", "int32, int32?, int32", "1:NULL:1 2:NULL:3" },
        { "SELECT n.id, t.x FROM notes AS n LEFT JOIN (SELECT id, NULL AS x FROM notes) AS t ON n.id = t.id WHERE n.id < 3", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT id, (SELECT NULL) AS x FROM notes WHERE id < 3", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT CASE WHEN id = 1 THEN NULL END AS x FROM notes WHERE id < 3", "int32?", "NULL NULL" },
        { "SELECT NULL AS x UNION SELECT NULL AS x", "int32?", "NULL" },
        { "SELECT NULL AS x INTERSECT SELECT NULL AS x", "int32?", "NULL" },
        { "VALUES (1, NULL), (2, NULL)", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT a, b FROM (VALUES (1, NULL), (2, NULL)) AS v(a, b)", "int32, int32?", "1:NULL 2:NULL" },
        { "SELECT ARRAY_AGG(x) AS y FROM (SELECT NULL AS x FROM notes WHERE id < 3) AS t", "list?", "[NULL,NULL]" },
    };

    [Theory]
    [MemberData(nameof(Untyped))]
    public Task A_null_with_no_type_is_an_integer(string sql, string types, string rows) => AnswersAsync(sql, types, rows);

    /// <summary>A NULL something gives a type, also from outside the query it is written in.</summary>
    public static TheoryData<string, string, string> Typed => new()
    {
        { "SELECT id, NULL AS x FROM notes WHERE id = 1 UNION ALL SELECT id, text FROM notes WHERE id = 1", "int32, utf8view?", "1:NULL 1:two" },
        { "SELECT NULL AS x UNION ALL SELECT NULL AS x UNION ALL SELECT DATE '2026-01-02'", "date32?", "2026-01-02 NULL NULL" },
        { "SELECT x || 'a' AS y FROM (SELECT DISTINCT book, NULL AS x FROM notes) AS t", "utf8view?", "NULL NULL NULL" },
        { "SELECT COALESCE(x, book) AS y FROM (SELECT DISTINCT book, NULL AS x FROM notes) AS t", "utf8view?", "A B C" },
        { "SELECT CAST(x AS DATE) AS y FROM (SELECT id, NULL AS x FROM notes) AS t WHERE id < 3", "date32?", "NULL NULL" },
        { "SELECT id FROM (SELECT id, NULL AS x FROM notes) AS t WHERE x = 'a' OR id = 1", "int32", "1" },
        { "SELECT id FROM notes WHERE book IN (SELECT NULL FROM notes)", "int32", "" },
        { "SELECT id FROM notes WHERE book NOT IN (SELECT NULL FROM notes WHERE id > 100) AND id < 3", "int32", "1 2" },
        { "SELECT id FROM notes WHERE id < 3 AND EXISTS (SELECT NULL FROM notes)", "int32", "1 2" },
        { "SELECT t.id, (SELECT COUNT(*) FROM notes AS n WHERE n.id < t.id AND t.x IS NULL) AS c FROM (SELECT id, NULL AS x FROM notes) AS t WHERE t.id < 3", "int32, int64?", "1:0 2:1" },
        { "SELECT id FROM notes WHERE book = (SELECT MAX(NULL) FROM notes) OR id = 1", "int32", "1" },
        { "SELECT CASE WHEN id = 1 THEN (SELECT MAX(NULL) FROM notes) ELSE book END AS x FROM notes WHERE id < 3", "utf8view?", "A NULL" },
        { "SELECT CAST((SELECT MAX(NULL) FROM notes) AS DATE) AS x FROM notes WHERE id < 3", "date32?", "NULL NULL" },
        { "SELECT id, DATE '2026-01-02' > (SELECT MAX(NULL) FROM notes) AS x FROM notes WHERE id = 1", "int32, bool?", "1:NULL" },
    };

    [Theory]
    [MemberData(nameof(Typed))]
    public Task A_null_takes_the_type_of_what_it_meets(string sql, string types, string rows) => AnswersAsync(sql, types, rows);

    /// <summary>A NULL gives a parameter no type: what is bound could be anything.</summary>
    [Theory]
    [InlineData("SELECT COALESCE(@p, NULL) AS x FROM notes")]
    [InlineData("SELECT id FROM (SELECT id, NULL AS x FROM notes) AS t WHERE x = @p")]
    public async Task A_parameter_beside_only_a_null_is_refused_by_name(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync("vectorised");
        var refused = await Assert.ThrowsAsync<PlanningException>(
            async () => await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken));
        Assert.Contains("@p has nothing beside it to give it a type", refused.Message, StringComparison.Ordinal);
    }

    private async Task AnswersAsync(string sql, string types, string rows)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        foreach (var place in (string[])["vectorised", "reference", "sqlite", "duckdb", "postgresql"])
        {
            await using var engine = await EngineAsync(place);
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            var got = string.Join(", ", prepared.OutputSchema.FieldsList.Select(f => f.DataType.Name + (f.IsNullable ? "?" : string.Empty)));
            Assert.True(got == types, $"{place}: {sql} has the columns {got} where {types} was expected");
            got = await RowsAsync(engine, prepared);
            Assert.True(got == rows, $"{place}: {sql} answered {got} where {rows} was expected");
        }
    }

    private static async Task<string> RowsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: TestContext.Current.CancellationToken);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join(":", row.Select(Shown))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return string.Join(" ", rows);
    }

    private static string Shown(object? value) => value switch
    {
        null => "NULL",
        string text => text,
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        System.Collections.IEnumerable list => "[" + string.Join(",", list.Cast<object?>().Select(Shown)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private static int _databases;

    private string FileOf(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-nulls-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }

    private static async Task RunAsync(System.Data.Common.DbConnection connection)
    {
        await using (connection)
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = Table;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<ChalkEngine> EngineAsync(string place)
    {
        ISourceRuntime source;
        switch (place)
        {
            case "sqlite":
                var sqlite = "Data Source=" + FileOf("sqlite");
                await RunAsync(new SqliteConnection(sqlite));
                source = new AdoSourceBuilder("db", SqliteFactory.Instance, sqlite, "main")
                    .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite)).DiscoverTables().Build();
                break;
            case "duckdb":
                var duck = "DataSource=" + FileOf("duckdb");
                await RunAsync(new DuckDBConnection(duck));
                source = new AdoSourceBuilder("db", DuckDBClientFactory.Instance, duck, "main")
                    .Dialect(DialectProfiles.DuckDb).Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb)).DiscoverTables().Build();
                break;
            case "postgresql":
                var database = postgres.Fixture.CreateDatabase("nulls_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
                await RunAsync(new NpgsqlConnection(database));
                source = new AdoSourceBuilder("db", NpgsqlFactory.Instance, database, "public")
                    .Dialect(DialectProfiles.PostgreSql).Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql)).DiscoverTables().Build();
                break;
            default:
                source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("notes", Notes).Build();
                break;
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "nulls-" + place,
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
