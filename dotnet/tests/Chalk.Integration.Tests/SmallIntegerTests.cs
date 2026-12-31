using Chalk.Arrow;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A sum of <c>SMALLINT</c>s or <c>INTEGER</c>s is a <c>BIGINT</c>, as PostgreSQL's is. It was of the column's own
/// type, so a sum past 32,767 failed, and so did an average of values that add up to more.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SmallIntegerTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Lot(int Id, string Book, short Qty, int Units, short? Spare);

    private static readonly Lot[] Lots =
    [
        new(1, "a", 32767, 2147483647, null), new(2, "a", 32767, 2147483647, 5), new(3, "b", 32767, 1, -3), new(4, "b", 1, 2, null),
    ];

    private const string Table =
        "CREATE TABLE lots(id INTEGER NOT NULL, book VARCHAR(9) NOT NULL, qty SMALLINT NOT NULL, units INTEGER NOT NULL, spare SMALLINT); "
        + "INSERT INTO lots VALUES (1, 'a', 32767, 2147483647, NULL), (2, 'a', 32767, 2147483647, 5), (3, 'b', 32767, 1, -3), (4, 'b', 1, 2, NULL)";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_sum_of_small_integers_has_room(string place)
    {
        await using var engine = await _places.EngineAsync(place, "lots", Lots, Table);
        var wrong = new List<string>();

        await Expect("SELECT SUM(qty) FROM lots", "98302");
        await Expect("SELECT SUM(units) FROM lots", "4294967297");
        await Expect("SELECT SUM(qty) FROM lots GROUP BY book ORDER BY book", "65534 32768");
        await Expect("SELECT SUM(units) FROM lots GROUP BY book ORDER BY SUM(units)", "3 4294967294");
        await Expect("SELECT book FROM lots GROUP BY book HAVING SUM(units) > 3000000000", "a");
        await Expect("SELECT SUM(qty) FILTER (WHERE id < 3) FROM lots", "65534");
        await Expect("SELECT SUM(DISTINCT units) FROM lots", "2147483650");
        await Expect("SELECT SUM(qty) OVER (ORDER BY id) FROM lots ORDER BY id", "32767 65534 98301 98302");
        await Expect("SELECT SUM(units) OVER (PARTITION BY book ORDER BY id) FROM lots ORDER BY id", "2147483647 4294967294 1 3");
        await Expect("SELECT SUM(n) FROM (SELECT SUM(qty) AS n FROM lots GROUP BY book UNION ALL SELECT SUM(units) FROM lots) AS t", "4295065599");
        await Expect("SELECT SUM(spare) FROM lots", "2");
        await Expect("SELECT SUM(spare) FROM lots WHERE id = 1", "null");
        await Expect("SELECT COALESCE(SUM(units), 0) + 1 FROM lots", "4294967298");
        await Expect("SELECT (SELECT SUM(units) FROM lots) - 1 FROM lots WHERE id = 1", "4294967296");
        await Expect("SELECT CASE WHEN SUM(qty) > 40000 THEN 'large' ELSE 'small' END FROM lots", "large");
        await Expect("SELECT AVG(qty) FROM lots", "24575.5");
        await Expect("SELECT AVG(units) FROM lots GROUP BY book ORDER BY book", "2147483647 1.5");
        await Expect("SELECT AVG(qty) OVER (PARTITION BY book) FROM lots ORDER BY id", "32767 32767 16384 16384");
        await Expect("SELECT CAST(STDDEV_POP(qty) AS INTEGER) FROM lots", "14188");
        await Expect("SELECT CAST(VAR_POP(qty) AS BIGINT) FROM lots", "201302017");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    /// <summary>The type a host reads, which is the same wherever the sum is made.</summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_host_reads_a_long(string place)
    {
        await using var engine = await _places.EngineAsync(place, "lots", Lots, Table);
        var ct = TestContext.Current.CancellationToken;
        await using var run = await engine.ExecuteAsync(
            await engine.PrepareAsync("SELECT SUM(qty), SUM(units), SUM(spare), SUM(CAST(units AS BIGINT)) FROM lots", ct: ct), ct: ct);

        await foreach (var batch in run.Batches.WithCancellation(ct))
        {
            using (batch)
            {
                Assert.All(batch.ToRows().Single(), value => Assert.IsType<long>(value));
            }
        }
    }
}
