using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>PERCENTILE_CONT</c> lies between two values, so over any number it is a <c>DOUBLE</c>, and over no rows
/// it is NULL. It used to have the type of the column: over an <c>INTEGER</c> it failed, and over a
/// <c>BIGINT</c> or a <c>DECIMAL</c> it was a number with no meaning.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PercentileTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Reading(int Id, string Site, short Small, long Big, decimal Price, double Ratio, int? Maybe);

    private static readonly Reading[] Readings =
    [
        new(1, "a", 10, 100, 1.25m, 0.5, 7), new(2, "a", 20, 200, 1.50m, 1.5, null), new(3, "b", 40, 400, 2.25m, 5, 9),
        new(4, "b", 80, 800, 9.75m, 8, null),
    ];

    private const string Table =
        "CREATE TABLE readings(id INTEGER NOT NULL, site VARCHAR(9) NOT NULL, small SMALLINT NOT NULL, big BIGINT NOT NULL, "
        + "price DECIMAL(9, 2) NOT NULL, ratio DOUBLE PRECISION NOT NULL, maybe INTEGER); INSERT INTO readings VALUES "
        + "(1, 'a', 10, 100, 1.25, 0.5, 7), (2, 'a', 20, 200, 1.50, 1.5, NULL), (3, 'b', 40, 400, 2.25, 5, 9), "
        + "(4, 'b', 80, 800, 9.75, 8, NULL)";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_percentile_between_two_values_is_a_double_over_any_number(string place)
    {
        await using var engine = await _places.EngineAsync(place, "readings", Readings, Table);
        var wrong = new List<string>();

        foreach (var (column, half, quarter, half_down) in new[]
        {
            ("id", "2.5", "1.75", "2.5"),
            ("small", "30", "17.5", "30"),
            ("big", "300", "175", "300"),
            ("price", "1.875", "1.4375", "1.875"),
            ("ratio", "3.25", "1.25", "3.25"),
            ("CAST(ratio AS REAL)", "3.25", "1.25", "3.25"),
            ("maybe", "8", "7.5", "8"),
        })
        {
            await Expect($"SELECT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY {column}) FROM readings", half);
            await Expect($"SELECT PERCENTILE_CONT(0.25) WITHIN GROUP (ORDER BY {column}) FROM readings", quarter);
            await Expect($"SELECT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY {column} DESC) FROM readings", half_down);
        }

        // Each clause that takes an aggregate, and the ways to name one's answer.
        const string Half = "PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY id)";
        await Expect($"SELECT {Half} FROM readings GROUP BY site ORDER BY site", "1.5 3.5");
        await Expect($"SELECT site FROM readings GROUP BY site HAVING {Half} > 2.5", "b");
        await Expect($"SELECT site FROM readings GROUP BY site ORDER BY {Half} DESC", "b a");
        await Expect($"SELECT {Half} * 2 FROM readings", "5");
        await Expect($"SELECT CAST({Half} AS INTEGER) FROM readings WHERE id < 4", "2");
        await Expect($"SELECT CASE WHEN {Half} = 2.5 THEN 'half' ELSE 'not' END FROM readings", "half");
        await Expect($"SELECT p + 1 FROM (SELECT {Half} AS p FROM readings) AS t WHERE p > 2", "3.5");
        await Expect($"WITH t AS (SELECT {Half} AS p FROM readings) SELECT p FROM t", "2.5");
        await Expect($"SELECT id FROM readings WHERE id > (SELECT {Half} FROM readings) ORDER BY id", "3 4");
        await Expect($"SELECT {Half} FROM readings UNION ALL SELECT 1.5 FROM readings WHERE id = 1", "2.5 1.5");
        await Expect($"SELECT {Half} FILTER (WHERE id > 1) FROM readings", "3");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    /// <summary>No rows have no percentile, however sure the column is to have a value.</summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task The_percentile_of_no_rows_is_NULL(string place)
    {
        await using var engine = await _places.EngineAsync(place, "readings", Readings, Table);
        var wrong = new List<string>();

        foreach (var column in new[] { "id", "big", "price", "ratio", "maybe" })
        {
            var half = $"PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY {column})";
            await TablePlaces.ExpectAsync(engine, wrong, $"SELECT {half} FROM readings WHERE id < 0", "null");
            await TablePlaces.ExpectAsync(engine, wrong, $"SELECT COALESCE({half}, -1) FROM readings WHERE id < 0", "-1");
            await TablePlaces.ExpectAsync(engine, wrong, $"SELECT {half} IS NULL FROM readings WHERE id < 0", "True");
            await TablePlaces.ExpectAsync(
                engine, wrong, $"SELECT COALESCE({half} FILTER (WHERE id > 2), -1) FROM readings GROUP BY site ORDER BY site",
                column switch { "id" => "-1 3.5", "big" => "-1 600", "price" => "-1 6", "ratio" => "-1 6.5", _ => "-1 9" });
        }

        TablePlaces.AssertNone(wrong);
    }

    [Theory]
    [InlineData("PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY CAST('2024-01-0' || CAST(id AS VARCHAR) AS DATE))", "PERCENTILE_CONT over DATE")]
    [InlineData("PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY site)", "Only NUMERIC types are supported")]
    [InlineData("PERCENTILE_CONT(1.5) WITHIN GROUP (ORDER BY id)", "must be a numeric literal between 0 and 1")]
    public async Task What_has_no_number_between_its_values_is_refused_by_name(string percentile, string said)
    {
        foreach (var place in new[] { "vectorised", "reference" })
        {
            await using var engine = await _places.EngineAsync(place, "readings", Readings, Table);
            var ct = TestContext.Current.CancellationToken;
            var refused = await Assert.ThrowsAnyAsync<ChalkException>(async () =>
            {
                var prepared = await engine.PrepareAsync($"SELECT {percentile} FROM readings", ct: ct);
                await using var run = await engine.ExecuteAsync(prepared, ct: ct);
                await foreach (var batch in run.Batches)
                {
                    batch.Dispose();
                }
            });
            Assert.Contains(said, refused.Message, StringComparison.Ordinal);
        }
    }
}
