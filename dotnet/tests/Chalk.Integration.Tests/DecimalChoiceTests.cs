using Chalk.Catalog;
using Chalk.Client;
using Chalk.Incremental;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using static Chalk.Integration.Tests.TablePlaces;

namespace Chalk.Integration.Tests;

/// <summary>
/// A value that is one of several DECIMALs, as a <c>CASE</c>, a <c>COALESCE</c>, a <c>GREATEST</c> or a
/// <c>UNION</c> gives, where no DECIMAL of 38 digits holds every value of them all (D424). It had room for
/// every whole digit and rounded the places, so <c>COALESCE(SUM(rate), SUM(price))</c> answered 0.12 for a
/// rate of 0.1234. It keeps the places now, in every place a statement may run, and a value too large to
/// stand beside them is refused.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DecimalChoiceTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Total(
        int Id,
        [property: ChalkColumn(Precision = 10, Scale = 4)] decimal? Rate,
        [property: ChalkColumn(Precision = 10, Scale = 2)] decimal Price,
        [property: ChalkColumn(Precision = 38, Scale = 18)] decimal? Fine,
        [property: ChalkColumn(Precision = 38, Scale = 0)] decimal Whole,
        long Big);

    private static readonly Total[] Totals =
    [
        new(1, 0.1234m, 1.25m, 0.6m, 1m, 1),
        new(2, null, 2.50m, null, 3m, 2),
        new(3, 0.5m, 2.50m, 1.4m, 1m, 3),
        new(4, null, 0.01m, null, -7m, -4),
    ];

    private readonly TablePlaces _places = new(sidecar, postgres);

    public static TheoryData<string> Places => TablePlaces.All;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    private static string Table(IEnumerable<Total> rows) =>
        "CREATE TABLE totals(id INTEGER NOT NULL, rate DECIMAL(10,4), price DECIMAL(10,2) NOT NULL, fine DECIMAL(38,18), whole DECIMAL(38,0) NOT NULL, big BIGINT NOT NULL);"
        + " INSERT INTO totals VALUES "
        + string.Join(", ", rows.Select(t => $"({t.Id}, {Sql(t.Rate)}, {Sql(t.Price)}, {Sql(t.Fine)}, {Sql(t.Whole)}, {t.Big})"));

    private static readonly (string Sql, string Answer)[] Choices =
    [
        ("SELECT COALESCE(SUM(rate), SUM(price)) FROM totals GROUP BY id ORDER BY id", "0.1234 2.5 0.5 0.01"),
        ("SELECT CASE WHEN id = 1 THEN SUM(rate) ELSE SUM(price) END FROM totals GROUP BY id ORDER BY id", "0.1234 2.5 2.5 0.01"),
        ("SELECT COALESCE(SUM(price), 0.0001) FROM totals WHERE id > 9", "0.0001"),
        ("SELECT COALESCE(fine, whole) FROM totals ORDER BY id", "0.6 3 1.4 -7"),
        ("SELECT COALESCE(whole, fine) FROM totals ORDER BY id", "1 3 1 -7"),
        ("SELECT COALESCE(rate, fine, whole) FROM totals ORDER BY id", "0.1234 3 0.5 -7"),
        ("SELECT CASE WHEN id = 1 THEN fine WHEN id = 2 THEN whole END FROM totals ORDER BY id", "0.6 3 null null"),
        ("SELECT CASE id WHEN 1 THEN whole ELSE fine END FROM totals ORDER BY id", "1 null 1.4 null"),
        ("SELECT GREATEST(fine, whole) FROM totals ORDER BY id", "1 3 1.4 -7"),
        ("SELECT LEAST(fine, whole) FROM totals ORDER BY id", "0.6 3 1 -7"),
        ("SELECT NULLIF(COALESCE(fine, whole), 0.6) FROM totals ORDER BY id", "null 3 1.4 -7"),
        ("SELECT COALESCE(CAST(fine AS DECIMAL(38, 20)), big) FROM totals ORDER BY id", "0.6 2 1.4 -4"),
        ("SELECT COALESCE(fine, whole) * 2 FROM totals ORDER BY id", "1.2 6 2.8 -14"),
        ("SELECT COALESCE(CAST(fine AS DECIMAL(38, 0)), whole) FROM totals ORDER BY id", "1 3 1 -7"),
        ("SELECT id FROM totals WHERE COALESCE(fine, whole) > 0.5 AND COALESCE(fine, whole) < 1.5 ORDER BY id", "1 3"),
        ("SELECT id FROM totals WHERE COALESCE(fine, whole) = whole ORDER BY id", "2 4"),
        ("SELECT id FROM totals WHERE COALESCE(fine, whole) IN (0.6, 3) ORDER BY id", "1 2"),
        ("SELECT id FROM totals WHERE CASE WHEN id < 3 THEN fine ELSE whole END < 1 ORDER BY id", "1 4"),
        ("SELECT id FROM totals GROUP BY id HAVING COALESCE(SUM(rate), SUM(price)) = 0.1234", "1"),
        ("SELECT COUNT(*) FROM totals GROUP BY COALESCE(fine, whole) ORDER BY COALESCE(fine, whole)", "1 1 1 1"),
        ("SELECT id FROM totals ORDER BY COALESCE(fine, whole)", "4 1 3 2"),
        ("SELECT DISTINCT COALESCE(fine, whole) FROM totals ORDER BY 1", "-7 0.6 1.4 3"),
        ("SELECT SUM(COALESCE(fine, whole)) FROM totals WHERE id < 3", "3.6"),
        ("SELECT MAX(COALESCE(fine, whole)) FROM totals WHERE id IN (1, 3)", "1.4"),
        ("SELECT SUM(COALESCE(fine, whole)) OVER (ORDER BY id) FROM totals ORDER BY id", "0.6 3.6 5 -2"),
        ("SELECT a.id FROM totals a JOIN totals b ON COALESCE(a.fine, a.whole) = b.fine ORDER BY a.id", "1 3"),
        ("SELECT id FROM totals WHERE fine IN (SELECT COALESCE(fine, whole) FROM totals) ORDER BY id", "1 3"),
        ("SELECT v FROM (SELECT CASE WHEN id < 3 THEN fine ELSE whole END AS v FROM totals) t WHERE v IS NOT NULL ORDER BY v", "-7 0.6 1"),
        ("SELECT v FROM (VALUES (CAST(0.6 AS DECIMAL(38, 18))), (CAST(2 AS DECIMAL(38, 0)))) AS t(v) ORDER BY v", "0.6 2"),
        ("SELECT fine FROM totals WHERE id = 1 UNION ALL SELECT whole FROM totals WHERE id = 2 ORDER BY 1", "0.6 3"),
        ("SELECT rate FROM totals WHERE id = 1 UNION ALL SELECT whole FROM totals WHERE id = 1 UNION ALL SELECT fine FROM totals WHERE id = 1 ORDER BY 1", "0.1234 0.6 1"),
        ("SELECT SUM(price) FROM totals WHERE id = 1 UNION ALL SELECT SUM(rate) FROM totals WHERE id = 1 ORDER BY 1", "0.1234 1.25"),
        ("SELECT fine FROM totals WHERE fine IS NOT NULL UNION SELECT whole FROM totals ORDER BY 1", "-7 0.6 1 1.4 3"),
        ("SELECT COALESCE(fine, whole) FROM totals INTERSECT SELECT whole FROM totals ORDER BY 1", "-7 3"),
        ("SELECT fine FROM totals WHERE fine IS NOT NULL EXCEPT SELECT whole FROM totals ORDER BY 1", "0.6 1.4"),
    ];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Choices_in(string place)
    {
        await using var engine = await _places.EngineAsync(place, "totals", Totals, Table(Totals));
        var wrong = new List<string>();
        foreach (var (sql, answer) in Choices)
        {
            await ExpectAsync(engine, wrong, sql, answer);
        }

        await ExpectAsync(engine, wrong, "SELECT COALESCE(SUM(price), CAST(@x AS DECIMAL(10, 4))) FROM totals WHERE id > 9", "0.0001", 0.0001m);
        await ExpectAsync(engine, wrong, "SELECT id FROM totals WHERE COALESCE(fine, whole) = @x", "1", 0.6m);
        AssertNone(wrong);
    }

    /// <summary>A whole number of 25 digits does not fit beside 18 places. Nothing is rounded to make room for it.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_value_too_large_is_refused_in(string place)
    {
        Total[] rows = [Totals[0], new(2, null, 0, null, 9_000_000_000_000_000_000_000_000m, 0)];
        await using var engine = await _places.EngineAsync(place, "totals", rows, Table(rows));
        foreach (var sql in new[]
        {
            "SELECT COALESCE(fine, whole) FROM totals",
            "SELECT CASE WHEN id = 1 THEN fine ELSE whole END FROM totals",
            "SELECT GREATEST(fine, whole) FROM totals",
            "SELECT fine FROM totals UNION ALL SELECT whole FROM totals",
        })
        {
            Assert.StartsWith("ERROR", await AnswerAsync(engine, sql), StringComparison.Ordinal);
        }

        var wrong = new List<string>();
        await ExpectAsync(engine, wrong, "SELECT COALESCE(fine, whole) FROM totals WHERE id = 1", "0.6");
        await ExpectAsync(engine, wrong, "SELECT COALESCE(CAST(fine AS DECIMAL(38, 0)), whole) FROM totals ORDER BY id", "1 9000000000000000000000000");
        AssertNone(wrong);

        // Compared exactly, except by DuckDB, which casts the one to the other's places first.
        var compared = await AnswerAsync(engine, "SELECT id FROM totals WHERE fine < whole");
        Assert.True(place.StartsWith("duckdb", StringComparison.Ordinal) ? compared.StartsWith("ERROR", StringComparison.Ordinal) : compared == "1", compared);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_union_or_a_join_with_a_table_in_process_and(string place)
    {
        await using var engine = await _places.EngineAsync(
            place,
            new CrossSourceJoinPolicy { Pairs = [new SourcePairRule { LeftSource = "", RightSource = "db", Allowed = [JoinStrategy.Local] }] },
            new PocoSourceBuilder("own", "own").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("totals", Totals).Build(),
            await _places.SourceAsync(place, "totals", Totals, Table(Totals)));
        var wrong = new List<string>();
        await ExpectAsync(engine, wrong, "SELECT fine FROM own.totals WHERE id = 1 UNION ALL SELECT whole FROM main.totals WHERE id = 2 ORDER BY 1", "0.6 3");
        await ExpectAsync(engine, wrong, "SELECT whole FROM own.totals WHERE id = 1 UNION SELECT fine FROM main.totals WHERE id = 1 ORDER BY 1", "0.6 1");
        await ExpectAsync(engine, wrong, "SELECT COALESCE(b.fine, a.whole) FROM own.totals a JOIN main.totals b ON a.id = b.id ORDER BY a.id", "0.6 3 1.4 -7");
        await ExpectAsync(engine, wrong, "SELECT COALESCE(a.fine, b.whole) FROM own.totals a JOIN main.totals b ON a.id = b.id ORDER BY a.id", "0.6 3 1.4 -7");
        AssertNone(wrong);
    }

    private struct RowKey
    {
        public long Key;
    }

    private struct RowValue
    {
        public double Total;
        public double Chosen;
    }

    private sealed class Replica : IViewSink<RowKey, RowValue>
    {
        public SortedDictionary<long, RowValue> Rows { get; } = [];

        public void Reset() => Rows.Clear();

        public void Upsert(in RowKey key, in RowValue row) => Rows[key.Key] = row;

        public void Delete(in RowKey key) => Rows.Remove(key.Key);

        public void Commit(long version, uint checksum)
        {
        }
    }

    [Theory]
    [InlineData(ViewMaintenance.Incremental)]
    [InlineData(ViewMaintenance.Recompute)]
    public async Task A_maintained_view_keeps_the_places(ViewMaintenance maintenance)
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("totals", (IReadOnlyList<Total>)Totals, out var table, t => t.Keyed(a => a.Id))
            .Build();
        await using var engine = await _places.EngineAsync("vectorised", null, source);
        await using var view = await engine.MaterializeAsync(
            "SELECT CAST(id AS BIGINT) AS k, CAST(COALESCE(SUM(rate), SUM(price)) AS DOUBLE) AS total, CAST(SUM(COALESCE(fine, whole)) AS DOUBLE) AS chosen FROM totals GROUP BY id",
            new ViewOptions<RowKey, RowValue>
            {
                Key = ["k"],
                LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                Maintenance = maintenance,
                Map = static (in ViewRow row, out RowKey key, out RowValue value) =>
                {
                    key = new RowKey { Key = row.GetInt64(0) };
                    value = new RowValue { Total = row.GetDouble(1), Chosen = row.GetDouble(2) };
                },
            },
            ct);
        var replica = new Replica();
        var cursor = ViewCursor.Start;
        view.Drain(ref cursor, replica);
        Assert.Equal([(0.1234, 0.6), (2.5, 3), (0.5, 1.4), (0.01, -7)], replica.Rows.Values.Select(v => (v.Total, v.Chosen)));

        await engine.RefreshAsync(r => r.Upsert(table, [Totals[0] with { Rate = null, Fine = 0.7m }, Totals[1] with { Rate = 0.0001m }]), ct);
        await view.UpdateAsync(ct);
        view.Drain(ref cursor, replica);
        Assert.Equal([(1.25, 0.7), (0.0001, 3), (0.5, 1.4), (0.01, -7)], replica.Rows.Values.Select(v => (v.Total, v.Chosen)));
    }
}
