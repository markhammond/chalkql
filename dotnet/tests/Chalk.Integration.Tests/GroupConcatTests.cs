using Chalk.Catalog;
using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>MySQL's <c>GROUP_CONCAT</c> puts a comma between its values where the statement names no separator.</summary>
[Collection(SidecarCollection.Name)]
public sealed class GroupConcatTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Tag(int Id, string Book, string? Name);

    private static readonly Tag[] Tags = [new(1, "A", "x"), new(2, "A", "y"), new(3, "A", "x"), new(4, "B", null), new(5, "B", "z")];

    private const string Table =
        "CREATE TABLE tags(id INTEGER NOT NULL, book VARCHAR(9) NOT NULL, name VARCHAR(9)); "
        + "INSERT INTO tags VALUES (1, 'A', 'x'), (2, 'A', 'y'), (3, 'A', 'x'), (4, 'B', NULL), (5, 'B', 'z')";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_comma_stands_between_the_values_unless_another_separator_is_named(string place)
    {
        await using var engine = await _places.EngineAsync(place, "tags", Tags, Table);
        var wrong = new List<string>();

        await Expect("SELECT GROUP_CONCAT(name ORDER BY id) FROM tags", "x,y,x,z");
        await Expect("SELECT GROUP_CONCAT(name ORDER BY id DESC) FROM tags", "z,x,y,x");
        await Expect("SELECT GROUP_CONCAT(DISTINCT name ORDER BY name) FROM tags", "x,y,z");
        await Expect("SELECT GROUP_CONCAT(name ORDER BY id SEPARATOR '; ') FROM tags", "x; y; x; z");
        await Expect("SELECT GROUP_CONCAT(name ORDER BY id SEPARATOR '') FROM tags", "xyxz");
        await Expect("SELECT GROUP_CONCAT(name ORDER BY id) FROM tags GROUP BY book ORDER BY book", "x,y,x z");
        await Expect("SELECT GROUP_CONCAT(name ORDER BY id) FROM tags WHERE id < 0", "null");
        await Expect("SELECT GROUP_CONCAT(name) FROM tags WHERE id = 1", "x");
        await Expect("SELECT book FROM tags GROUP BY book HAVING GROUP_CONCAT(name ORDER BY id) = 'x,y,x'", "A");
        await Expect("SELECT n FROM (SELECT GROUP_CONCAT(UPPER(name) ORDER BY id) AS n FROM tags) AS t", "X,Y,X,Z");
        await Expect("SELECT GROUP_CONCAT(name ORDER BY id) FILTER (WHERE book = 'A') FROM tags", "x,y,x");

        TablePlaces.AssertNone(wrong);

        async Task Expect(string sql, string answer)
        {
            var got = await TablePlaces.AnswerAsync(engine, new PrepareOptions { Libraries = [SqlLibrary.Mysql] }, sql);
            if (got != answer)
            {
                wrong.Add($"{sql}\n   answered {got}\n   not      {answer}");
            }
        }
    }

    /// <summary>
    /// NULL is MySQL's lowest key, first in an ascending order and last in a descending one, unless the statement says.
    /// It was read as PostgreSQL's, which is the other way about.
    /// </summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_NULL_key_is_the_lowest(string place)
    {
        await using var engine = await _places.EngineAsync(place, "tags", Tags, Table);
        var wrong = new List<string>();

        const string Key = "NULLIF(id, 4)";
        await Expect($"SELECT GROUP_CONCAT(id ORDER BY {Key}) FROM tags", "4,1,2,3,5");
        await Expect($"SELECT GROUP_CONCAT(id ORDER BY {Key} DESC) FROM tags", "5,3,2,1,4");
        await Expect($"SELECT GROUP_CONCAT(id ORDER BY {Key} NULLS LAST) FROM tags", "1,2,3,5,4");
        await Expect($"SELECT GROUP_CONCAT(id ORDER BY {Key} DESC NULLS FIRST) FROM tags", "4,5,3,2,1");
        await Expect("SELECT GROUP_CONCAT(id ORDER BY name) FROM tags WHERE id > 3", "4,5");
        await Expect($"SELECT GROUP_CONCAT(id ORDER BY {Key}) FROM tags GROUP BY book ORDER BY book", "1,2,3 4,5");
        await Expect("SELECT book FROM tags GROUP BY book HAVING GROUP_CONCAT(id ORDER BY name DESC) = '5,4'", "B");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => ExpectAsync(engine, wrong, SqlLibrary.Mysql, sql, answer);
    }

    /// <summary>
    /// Several values are joined for each row, as MySQL joins them, and only <c>SEPARATOR</c> says what stands between
    /// rows. The second was taken for the separator.
    /// </summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task Several_values_are_joined_for_each_row(string place)
    {
        await using var engine = await _places.EngineAsync(place, "tags", Tags, Table);
        var wrong = new List<string>();

        await Expect("SELECT GROUP_CONCAT(name, ';' ORDER BY id) FROM tags", "x;,y;,x;,z;");
        await Expect("SELECT GROUP_CONCAT(name, '-', id ORDER BY id SEPARATOR '/') FROM tags", "x-1/y-2/x-3/z-5");
        await Expect("SELECT GROUP_CONCAT(DISTINCT name, '!' ORDER BY name) FROM tags", "x!,y!,z!");
        await Expect("SELECT GROUP_CONCAT(DISTINCT name, '!') FROM tags WHERE id <> 2 AND id < 4", "x!");
        await Expect("SELECT GROUP_CONCAT(DISTINCT name, book) FROM tags", "ERROR GROUP_CONCAT of the DISTINCT values of more than one column");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => ExpectAsync(engine, wrong, SqlLibrary.Mysql, sql, answer);
    }

    /// <summary><c>STRING_AGG</c> with no separator puts a comma between the values, as DuckDB does. It put nothing.</summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task STRING_AGG_has_a_comma_too(string place)
    {
        await using var engine = await _places.EngineAsync(place, "tags", Tags, Table);
        var wrong = new List<string>();

        foreach (var library in new SqlLibrary?[] { null, SqlLibrary.Postgresql })
        {
            await Expect("SELECT STRING_AGG(name ORDER BY id) FROM tags", "x,y,x,z");
            await Expect("SELECT STRING_AGG(name, '; ' ORDER BY id) FROM tags", "x; y; x; z");
            await Expect("SELECT STRING_AGG(name, '' ORDER BY id) FROM tags", "xyxz");
            await Expect("SELECT STRING_AGG(DISTINCT name ORDER BY name) FROM tags", "x,y,z");
            await Expect("SELECT STRING_AGG(name ORDER BY id) FROM tags GROUP BY book ORDER BY book", "x,y,x z");
            await Expect("SELECT book FROM tags GROUP BY book HAVING STRING_AGG(name ORDER BY id) = 'x,y,x'", "A");
            await Expect("SELECT STRING_AGG(name) OVER (ORDER BY id) FROM tags WHERE id < 4 ORDER BY id", "x x,y x,y,x");
            await Expect("SELECT STRING_AGG(name) FROM tags WHERE id < 0", "null");

            Task Expect(string sql, string answer) => ExpectAsync(engine, wrong, library, sql, answer);
        }

        TablePlaces.AssertNone(wrong);
    }

    private static async Task ExpectAsync(ChalkEngine engine, List<string> wrong, SqlLibrary? library, string sql, string answer)
    {
        var got = await TablePlaces.AnswerAsync(engine, library is { } named ? new PrepareOptions { Libraries = [named] } : null, sql);
        if (answer.StartsWith("ERROR", StringComparison.Ordinal)
                ? !got.StartsWith("ERROR", StringComparison.Ordinal) || !got.Contains(answer[5..].Trim(), StringComparison.Ordinal)
                : got != answer)
        {
            wrong.Add($"{library} {sql}\n   answered {got}\n   not      {answer}");
        }
    }
}
