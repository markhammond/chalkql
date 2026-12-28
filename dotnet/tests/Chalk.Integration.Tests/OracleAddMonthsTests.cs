using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>ADD_MONTHS</c> with <see cref="SqlLibrary.Oracle"/> named is Oracle's wherever its table is: the last
/// day of a month stays the last day, so 28 February 2026 and a month is 31 March, where
/// <c>+ INTERVAL '1' MONTH</c> is 28 March. ChalkQL once planned it as the interval.
/// <see cref="OracleServerTests"/> holds the same answers against an Oracle server.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OracleAddMonthsTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, Deals)
{
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 2, 28, 23, 59, 59, 999).AddTicks(9990), 1),
        Deal.Of(2, new DateTime(2024, 2, 28, 12, 0, 0), 1),
        Deal.Of(3, new DateTime(2024, 2, 29, 0, 0, 0), 12),
        Deal.Of(4, new DateTime(2026, 4, 30, 6, 30, 0), 1),
        Deal.Of(5, new DateTime(2026, 1, 31, 8, 0, 0), 1),
        Deal.Of(6, new DateTime(2026, 1, 30, 8, 0, 0), -11),
        Deal.Of(7, new DateTime(1969, 6, 30, 23, 59, 59, 500), -1),
        Deal.Of(8, new DateTime(1900, 2, 28, 1, 2, 3), 0),
        Deal.Of(9, new DateTime(2025, 11, 30, 4, 5, 6), 27),
        Deal.Of(10, new DateTime(2025, 9, 30, 4, 5, 6), null),
        new(11, null, null, null, 3),
    ];

    private static readonly PrepareOptions Oracle = new() { Libraries = [SqlLibrary.Oracle] };

    /// <summary>Oracle's rule, written from its manual: the last day of a month moves to the last day.</summary>
    private static DateTime? Moved(DateTime? from, int? months)
    {
        if (from is not { } at || months is not { } by)
        {
            return null;
        }

        var to = at.AddMonths(by);
        var last = at.Day == DateTime.DaysInMonth(at.Year, at.Month);
        return new DateTime(
            to.Year, to.Month, last ? DateTime.DaysInMonth(to.Year, to.Month) : to.Day, at.Hour, at.Minute, at.Second);
    }

    private static DateOnly? Moved(DateOnly? from, int? months) =>
        Moved(from?.ToDateTime(TimeOnly.MinValue), months) is { } to ? DateOnly.FromDateTime(to) : null;

    /// <summary>Of a timestamp it is a time to the second, as Oracle's DATE is, and a time zone's in UTC.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_last_day_stays_a_last_day(string place)
    {
        await using var engine = await EngineAsync(place);

        Assert.Equal(
            Deals.Select(d => $"{d.Id}|{Text(Moved(d.Day, d.Months))}|{Text(Moved(d.At, d.Months))}|{Text(Moved(d.Zoned?.UtcDateTime, d.Months))}"),
            await RowsAsync(engine, "SELECT id, ADD_MONTHS(day, months), ADD_MONTHS(at_time, months), ADD_MONTHS(zoned, months) FROM deals ORDER BY id"));
        foreach (var months in new[] { 0, -1, 12 })
        {
            Assert.Equal(
                Deals.Select(d => $"{d.Id}|{Text(Moved(d.Day, months))}|{Text(Moved(d.At, months))}"),
                await RowsAsync(engine, $"SELECT id, ADD_MONTHS(day, {months}), ADD_MONTHS(at_time, {months}) FROM deals ORDER BY id"));
        }
    }

    /// <summary>In every clause it can be written in.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task It_answers_the_same_in_every_clause(string place)
    {
        await using var engine = await EngineAsync(place);
        var march = new DateOnly(2026, 3, 31);
        var moved = Deals.ToDictionary(d => d.Id, d => Moved(d.Day, d.Months));

        foreach (var (sql, expected) in new (string, IEnumerable<string>)[]
        {
            ("SELECT id FROM deals WHERE ADD_MONTHS(day, months) = DATE '2026-03-31' ORDER BY id",
                Deals.Where(d => moved[d.Id] == march).Select(d => $"{d.Id}")),
            ("SELECT id FROM deals WHERE day = ADD_MONTHS(DATE '2026-03-31', -1) ORDER BY id",
                Deals.Where(d => d.Day == new DateOnly(2026, 2, 28)).Select(d => $"{d.Id}")),
            ("SELECT id FROM deals WHERE ADD_MONTHS(at_time, 1) > TIMESTAMP '2026-03-30 00:00:00' ORDER BY id",
                Deals.Where(d => Moved(d.At, 1) > new DateTime(2026, 3, 30)).Select(d => $"{d.Id}")),
            ("SELECT id FROM deals WHERE day IS NOT NULL AND months IS NOT NULL ORDER BY ADD_MONTHS(day, months) DESC, id",
                Deals.Where(d => moved[d.Id] is not null).OrderByDescending(d => moved[d.Id]).ThenBy(d => d.Id).Select(d => $"{d.Id}")),
            ("SELECT ADD_MONTHS(day, months) AS m, COUNT(*) FROM deals GROUP BY ADD_MONTHS(day, months) HAVING ADD_MONTHS(day, months) < DATE '2027-01-01' ORDER BY m",
                Deals.Where(d => moved[d.Id] < new DateOnly(2027, 1, 1)).GroupBy(d => moved[d.Id]).OrderBy(g => g.Key).Select(g => $"{Text(g.Key)}|{g.Count()}")),
            ("SELECT MAX(ADD_MONTHS(day, months)), MIN(ADD_MONTHS(day, months)) FROM deals",
                [$"{Text(moved.Max(m => m.Value))}|{Text(moved.Min(m => m.Value))}"]),
            ("SELECT a.id, b.id FROM deals a JOIN deals b ON ADD_MONTHS(a.day, a.months) = b.day ORDER BY a.id, b.id",
                from a in Deals from b in Deals where moved[a.Id] is { } to && to == b.Day select $"{a.Id}|{b.Id}"),
            ("SELECT id, CASE WHEN ADD_MONTHS(day, 1) > DATE '2026-03-30' THEN 'late' ELSE 'early' END FROM deals ORDER BY id",
                Deals.Select(d => $"{d.Id}|{(Moved(d.Day, 1) > new DateOnly(2026, 3, 30) ? "late" : "early")}")),
            ("SELECT id, ADD_MONTHS(ADD_MONTHS(day, 1), 1) FROM deals ORDER BY id",
                Deals.Select(d => $"{d.Id}|{Text(Moved(Moved(d.Day, 1), 1))}")),
            ("SELECT id, LAST_VALUE(ADD_MONTHS(day, 1)) OVER (ORDER BY id ROWS BETWEEN CURRENT ROW AND CURRENT ROW) FROM deals ORDER BY id",
                Deals.Select(d => $"{d.Id}|{Text(Moved(d.Day, 1))}")),
        })
        {
            Assert.Equal((sql, string.Join("  ", expected)), (sql, string.Join("  ", await RowsAsync(engine, sql))));
        }
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Its_count_may_be_a_parameter(string place)
    {
        await using var engine = await EngineAsync(place);
        const string Sql = "SELECT id FROM deals WHERE ADD_MONTHS(day, @x) > DATE '2026-03-28' ORDER BY id";
        foreach (var months in new[] { 1, 2, 0, 25 })
        {
            Assert.Equal(
                Deals.Where(d => Moved(d.Day, months) > new DateOnly(2026, 3, 28)).Select(d => $"{d.Id}"),
                await RowsAsync(engine, Sql, months));
        }

        Assert.Empty(await RowsAsync(engine, Sql, [null]));
    }

    /// <summary>What the planner works out is what the executors do. A fraction of a month is cut, as Oracle cuts it.</summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    public async Task A_constant_is_moved_as_a_column_is(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var deal in Deals.Where(d => d.At is not null))
        {
            var months = deal.Months?.ToString(CultureInfo.InvariantCulture) ?? "CAST(NULL AS INTEGER)";
            Assert.Equal(
                [$"{Text(Moved(deal.Day, deal.Months))}|{Text(Moved(deal.At, deal.Months))}"],
                await RowsAsync(engine, $"SELECT ADD_MONTHS(DATE '{deal.Day:yyyy-MM-dd}', {months}), ADD_MONTHS(TIMESTAMP '{deal.At:yyyy-MM-dd HH:mm:ss.ffffff}', {months})"));
        }

        Assert.Equal(
            ["2026-02-15|2025-12-15"],
            await RowsAsync(engine, "SELECT ADD_MONTHS(DATE '2026-01-15', 1.9), ADD_MONTHS(DATE '2026-01-15', -1.9)"));
    }

    /// <summary>No date and no count give no date, also where the filter tells the planner that there is none.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_null_stays_null_where_a_filter_says_so(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (isNull, row) in new[] { ("day", 11), ("months", 10) })
        {
            const string Value = "CASE WHEN COALESCE(ADD_MONTHS(day, months), DATE '2026-01-01' + id * INTERVAL '1' DAY) < DATE '1980-01-01' THEN 'moved' ELSE 'other' END";
            foreach (var sql in new[]
            {
                $"SELECT id, {Value}, ADD_MONTHS(day, months) FROM deals WHERE {isNull} IS NULL",
                $"SELECT id, v, s FROM (SELECT DISTINCT id, {isNull}, {Value} AS v, ADD_MONTHS(day, months) AS s FROM deals) d WHERE {isNull} IS NULL",
            })
            {
                Assert.Equal((sql, $"{row}|other|null"), (sql, string.Join("  ", await RowsAsync(engine, sql))));
            }
        }
    }

    /// <summary>
    /// The last day there is, which often stands for "no end", and the first year. Nothing on the way to an
    /// answer is a date outside them.
    /// </summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    public async Task The_ends_of_the_calendar_are_moved(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (from, months, to) in new[]
        {
            ("9999-12-31", -1, "9999-11-30"), ("9999-12-31", 0, "9999-12-31"), ("9999-12-15", 0, "9999-12-15"),
            ("9999-11-30", 1, "9999-12-31"), ("0001-02-28", -1, "0001-01-31"), ("0001-01-31", 1, "0001-02-28"),
        })
        {
            Assert.Equal(
                [$"{to}|{to} 23:59:59.000000|{to}|{to} 23:59:59.000000"],
                await RowsAsync(
                    engine,
                    $"SELECT ADD_MONTHS(DATE '{from}', {months}), ADD_MONTHS(TIMESTAMP '{from} 23:59:59', {months}), ADD_MONTHS(day, months), ADD_MONTHS(at_time, months) "
                    + $"FROM (SELECT DATE '{from}' AS day, TIMESTAMP '{from} 23:59:59' AS at_time, CAST(id - 1 + {months} AS INTEGER) AS months FROM deals WHERE id = 1) AS v"));
        }
    }

    /// <summary>
    /// A database whose source declares <c>EXTRACT</c> is sent the sums it stands for, and answers them the
    /// same.
    /// </summary>
    [Theory]
    [InlineData("postgresql")]
    [InlineData("duckdb")]
    public async Task A_database_works_it_out_the_same(string place)
    {
        var profile = place == "duckdb" ? DialectProfiles.DuckDb : DialectProfiles.PostgreSql;
        var preset = AdoCapabilities.For(profile);
        var capabilities = new Chalk.Catalog.SourceCapabilities
        {
            QueryLanguage = preset.QueryLanguage,
            PushablePredicates = preset.PushablePredicates,
            PushableFunctions = [.. preset.PushableFunctions, FunctionId.Extract],
            SupportsProject = true,
            SupportsParameters = true,
        };
        ISourceRuntime source = place == "duckdb"
            ? DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync()).Capabilities(capabilities).DiscoverTables().Build()
            : new AdoSourceBuilder("db", NpgsqlFactory.Instance, await PostgresDatabaseAsync())
                .Dialect(profile).Capabilities(capabilities).DiscoverTables("public").Build();
        await using var engine = await EngineAsync(place, source);

        foreach (var (moved, of) in new (string, Func<Deal, DateTime?>)[]
        {
            ("ADD_MONTHS(day, months)", d => Moved(d.Day, d.Months)?.ToDateTime(TimeOnly.MinValue)),
            ("ADD_MONTHS(at_time, months)", d => Moved(d.At, d.Months)),
            ("ADD_MONTHS(zoned, months)", d => Moved(d.Zoned?.UtcDateTime, d.Months)),
        })
        {
            foreach (var bound in new[] { new DateTime(2026, 3, 29), new DateTime(2024, 3, 29), new DateTime(1969, 5, 31) })
            {
                var sql = $"SELECT id FROM deals WHERE {moved} >= TIMESTAMP '{bound:yyyy-MM-dd HH:mm:ss}' ORDER BY id";
                var prepared = await engine.PrepareAsync(sql, Oracle, TestContext.Current.CancellationToken);
                var sent = Assert.Single(PlanWalker.Rels(prepared.Plan), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;

                Assert.Contains("CASE WHEN EXTRACT(DAY FROM", sent.ReplaceLineEndings(" "), StringComparison.Ordinal);
                Assert.Equal(Deals.Where(d => of(d) >= bound).Select(d => $"{d.Id}"), await RowsAsync(engine, sql));
            }
        }
    }

    /// <summary>
    /// Spark's keeps the day of the month, as its manual says since 3.0. With no library named there is no
    /// such function, and a host may declare its own.
    /// </summary>
    [Fact]
    public async Task Each_library_has_its_own()
    {
        await using var engine = await EngineAsync("vectorised");
        const string Sql = "SELECT ADD_MONTHS(day, 1) FROM deals WHERE id = 1";
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(["2026-03-31"], await RowsAsync(engine, Sql));
        Assert.Equal(["2026-03-28"], await RowsAsync(engine, await engine.PrepareAsync(Sql, new PrepareOptions { Libraries = [SqlLibrary.Spark] }, ct), []));
        var refusal = await Assert.ThrowsAnyAsync<Exception>(async () => await engine.PrepareAsync(Sql, ct: ct));
        Assert.Contains("ADD_MONTHS", refusal.Message, StringComparison.Ordinal);

        var own = new PocoSourceBuilder("db")
            .AddTable("days", new[] { new { placed_on = new DateOnly(2026, 2, 28) } })
            .AddFunction("add_months", f => f.Scalar<DateOnly, int, DateOnly>("from_date", "n").Strict().Sql("from_date + n * INTERVAL '2' MONTH"))
            .Build();
        await using var declaring = await EngineAsync("vectorised", own);
        Assert.Equal(
            ["2026-04-28"],
            await RowsAsync(declaring, await declaring.PrepareAsync("SELECT ADD_MONTHS(placed_on, 1) FROM days", ct: ct), []));
    }

    private static new async Task<List<string>> RowsAsync(ChalkEngine engine, string sql, params object?[] values) =>
        await RowsAsync(engine, await engine.PrepareAsync(sql, Oracle, TestContext.Current.CancellationToken), values);
}
