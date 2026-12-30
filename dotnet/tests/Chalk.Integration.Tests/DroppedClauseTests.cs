using Chalk.Catalog;
using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// What a statement says and nothing here follows is refused by name. Each of these used to be dropped without a
/// word: a cast's <c>FORMAT</c>, <c>WITHIN DISTINCT</c>, the unit of an interval given to Spark's <c>DATE_ADD</c>,
/// and the rest of <c>1_000</c> after its underscore.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DroppedClauseTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Day(int Id, DateOnly On, string Text);

    private static readonly Day[] Days = [new(1, new(2024, 3, 31), "2017-05-01"), new(2, new(2024, 4, 1), "2018-06-02")];

    private const string Table =
        "CREATE TABLE days(id INTEGER NOT NULL, \"on\" DATE NOT NULL, text VARCHAR(20) NOT NULL); "
        + "INSERT INTO days VALUES (1, '2024-03-31', '2017-05-01'), (2, '2024-04-01', '2018-06-02')";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    private const string Format = "CAST with a FORMAT, over anything but a constant is not supported";
    private const string Within = "WITHIN DISTINCT is not supported";
    private const string Underscore = "A number with an underscore in it (at line 1, column";

    /// <summary>The library a statement names, the statement, and what its refusal says.</summary>
    private static readonly (string Library, string Sql, string Said)[] Refused =
    [
        ("", "SELECT CAST(\"on\" AS VARCHAR FORMAT 'YYYY') FROM days", Format),
        ("", "SELECT CAST(\"on\" AS VARCHAR(4) FORMAT 'YYYY') FROM days", Format),
        ("", "SELECT CAST(text AS DATE FORMAT 'YYYY-DD-MM') FROM days", Format),
        ("", "SELECT id FROM days WHERE CAST(\"on\" AS VARCHAR FORMAT 'YYYY') = '2024'", Format),
        ("", "SELECT COUNT(*) FROM days GROUP BY CAST(\"on\" AS VARCHAR FORMAT 'YYYY')", Format),
        ("", "SELECT id FROM days ORDER BY CAST(\"on\" AS VARCHAR FORMAT 'YYYY')", Format),
        ("", "SELECT MAX(CAST(\"on\" AS VARCHAR FORMAT 'YYYY')) FROM days", Format),
        ("", "SELECT SUM(id) WITHIN DISTINCT (\"on\") FROM days", Within),
        ("", "SELECT \"on\" FROM days GROUP BY \"on\" HAVING COUNT(*) WITHIN DISTINCT (id) > 1", Within),
        ("Spark", "SELECT DATE_ADD(\"on\", INTERVAL '2' MONTH) FROM days", "DATE_ADD by an INTERVAL is not supported"),
        ("Hive", "SELECT DATE_ADD(\"on\", INTERVAL '2' MONTH) FROM days", "DATE_ADD by an INTERVAL is not supported"),
        ("Spark", "SELECT DATE_SUB(\"on\", INTERVAL '3' YEAR) FROM days", "DATE_SUB by an INTERVAL is not supported"),
        ("Spark", "SELECT DATE_ADD(\"on\", 2.5) FROM days", "DATE_ADD by part of a number is not supported"),
        ("Spark", "SELECT ADD_MONTHS(\"on\", INTERVAL '2' DAY) FROM days", "ADD_MONTHS by an INTERVAL is not supported"),
        ("Spark", "SELECT id FROM days WHERE DATE_ADD(\"on\", INTERVAL '1' YEAR) > DATE '2024-06-01'", "DATE_ADD by an INTERVAL is not supported"),
        ("", "SELECT 1_000", Underscore),
        ("", "SELECT id, 1_000 FROM days", Underscore),
        ("", "SELECT id + 1_000 FROM days", Underscore),
        ("", "SELECT * FROM (SELECT 1_000) AS t", Underscore),
        ("", "SELECT 1.5_0", Underscore),
    ];

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task What_would_be_dropped_is_refused_by_name(string place)
    {
        await using var engine = await _places.EngineAsync(place, "days", Days, Table);
        var wrong = new List<string>();
        foreach (var (library, sql, said) in Refused)
        {
            var got = await TablePlaces.AnswerAsync(engine, Of(library), sql);
            if (!got.Contains(said, StringComparison.Ordinal))
            {
                wrong.Add($"{sql}\n   answered {got}\n   not      {said}");
            }
        }

        TablePlaces.AssertNone(wrong);
    }

    /// <summary>What looks like them and is followed.</summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task What_is_followed_still_answers(string place)
    {
        await using var engine = await _places.EngineAsync(place, "days", Days, Table);
        var wrong = new List<string>();
        foreach (var (library, sql, answer) in new[]
        {
            ("", "SELECT CAST(DATE '2024-03-31' AS VARCHAR FORMAT 'YYYY') FROM days", "2024 2024"),
            ("", "SELECT id FROM days WHERE \"on\" > CAST('2024-31-03' AS DATE FORMAT 'YYYY-DD-MM')", "2"),
            ("", "SELECT CAST(\"on\" AS VARCHAR(4)) FROM days ORDER BY id", "2024 2024"),
            ("", "SELECT SUM(DISTINCT id) FROM days", "3"),
            ("Spark", "SELECT id FROM days WHERE DATE_ADD(\"on\", 1) = DATE '2024-04-01'", "1"),
            ("Spark", "SELECT id FROM days WHERE DATE_SUB(\"on\", id) = DATE '2024-03-30' ORDER BY id", "1 2"),
            ("Spark", "SELECT id FROM days WHERE ADD_MONTHS(\"on\", 1) = DATE '2024-04-30'", "1"),
            ("", "SELECT 1 AS _000 FROM days", "1 1"),
            ("", "SELECT 1 _000 FROM days", "1 1"),
            ("", "SELECT id _1 FROM days ORDER BY id", "1 2"),
        })
        {
            var got = await TablePlaces.AnswerAsync(engine, Of(library), sql);
            if (got != answer)
            {
                wrong.Add($"{sql}\n   answered {got}\n   not      {answer}");
            }
        }

        TablePlaces.AssertNone(wrong);
    }

    private static PrepareOptions? Of(string library) => library switch
    {
        "Spark" => new PrepareOptions { Libraries = [SqlLibrary.Spark] },
        "Hive" => new PrepareOptions { Libraries = [SqlLibrary.Hive] },
        _ => null,
    };
}
