namespace Chalk.Integration.Tests;

/// <summary>
/// An <c>ORDER BY</c> of a table's column where the statement gives a new column the same name. A bare name in
/// <c>ORDER BY</c> is the new column and <c>t.id</c> is the table's, in ChalkQL as in every database. Sent to one
/// as a bare name, the second was sorted as the first, with no error.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OrderByColumnTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Person(int Id, int? Dept, string Name);

    private static readonly Person[] Staff = [new(1, 10, "bob"), new(2, 20, "ann"), new(3, 10, "cy"), new(4, null, "di")];

    private const string Table =
        "CREATE TABLE staff(id INTEGER NOT NULL, dept INTEGER, name VARCHAR(9) NOT NULL); "
        + "INSERT INTO staff VALUES (1, 10, 'bob'), (2, 20, 'ann'), (3, 10, 'cy'), (4, NULL, 'di')";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task The_tables_column_is_sorted_by_and_not_the_new_one(string place)
    {
        await using var engine = await _places.EngineAsync(place, "staff", Staff, Table);
        var wrong = new List<string>();

        await Expect("SELECT -id AS id, id AS k FROM staff ORDER BY staff.id", "-1 -2 -3 -4");
        await Expect("SELECT -id AS id FROM staff ORDER BY staff.id", "-1 -2 -3 -4");
        await Expect("SELECT -id AS ID, id AS k FROM staff ORDER BY staff.id", "-1 -2 -3 -4");
        await Expect("SELECT -id AS id, id AS k FROM staff AS t ORDER BY t.id DESC", "-4 -3 -2 -1");
        await Expect("SELECT -id AS id, id AS k FROM staff ORDER BY staff.id LIMIT 2", "-1 -2");
        await Expect("SELECT -id AS id, id AS k FROM staff ORDER BY staff.id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", "-2 -3");
        await Expect("SELECT 'x' || name AS name, name AS k FROM staff ORDER BY staff.name", "xann xbob xcy xdi");
        await Expect("SELECT 5 - id AS name, name AS k FROM staff ORDER BY staff.name", "3 4 2 1");

        // Two columns that change names.
        await Expect("SELECT dept AS id, id AS dept FROM staff ORDER BY staff.id", "10 20 10 null");
        await Expect("SELECT dept AS id, id AS dept FROM staff ORDER BY staff.dept DESC, staff.id DESC", "null 20 10 10");
        await Expect("SELECT dept AS id, id AS dept FROM staff ORDER BY staff.dept NULLS FIRST, staff.id", "null 10 10 20");

        // Grouped, without the repeated rows, joined, and over a sub-query.
        await Expect("SELECT -MIN(dept) AS dept, dept AS k FROM staff WHERE dept > 0 GROUP BY dept ORDER BY staff.dept", "-10 -20");
        await Expect("SELECT -SUM(id) AS dept, dept AS k FROM staff WHERE dept > 0 GROUP BY dept HAVING SUM(id) > 0 ORDER BY staff.dept", "-4 -2");
        await Expect("SELECT DISTINCT -dept AS dept, dept AS k FROM staff WHERE dept > 0 ORDER BY 2", "-10 -20");
        await Expect("SELECT -a.id AS id, a.id AS k FROM staff AS a JOIN staff AS b ON a.id = b.id ORDER BY a.id", "-1 -2 -3 -4");
        await Expect("SELECT -id AS id, id AS k FROM (SELECT id FROM staff WHERE id > 1) AS s ORDER BY s.id", "-2 -3 -4");
        await Expect("WITH s AS (SELECT id FROM staff WHERE id < 3) SELECT -id AS id, id AS k FROM s ORDER BY s.id", "-1 -2");
        await Expect("SELECT id FROM (SELECT -id AS id, id AS k FROM staff ORDER BY staff.id LIMIT 2) AS s ORDER BY id", "-2 -1");
        await Expect("SELECT -id AS id, ROW_NUMBER() OVER (ORDER BY id) AS k FROM staff ORDER BY staff.id", "-1 -2 -3 -4");
        await Expect("SELECT -id AS id, id AS k FROM staff WHERE id > 2 ORDER BY staff.id", "-3 -4");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_bare_name_is_the_new_column(string place)
    {
        await using var engine = await _places.EngineAsync(place, "staff", Staff, Table);
        var wrong = new List<string>();

        await Expect("SELECT -id AS id, id AS k FROM staff ORDER BY id", "-4 -3 -2 -1");
        await Expect("SELECT -id AS id FROM staff ORDER BY id DESC", "-1 -2 -3 -4");
        await Expect("SELECT -id AS id FROM staff ORDER BY id LIMIT 2", "-4 -3");
        await Expect("SELECT dept AS id, id AS dept FROM staff ORDER BY dept", "10 20 10 null");
        await Expect("SELECT -id AS id FROM staff ORDER BY 1", "-4 -3 -2 -1");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }
}
