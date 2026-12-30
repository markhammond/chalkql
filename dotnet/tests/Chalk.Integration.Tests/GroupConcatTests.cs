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
}
