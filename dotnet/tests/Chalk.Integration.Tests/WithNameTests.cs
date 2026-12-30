using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A name a <c>WITH</c> gives is found in whatever case it is used, as every other name is. It used to be
/// matched exactly, so <c>WITH Dept AS (…) SELECT * FROM dept</c> read the table <c>dept</c> without a word.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class WithNameTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Dept(int Id, string Name);

    private static readonly Dept[] Depts = [new(10, "ten"), new(20, "twenty")];

    private const string Table =
        "CREATE TABLE dept(id INTEGER NOT NULL, name VARCHAR(9) NOT NULL); INSERT INTO dept VALUES (10, 'ten'), (20, 'twenty')";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_WITH_name_is_found_in_any_case_and_before_a_table(string place)
    {
        await using var engine = await _places.EngineAsync(place, "dept", Depts, Table);
        var wrong = new List<string>();

        // Over a table of the same name, which must not be read.
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT * FROM dept", "1");
        await Expect("WITH dept AS (SELECT 1 AS id) SELECT * FROM DEPT", "1");
        await Expect("WITH \"Dept\" AS (SELECT 1 AS id) SELECT * FROM dept", "1");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT id FROM dept AS d", "1");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT dept.id + Dept.id FROM dept", "2");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT DEPT.* FROM dept", "1");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT (SELECT MAX(id) FROM dept)", "1");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT id FROM dept UNION ALL SELECT id + 1 FROM DEPT", "1 2");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT a.id FROM dept AS a JOIN DEPT AS b ON a.id = b.id", "1");
        await Expect("WITH Dept AS (SELECT 1 AS id) SELECT a.id FROM dept AS a, LATERAL (SELECT id FROM DEPT WHERE id = a.id) AS b", "1");
        await Expect("WITH Dept AS (SELECT 1 AS id) TABLE dept", "1");
        await Expect("WITH Dept (Id) AS (VALUES (1)) SELECT ID FROM dept ORDER BY dept.id", "1");

        // A later name reads an earlier one, a WITH's own query reads the table, and the nearest WITH wins.
        await Expect("WITH A AS (SELECT 1 AS id), B AS (SELECT id + 1 AS id FROM a) SELECT id FROM b", "2");
        await Expect("WITH Dept AS (SELECT id FROM dept WHERE id > 10) SELECT id FROM dept", "20");
        await Expect("WITH D AS (SELECT 1 AS id) SELECT * FROM (WITH d AS (SELECT 2 AS id) SELECT * FROM D) AS t", "2");
        await Expect("WITH d AS (SELECT 1 AS id), t AS (WITH e AS (SELECT id FROM D) SELECT * FROM E) SELECT * FROM T", "1");

        // Two names that differ only in case are two names.
        await Expect("WITH q AS (SELECT 1 AS id), Q AS (SELECT 2 AS id) SELECT * FROM q", "1");
        await Expect("WITH q AS (SELECT 1 AS id), Q AS (SELECT 2 AS id) SELECT * FROM Q", "2");

        // With the table in the same statement, under a name of its own or that of its source.
        await Expect("WITH Few AS (SELECT 10 AS id) SELECT dept.name FROM dept JOIN few ON few.id = dept.id", "ten");
        await Expect("WITH Few AS (SELECT 20 AS id) SELECT name FROM dept WHERE id IN (SELECT id FROM FEW)", "twenty");
        await Expect("WITH Few AS (SELECT 20 AS id) SELECT name FROM dept WHERE EXISTS (SELECT 1 FROM few WHERE few.id = dept.id)", "twenty");
        await Expect("WITH Few AS (SELECT id, name FROM dept WHERE id = @id) SELECT name FROM few", "twenty", 20);

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer, params object?[] values) =>
            TablePlaces.ExpectAsync(engine, wrong, sql, answer, values);
    }
}
