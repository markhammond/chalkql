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
/// The order of the values in <c>LISTAGG</c>, <c>STRING_AGG</c> and <c>ARRAY_AGG</c>, and what becomes of a NULL:
/// a key that says nothing about NULL puts it last, ascending or descending, and one that does is obeyed. Under
/// both executors, and over databases.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ListOrderTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Note(int Id, string Book, int? Rank, string? Text);

    // In A the row with no rank is read between two that have one. C holds no text at all.
    private static readonly Note[] Notes =
    [
        new(1, "A", 2, "two"), new(2, "A", null, "none"), new(3, "A", 1, "one"), new(4, "A", 3, null),
        new(5, "B", null, "x"), new(6, "B", null, "y"), new(7, "C", 1, null), new(8, "C", 2, null),
    ];

    private static readonly string Table =
        "CREATE TABLE notes(id INTEGER NOT NULL, book VARCHAR(9) NOT NULL, rank INTEGER, text VARCHAR(9)); INSERT INTO notes VALUES "
        + string.Join(", ", Notes.Select(n => string.Create(
            CultureInfo.InvariantCulture,
            $"({n.Id}, '{n.Book}', {n.Rank?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}, {(n.Text is null ? "NULL" : $"'{n.Text}'")})")));

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    /// <summary>What a key says about its direction and about NULL, and the ids in the order that gives.</summary>
    public static TheoryData<string, string> Orders => new()
    {
        { "rank", "3,1,4,2" },
        { "rank ASC", "3,1,4,2" },
        { "rank DESC", "4,1,3,2" },
        { "rank NULLS LAST", "3,1,4,2" },
        { "rank DESC NULLS LAST", "4,1,3,2" },
        { "rank NULLS FIRST", "2,3,1,4" },
        { "rank DESC NULLS FIRST", "2,4,1,3" },
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task NULL_is_last_unless_the_order_puts_it_first(string order, string ids)
    {
        await AnswersAsync($"SELECT LISTAGG(CAST(id AS VARCHAR), ',') WITHIN GROUP (ORDER BY {order}) FROM notes WHERE book = 'A'", ids);
        await AnswersAsync($"SELECT STRING_AGG(CAST(id AS VARCHAR), ',' ORDER BY {order}) FROM notes WHERE book = 'A'", ids);
        await AnswersAsync($"SELECT ARRAY_AGG(id ORDER BY {order}) FROM notes WHERE book = 'A'", $"[{ids}]");
    }

    public static TheoryData<string, string> Statements => new()
    {
        // The values themselves in order, so the NULL is one of them.
        { "SELECT ARRAY_AGG(rank ORDER BY rank DESC) FROM notes WHERE book = 'A'", "[3,2,1,NULL]" },
        { "SELECT ARRAY_AGG(rank ORDER BY rank DESC NULLS FIRST) FROM notes WHERE book = 'A'", "[NULL,3,2,1]" },
        { "SELECT ARRAY_AGG(DISTINCT rank ORDER BY rank NULLS FIRST) FROM notes", "[NULL,1,2,3]" },

        // Each value once. Ordered by another column, it comes where the first of its rows does.
        { "SELECT ARRAY_AGG(DISTINCT rank ORDER BY id DESC) FROM notes", "[2,1,NULL,3]" },
        { "SELECT LISTAGG(DISTINCT book, ',') WITHIN GROUP (ORDER BY id DESC) FROM notes", "C,B,A" },
        { "SELECT STRING_AGG(DISTINCT book, ', ' ORDER BY book) FROM notes", "A, B, C" },
        { "SELECT id, LISTAGG(DISTINCT book, ',') OVER (ORDER BY id) FROM notes WHERE id > 3", "4:A 5:A,B 6:A,B 7:A,B,C 8:A,B,C" },
        { "SELECT id, ARRAY_AGG(DISTINCT rank) OVER (ORDER BY id) FROM notes WHERE id > 4", "5:[NULL] 6:[NULL] 7:[NULL,1] 8:[NULL,1,2]" },

        // A text has no way to show a NULL, so a list of texts leaves it out; an array keeps it, and FILTER takes it out.
        { "SELECT LISTAGG(text, ',') WITHIN GROUP (ORDER BY id) FROM notes WHERE book = 'A'", "two,none,one" },
        { "SELECT ARRAY_AGG(text ORDER BY id) FROM notes WHERE book = 'A'", "[two,none,one,NULL]" },
        { "SELECT ARRAY_AGG(text ORDER BY id) FILTER (WHERE text IS NOT NULL) FROM notes WHERE book = 'A'", "[two,none,one]" },

        { "SELECT ARRAY_AGG(text IGNORE NULLS ORDER BY id) FROM notes WHERE book = 'A'", "[two,none,one]" },
        { "SELECT ARRAY_AGG(text RESPECT NULLS ORDER BY id) FROM notes WHERE book = 'A'", "[two,none,one,NULL]" },
        { "SELECT ARRAY_AGG(DISTINCT rank IGNORE NULLS ORDER BY rank DESC) FROM notes", "[3,2,1]" },
        { "SELECT book, ARRAY_AGG(text IGNORE NULLS) FROM notes WHERE id > 5 GROUP BY book", "B:[y] C:NULL" },

        // A group with only NULLs is a list of them, and one with no rows has no list. DISTINCT keeps one NULL.
        { "SELECT book, ARRAY_AGG(text ORDER BY id) FROM notes WHERE id > 5 GROUP BY book", "B:[y] C:[NULL,NULL]" },
        { "SELECT ARRAY_AGG(text), LISTAGG(text, ',') FROM notes WHERE id > 6", "[NULL,NULL]:NULL" },
        { "SELECT ARRAY_AGG(text), ARRAY_AGG(id) FILTER (WHERE id > 99) FROM notes WHERE id > 99", "NULL:NULL" },
        { "SELECT ARRAY_AGG(DISTINCT text) FROM notes WHERE id > 6", "[NULL]" },
        { "SELECT ARRAY_AGG(DISTINCT rank ORDER BY rank), COUNT(DISTINCT rank) FROM notes WHERE id > 3", "[1,2,3,NULL]:3" },
        { "SELECT id, ARRAY_AGG(rank) OVER (ORDER BY id ROWS CURRENT ROW) FROM notes WHERE id BETWEEN 4 AND 5", "4:[3] 5:[NULL]" },
        { "SELECT id, ARRAY_AGG(rank) OVER (ORDER BY id ROWS BETWEEN 1 FOLLOWING AND 1 FOLLOWING) FROM notes WHERE id > 6", "7:[2] 8:NULL" },

        // Inside a sub-query, a WITH and a HAVING, and once for each group.
        { "SELECT b, l FROM (SELECT book AS b, LISTAGG(CAST(id AS VARCHAR), ',') WITHIN GROUP (ORDER BY rank DESC) AS l FROM notes GROUP BY book) AS t", "A:4,1,3,2 B:5,6 C:8,7" },
        { "WITH l AS (SELECT book, ARRAY_AGG(id ORDER BY rank NULLS FIRST) AS ids FROM notes GROUP BY book) SELECT book, ids[1] FROM l", "A:2 B:5 C:7" },
        { "SELECT book FROM notes GROUP BY book HAVING STRING_AGG(CAST(id AS VARCHAR), ',' ORDER BY rank DESC) = '4,1,3,2'", "A" },

        // A statement's own order is as it was: descending, it puts NULL first.
        { "SELECT id FROM notes WHERE book = 'A' ORDER BY rank DESC LIMIT 1", "2" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_list_answers_alike_everywhere(string sql, string answer) => await AnswersAsync(sql, answer);

    private async Task AnswersAsync(string sql, string answer)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        foreach (var place in (string[])["vectorised", "reference", "sqlite", "duckdb", "postgresql"])
        {
            await using var engine = await EngineAsync(place);
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            var got = await RowsAsync(engine, prepared);
            Assert.True(got == answer, $"{place}: {sql} answered {got} where {answer} was expected");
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
        System.Collections.IEnumerable list => "[" + string.Join(",", list.Cast<object?>().Select(Shown)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private static int _databases;

    private string FileOf(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-lists-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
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
                var database = postgres.Fixture.CreateDatabase("lists_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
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
                ContextId = "lists-" + place,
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
