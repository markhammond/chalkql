using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Oracle;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace Chalk.Integration.Tests;

/// <summary>
/// A statement in SQL Server's SQL answers as SQL Server does where ChalkQL's own SQL answers otherwise: a
/// <c>[</c> in a <c>LIKE</c> pattern begins a set of characters, a number loses its fraction on its way to
/// a whole one, NULL is the lowest value of an order, and <c>CONVERT</c>'s style says how a date is
/// written. One table in every place a table can be, for either executor and in four databases, so an
/// answer that turned on who worked it out would be seen; and the same statements in ChalkQL's own SQL,
/// which these rules leave as they were.
/// </summary>
/// <remarks>What is expected is worked out here from the rows, by SQL Server's rules, and not by ChalkQL.</remarks>
[Collection(SidecarCollection.Name)]
public sealed class SqlServerAnswersTests(SharedSidecar sidecar, SharedPostgres postgres, SharedOracle oracle) : IAsyncDisposable
{
    private sealed record Lot(int Id, string? Sku, decimal? Price, double? Ratio, DateOnly? Day, DateTime? At);

    private static readonly Lot[] Lots =
    [
        new(1, "JPY", 2.70m, 2.7, new(2026, 12, 2), new(2026, 12, 2, 10, 11, 12, 120)),
        new(2, "GBP", -2.70m, -2.7, new(2026, 1, 31), new(2026, 1, 31, 23, 59, 59)),
        new(3, "JXY", 0.50m, 0.5, new(2024, 2, 29), new(2024, 2, 29, 0, 0, 0)),
        new(4, "J[Y", -0.50m, -0.5, new(1999, 12, 31), new(1999, 12, 31, 1, 2, 3)),
        new(5, "[JG]x", 1.50m, 1.5, new(2026, 12, 2), new(2026, 12, 2, 10, 11, 12, 999)),
        new(6, "100%", 2.50m, 2.5, null, null),
        new(7, "1000", null, null, new(2026, 7, 4), new(2026, 7, 4, 12, 0, 0)),
        new(8, null, 1.99m, 1.99, new(2026, 12, 3), null),
        new(9, "jpy", null, 0.99, null, new(2026, 12, 2, 10, 11, 12, 120)),
        new(10, "A_B", 3.00m, 3.0, new(2026, 12, 2), new(2025, 5, 6, 7, 8, 9)),
        new(11, "AxB", 1234567.89m, 1234567.89, new(2026, 12, 1), new(2025, 5, 6, 7, 8, 9)),
        new(12, "J]Y", -1.99m, -1.99, new(2026, 12, 2), new(2026, 12, 2, 0, 0, 0)),
        new(13, "a!b", 0.00m, 0.0, new(2026, 11, 2), new(2026, 11, 2, 0, 0, 0)),
        new(14, "J-Y", 2.49m, null, new(2026, 12, 2), new(2026, 12, 2, 0, 0, 0)),
    ];

    public static TheoryData<string> Places =>
        ["vectorised", "indexed", "reference", "sqlite", "duckdb", "duckdb-arrow", "postgresql", "oracle"];

    /// <summary>As the SQL Server endpoint asks for a statement to be read.</summary>
    private static readonly PrepareOptions SqlServer = new()
    {
        Dialect = StatementDialect.SqlServer,
        Conformance = SqlConformance.SqlServer2008,
        Libraries = [SqlLibrary.Mssql],
    };

    private readonly List<string> _files = [];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_bracket_begins_a_set_of_characters(string place)
    {
        await using var engine = await EngineAsync(place);

        foreach (var pattern in new[]
                 {
                     "[JG]%", "[A-H]%", "J[^A]Y", "J[^XP]Y", "%[%]%", "100[%]", "%[_]%", "[[]%", "%[[]%", "[-J]%", "J[-P]Y",
                     "%[^Y]", "[^J]%", "[JG][PB][YP]", "a!b", "J[XP]%", "[a-z]%",
                 })
        {
            var matches = Matching(pattern);
            var expected = Lots.Where(l => l.Sku is not null && matches(l.Sku)).Select(l => l.Id);
            var others = Lots.Where(l => l.Sku is not null && !matches(l.Sku)).Select(l => l.Id);

            await SameAsync(engine, place, $"SELECT id FROM lots WHERE sku LIKE '{pattern}' ORDER BY id", expected);
            await SameAsync(engine, place, $"SELECT id FROM lots WHERE sku NOT LIKE '{pattern}' ORDER BY id", others);
        }

        await SameAsync(engine, place, @"SELECT id FROM lots WHERE sku LIKE 'J\[%' ESCAPE '\' ORDER BY id", [4]);
        await SameAsync(engine, place, "SELECT id FROM lots WHERE sku ILIKE '[JG]P%' ORDER BY id", [1, 9]);
        await SameAsync(engine, place, "SELECT id FROM lots WHERE sku NOT ILIKE '[^JG]%' ORDER BY id", [1, 2, 3, 4, 9, 12, 14]);
        await SameAsync(engine, place, "SELECT id FROM lots WHERE sku + 'x' LIKE '[1]%[%0]x' ORDER BY id", [6, 7]);
    }

    /// <summary>
    /// What a parameter holds is known when it is bound, and a set is then too late to read: it is refused,
    /// whole or in part of a pattern, and before anything is asked of a database.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_bound_value_with_a_bracket_is_refused_as_a_pattern(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var sql in new[]
                 {
                     "SELECT id FROM lots WHERE sku LIKE @p ORDER BY id",
                     "SELECT id FROM lots WHERE sku LIKE '' + @p ORDER BY id",
                     "SELECT id FROM lots WHERE NOT (sku NOT LIKE @p ESCAPE '!') ORDER BY id",
                     "SELECT id FROM lots WHERE UPPER(sku) LIKE UPPER(CONCAT(@p, '')) ORDER BY id",
                 })
        {
            var found = await RowsAsync(engine, sql, new { p = "J%" });
            Assert.True(found.SequenceEqual(sql.Contains("UPPER") ? ["1", "3", "4", "9", "12", "14"] : ["1", "3", "4", "12", "14"]), $"{place}: {sql}: {string.Join(' ', found)}");
            Assert.Empty(await RowsAsync(engine, sql, new { p = (string?)null }));

            var refused = await Assert.ThrowsAsync<ParameterBindingException>(() => RowsAsync(engine, sql, new { p = "[JG]%" }));
            Assert.Contains("begins a set of characters", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[JG]", refused.Message, StringComparison.Ordinal);
        }

        // Anywhere but in a pattern a bracket is a character.
        Assert.Equal(["5"], await RowsAsync(engine, "SELECT id FROM lots WHERE sku = @p ORDER BY id", new { p = "[JG]x" }));
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_number_loses_its_fraction_on_its_way_to_a_whole_one(string place)
    {
        await using var engine = await EngineAsync(place);
        static string Whole(decimal? value) => value is { } v ? Text((long)decimal.Truncate(v)) : "null";
        static string WholeOf(double? value) => value is { } v ? Text((long)Math.Truncate(v)) : "null";

        foreach (var (column, of) in new (string, Func<Lot, string>)[] { ("price", l => Whole(l.Price)), ("ratio", l => WholeOf(l.Ratio)) })
        {
            await SameAsync(engine, place, $"SELECT id, CAST({column} AS int) AS v FROM lots ORDER BY id", Lots.Select(l => $"{l.Id}|{of(l)}"));
            await SameAsync(engine, place, $"SELECT id, CONVERT(bigint, {column}) AS v FROM lots ORDER BY id", Lots.Select(l => $"{l.Id}|{of(l)}"));
            await SameAsync(engine, place, $"SELECT id, {{fn CONVERT({column}, SQL_INTEGER)}} AS v FROM lots ORDER BY id", Lots.Select(l => $"{l.Id}|{of(l)}"));
            await SameAsync(engine, place, $"SELECT id FROM lots WHERE CAST({column} AS int) = 2 ORDER BY id", Lots.Where(l => of(l) == "2").Select(l => l.Id));
            await SameAsync(engine, place, $"SELECT id FROM lots WHERE CAST({column} AS int) = -2 ORDER BY id", Lots.Where(l => of(l) == "-2").Select(l => l.Id));
            await SameAsync(engine, place, $"SELECT id FROM lots WHERE CAST({column} AS int) > 1 ORDER BY id", Lots.Where(l => of(l) is not ("null" or "0" or "1") && of(l)[0] != '-').Select(l => l.Id));
            await SameAsync(
                engine, place, $"SELECT CAST({column} AS int) AS v, COUNT(*) AS n FROM lots WHERE {column} IS NOT NULL GROUP BY CAST({column} AS int) ORDER BY v",
                Lots.Select(of).Where(v => v != "null").GroupBy(v => long.Parse(v, CultureInfo.InvariantCulture)).OrderBy(g => g.Key).Select(g => $"{g.Key}|{g.Count()}"));
        }

        // Written out or bound, and any other number is rounded as before.
        await SameAsync(engine, place, "SELECT CAST(2.7 AS int) AS a, CAST(-2.7 AS int) AS b, CONVERT(int, 2.7) AS c, CAST(2.7E0 AS int) AS d FROM lots WHERE id = 1", ["2|-2|2|2"]);
        await SameAsync(engine, place, "SELECT CAST(price AS decimal(9, 1)) AS v FROM lots WHERE id = 8", ["2.0"]);
        await SameAsync(engine, place, "SELECT CAST(id AS int) AS v FROM lots WHERE id = 8", ["8"]);
    }

    /// <summary>
    /// A parameter made a whole number is converted from the type it was sent as. Anywhere else the statement
    /// gives it its type, and a fraction where that is a whole number is refused and never cut.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_parameter_is_made_whole_from_the_type_it_was_sent_as(string place)
    {
        await using var engine = await EngineAsync(place);
        var values = new (ChalkType Sent, object Value, int Whole)[]
        {
            (ChalkType.Decimal(38, 1, nullable: true), 2.7m, 2),
            (ChalkType.Decimal(38, 1, nullable: true), -2.7m, -2),
            (ChalkType.Decimal(38, 0, nullable: true), 7m, 7),
            (ChalkType.Decimal(38, 7, nullable: true), 2.9999999m, 2),
            (ChalkType.Float64(nullable: true), 2.7, 2),
            (ChalkType.Float64(nullable: true), -0.99, 0),
            (ChalkType.Float32(nullable: true), 6.5f, 6),
            (ChalkType.String(nullable: true), "6", 6),
        };
        foreach (var (sent, value, whole) in values)
        {
            var one = SqlServer with { ParameterTypes = [sent] };
            Assert.Equal([Text((long)whole)], await RowsAsync(engine, "SELECT CAST(@v AS int) AS v FROM lots WHERE id = 1", new { v = value }, one));
            Assert.Equal([Text((long)whole)], await RowsAsync(engine, "SELECT CONVERT(bigint, @v) AS v FROM lots WHERE id = 1", new { v = value }, one));
            Assert.Equal([Text((long)whole)], await RowsAsync(engine, "SELECT {fn CONVERT(@v, SQL_INTEGER)} AS v FROM lots WHERE id = 1", new { v = value }, one));
            Assert.Equal(Lots.Where(l => l.Id == whole).Select(l => Text((long)l.Id)), await RowsAsync(engine, "SELECT id FROM lots WHERE id = CAST(@v AS int)", new { v = value }, one));
            Assert.Equal(
                Lots.Where(l => l.Id > whole && l.Id < whole + 3).Select(l => Text((long)l.Id)),
                await RowsAsync(engine, "SELECT id FROM lots WHERE id > CAST(@v AS int) AND id < CAST(@v AS int) + 3 ORDER BY id", new { v = value }, one));
            Assert.Equal(["null"], await RowsAsync(engine, "SELECT CAST(@v AS int) AS v FROM lots WHERE id = 1", new { v = (object?)null }, one));
        }

        var fraction = SqlServer with { ParameterTypes = [ChalkType.Decimal(38, 1, nullable: true)] };
        foreach (var sql in new[] { "SELECT id FROM lots WHERE id = @v", "SELECT id FROM lots WHERE id = @v AND id = CAST(@v AS int)", "SELECT id FROM lots WHERE id = CAST(@v AS int) AND id = @v" })
        {
            var refused = await Assert.ThrowsAsync<ParameterBindingException>(() => RowsAsync(engine, sql, new { v = 2.7m }, fraction));
            Assert.Contains("an integer type holds no fraction", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal(["2"], await RowsAsync(engine, "SELECT id FROM lots WHERE id = CAST(@v AS int) AND price < @v", new { v = 2.7m }, fraction));
    }

    /// <summary>SQL Server's own functions, over columns, so that a database under ChalkQL has its part in each answer.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_function_of_sql_servers_answers_as_there(string place)
    {
        await using var engine = await EngineAsync(place);
        IEnumerable<int> Where(Func<Lot, bool> is_) => Lots.Where(is_).Select(l => l.Id);
        IEnumerable<string> Each(Func<Lot, object?> value) => Lots.Select(l => $"{l.Id}|{Text(value(l))}");
        static object? Place(string find, string? text, int from = 1) =>
            text is null ? null : from > text.Length ? 0 : text.IndexOf(find, from - 1, StringComparison.Ordinal) + 1;

        await SameAsync(engine, place, "SELECT id FROM lots WHERE ISNULL(price, 0) = 0 ORDER BY id", Where(l => (l.Price ?? 0) == 0));
        await SameAsync(engine, place, "SELECT id, ISNULL(sku, 'none') AS v FROM lots ORDER BY id", Each(l => l.Sku ?? "none"));
        await SameAsync(engine, place, "SELECT id, ISNULL(CAST(price AS int), 2.7) AS v FROM lots ORDER BY id", Each(l => l.Price is { } p ? (long)decimal.Truncate(p) : 2L));
        await SameAsync(engine, place, "SELECT id, IIF(price > 1, 'more', 'not') AS v FROM lots ORDER BY id", Each(l => l.Price > 1 ? "more" : "not"));
        await SameAsync(engine, place, "SELECT id FROM lots WHERE id != 3 AND id < 6 ORDER BY id", Where(l => l.Id != 3 && l.Id < 6));

        await SameAsync(engine, place, "SELECT id, CHARINDEX('Y', sku) AS v FROM lots ORDER BY id", Each(l => Place("Y", l.Sku)));
        await SameAsync(engine, place, "SELECT id, CHARINDEX('0', sku, 3) AS v FROM lots ORDER BY id", Each(l => Place("0", l.Sku, 3)));
        await SameAsync(engine, place, "SELECT id, CHARINDEX('Y', sku, -1) AS v FROM lots ORDER BY id", Each(l => Place("Y", l.Sku)));
        await SameAsync(engine, place, "SELECT id, CHARINDEX('', sku) AS v FROM lots ORDER BY id", Each(l => l.Sku is null ? null : 0));
        await SameAsync(engine, place, "SELECT id, CHARINDEX(sku, 'x100%JPY') AS v FROM lots ORDER BY id", Each(l => l.Sku is null ? null : Place(l.Sku, "x100%JPY")));
        await SameAsync(engine, place, "SELECT id FROM lots WHERE CHARINDEX('0', sku) > 0 ORDER BY id", Where(l => l.Sku?.Contains('0') == true));

        await SameAsync(engine, place, "SELECT id, DATEDIFF(day, day, '2026-12-03') AS v FROM lots ORDER BY id", Each(l => new DateOnly(2026, 12, 3).DayNumber - l.Day?.DayNumber));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(month, day, '2026-12-31') AS v FROM lots ORDER BY id", Each(l => ((2026 - l.Day?.Year) * 12) + 12 - l.Day?.Month));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(year, '2025-01-01', day) AS v FROM lots ORDER BY id", Each(l => l.Day?.Year - 2025));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(quarter, day, '2026-12-31') AS v FROM lots ORDER BY id", Each(l => ((2026 - l.Day?.Year) * 4) + 3 - ((l.Day?.Month - 1) / 3)));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(day, at_time, '2026-12-03') AS v FROM lots ORDER BY id", Each(l => l.At is { } at ? new DateOnly(2026, 12, 3).DayNumber - DateOnly.FromDateTime(at).DayNumber : null));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(hour, at_time, '2026-12-03') AS v FROM lots ORDER BY id", Each(l => l.At is { } at ? Begun(new DateTime(2026, 12, 3), TimeSpan.TicksPerHour) - Begun(at, TimeSpan.TicksPerHour) : null));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(minute, at_time, '2026-12-02 10:12:00') AS v FROM lots ORDER BY id", Each(l => l.At is { } at ? Begun(new DateTime(2026, 12, 2, 10, 12, 0), TimeSpan.TicksPerMinute) - Begun(at, TimeSpan.TicksPerMinute) : null));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(second, at_time, '2026-12-02 10:11:13') AS v FROM lots ORDER BY id", Each(l => l.At is { } at ? Begun(new DateTime(2026, 12, 2, 10, 11, 13), TimeSpan.TicksPerSecond) - Begun(at, TimeSpan.TicksPerSecond) : null));
        await SameAsync(engine, place, "SELECT id FROM lots WHERE DATEDIFF(day, day, '2026-12-03') < 2 ORDER BY id", Where(l => l.Day >= new DateOnly(2026, 12, 2)));
        await SameAsync(engine, place, "SELECT id, DATEDIFF(day, day, @to) AS v FROM lots ORDER BY id", Each(l => new DateOnly(2026, 12, 3).DayNumber - l.Day?.DayNumber), values: new { to = new DateTime(2026, 12, 3, 23, 0, 0) });

        await SameAsync(engine, place, "SELECT id, DAY(day) AS d, MONTH(day) AS m, YEAR(day) AS y FROM lots ORDER BY id", Lots.Select(l => $"{l.Id}|{Text(l.Day?.Day)}|{Text(l.Day?.Month)}|{Text(l.Day?.Year)}"));
        await SameAsync(engine, place, "SELECT id FROM lots WHERE DAY(day) = 31 ORDER BY id", Where(l => l.Day?.Day == 31));
        await SameAsync(engine, place, "SELECT id, DATEFROMPARTS(YEAR(day), MONTH(day), 1) AS v FROM lots ORDER BY id", Each(l => l.Day is { } d ? new DateOnly(d.Year, d.Month, 1) : null));

        await SameAsync(engine, place, "SELECT id, TRY_CONVERT(int, sku) AS v FROM lots ORDER BY id", Each(l => l.Sku is "1000" ? 1000 : null));
        await SameAsync(engine, place, "SELECT id, TRY_CONVERT(int, price) AS v FROM lots ORDER BY id", Each(l => l.Price is { } p ? (long)decimal.Truncate(p) : null));

        await SameAsync(engine, place, "SELECT STRING_AGG(sku, ',') WITHIN GROUP (ORDER BY id DESC) AS v FROM lots", [string.Join(',', Lots.Reverse().Select(l => l.Sku).OfType<string>())]);
        await SameAsync(engine, place, "SELECT STRING_AGG(CAST(id AS varchar(10)), ',') WITHIN GROUP (ORDER BY price) AS v FROM lots WHERE id < 9", [string.Join(',', Lots.Where(l => l.Id < 9).OrderBy(l => l.Price).Select(l => l.Id))]);
        await SameAsync(engine, place, "SELECT STRING_AGG(CAST(id AS varchar(10)), ',') WITHIN GROUP (ORDER BY price DESC) AS v FROM lots WHERE id < 9", [string.Join(',', Lots.Where(l => l.Id < 9).OrderByDescending(l => l.Price).Select(l => l.Id))]);
        await SameAsync(engine, place, "SELECT id FROM lots WHERE day > GETDATE() AND id < 0", Array.Empty<int>());
    }

    private static long Begun(DateTime at, long unit) => at.Ticks / unit;

    /// <summary>The number of rows in <c>TOP</c>, from a parameter that comes before the others in the text and is asked for after them.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task Top_takes_its_number_from_a_parameter(string place)
    {
        await using var engine = await EngineAsync(place);
        await SameAsync(
            engine, place, "SELECT TOP (@n) id FROM lots WHERE id > @from AND sku <> @not ORDER BY id",
            Lots.Where(l => l.Id > 2 && l.Sku is not null and not "J[Y").Take(4).Select(l => l.Id), values: new { n = 4, from = 2, not = "J[Y" });
        await SameAsync(
            engine, place, "SELECT id FROM lots WHERE sku LIKE @like AND id IN (SELECT TOP (@n) id FROM lots WHERE price > @price ORDER BY id) ORDER BY id",
            [1, 5, 6], values: new { like = "%", n = 4, price = 1m });
        await SameAsync(engine, place, "SELECT TOP (2) id FROM lots ORDER BY id DESC", [14, 13]);
        await SameAsync(engine, place, "SELECT TOP (@n) id FROM lots", Array.Empty<int>(), values: new { n = 0 });
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task Null_is_the_lowest_value_of_an_order(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (column, key) in new (string, Func<Lot, IComparable?>)[]
                 {
                     ("price", l => l.Price), ("ratio", l => l.Ratio), ("day", l => l.Day), ("at_time", l => l.At),
                     ("sku", l => l.Sku is null ? null : new Ordinal(l.Sku)),
                 })
        {
            // LINQ has null before every value, as SQL Server does.
            var up = Lots.OrderBy(key).ThenBy(l => l.Id).Select(l => l.Id).ToList();
            var down = Lots.OrderByDescending(key).ThenBy(l => l.Id).Select(l => l.Id).ToList();

            await SameAsync(engine, place, $"SELECT id FROM lots ORDER BY {column}, id", up);
            await SameAsync(engine, place, $"SELECT id FROM lots ORDER BY {column} DESC, id", down);
            await SameAsync(engine, place, $"SELECT TOP 3 id FROM lots ORDER BY {column}, id", up.Take(3));
            await SameAsync(engine, place, $"SELECT TOP 13 id FROM lots ORDER BY {column} DESC, id", down.Take(13));
            await SameAsync(engine, place, $"SELECT id, {column} AS v FROM lots ORDER BY 2, 1", up, first: true);
            await SameAsync(
                engine, place, $"SELECT id, ROW_NUMBER() OVER (ORDER BY {column} DESC, id) AS n FROM lots ORDER BY n",
                down.Select((id, i) => $"{id}|{i + 1}"));
            await SameAsync(engine, place, $"SELECT id FROM (SELECT TOP 5 id, {column} FROM lots ORDER BY {column}, id) AS t ORDER BY id", up.Take(5).Order());
        }

        await SameAsync(engine, place, "SELECT id FROM lots ORDER BY id DESC", Lots.Select(l => l.Id).Reverse());
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_style_says_how_a_date_is_written(string place)
    {
        await using var engine = await EngineAsync(place);

        // Every digit the column has, as SQL Server writes them and up to its seven: a DateTime in process
        // has seven, and each database's column was made with six.
        var fraction = place is "vectorised" or "indexed" or "reference" ? "fffffff" : "ffffff";
        foreach (var (style, format) in new[]
                 {
                     (23, "yyyy-MM-dd"), (101, "MM/dd/yyyy"), (102, "yyyy.MM.dd"), (103, "dd/MM/yyyy"), (104, "dd.MM.yyyy"),
                     (105, "dd-MM-yyyy"), (110, "MM-dd-yyyy"), (111, "yyyy/MM/dd"), (112, "yyyyMMdd"),
                 })
        {
            await SameAsync(
                engine, place, $"SELECT id, CONVERT(varchar(10), day, {style}) AS d, CONVERT(char({format.Length}), at_time, {style}) AS t FROM lots ORDER BY id",
                Lots.Select(l => $"{l.Id}|{Written(l.Day, format)}|{Written(l.At, format)}"));
            await SameAsync(
                engine, place, $"SELECT id FROM lots WHERE CONVERT(varchar(10), day, {style}) = '{Written(Lots[0].Day, format)}' ORDER BY id",
                Lots.Where(l => l.Day == Lots[0].Day).Select(l => l.Id));
            await SameAsync(
                engine, place, $"SELECT CONVERT(date, '{Written(Lots[2].Day, format)}', {style}) AS d FROM lots WHERE id = 1", ["2024-02-29"]);
        }

        foreach (var (style, length, format) in new[]
                 {
                     (120, 19, "yyyy-MM-dd HH:mm:ss"), (20, 30, "yyyy-MM-dd HH:mm:ss"), (120, 7, "yyyy-MM"), (120, 10, "yyyy-MM-dd"),
                     (121, 30, "yyyy-MM-dd HH:mm:ss." + fraction), (121, 23, "yyyy-MM-dd HH:mm:ss.fff"), (108, 8, "HH:mm:ss"), (108, 5, "HH:mm"),
                 })
        {
            await SameAsync(
                engine, place, $"SELECT id, CONVERT(varchar({length}), at_time, {style}) AS t FROM lots ORDER BY id",
                Lots.Select(l => $"{l.Id}|{Written(l.At, format)}"));
        }

        await SameAsync(
            engine, place, "SELECT id, CONVERT(varchar(30), at_time, 126) AS t FROM lots ORDER BY id",
            Lots.Select(l => $"{l.Id}|{Written(l.At, l.At?.Millisecond == 0 ? "yyyy-MM-dd'T'HH:mm:ss" : "yyyy-MM-dd'T'HH:mm:ss." + fraction)}"));
        await SameAsync(engine, place, "SELECT CONVERT(varchar(30), day, 126) AS a, CONVERT(varchar(30), day, 120) AS b FROM lots WHERE id = 1", ["2026-12-02|2026-12-02"]);

        // Digits in another order than the style's are no date, and are not taken for one.
        await Assert.ThrowsAnyAsync<Exception>(() => RowsAsync(engine, "SELECT CONVERT(date, '31/12/2026', 101) AS d FROM lots WHERE id = 1"));
        await Assert.ThrowsAnyAsync<Exception>(() => RowsAsync(engine, "SELECT CONVERT(date, '12/31/2026 or so', 101) AS d FROM lots WHERE id = 1"));
        await Assert.ThrowsAnyAsync<Exception>(() => RowsAsync(engine, "SELECT CONVERT(date, '1/2/2026', 101) AS d FROM lots WHERE id = 1"));
    }

    /// <summary>
    /// What a database is sent is what makes the answers above its own and not ChalkQL's: the patterns a set
    /// stands for, the number cut before it is made whole, and where NULL goes.
    /// </summary>
    [Theory]
    [InlineData("postgresql")]
    [InlineData("duckdb")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    public async Task A_database_is_sent_the_same_question(string place)
    {
        await using var engine = await EngineAsync(place);

        var set = await SentAsync(engine, "SELECT id FROM lots WHERE sku LIKE '[JG]%'");
        var cut = await SentAsync(engine, "SELECT id FROM lots WHERE CAST(price AS int) = 2");
        var order = await SentAsync(engine, "SELECT TOP 3 id FROM lots ORDER BY price DESC, id");
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join("\n", set, cut, order));

        Assert.Matches("(?i)DESC( NULLS LAST|,|\\s*\\n)", order);
        if (place == "sqlite")
        {
            // SQLite's LIKE ignores case and its cast has no cut to be measured by, so ChalkQL asks it for the
            // rows and answers both itself.
            Assert.DoesNotContain("LIKE", set, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CAST", cut, StringComparison.OrdinalIgnoreCase);
            return;
        }

        Assert.Contains("LIKE 'G%'", set, StringComparison.Ordinal);
        Assert.Contains("LIKE 'J%'", set, StringComparison.Ordinal);
        Assert.Contains("CAST(TRUNC(", cut, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A statement that reaches ChalkQL any other way is in ChalkQL's SQL, and answers as it always has.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task ChalkQLs_own_sql_answers_as_it_did(string place)
    {
        await using var engine = await EngineAsync(place);
        Task Own(string sql, IEnumerable<object> expected, object? values = null) =>
            SameAsync(engine, place, sql, expected, options: new PrepareOptions(), values: values);

        await Own("SELECT id FROM lots WHERE sku LIKE '[JG]%' ORDER BY id", [5]);
        await Own("SELECT id FROM lots WHERE sku LIKE @p ORDER BY id", [5], new { p = "[JG]%" });
        await Own("SELECT id, CAST(price AS INTEGER) AS v FROM lots WHERE id IN (1, 2, 8) ORDER BY id", ["1|3", "2|-3", "8|2"]);
        await Own("SELECT id FROM lots ORDER BY price, id LIMIT 1", [2]);
        await Own("SELECT id FROM lots ORDER BY price DESC, id LIMIT 2", [7, 9]);
    }

    /// <summary>
    /// A policy's rule and a function's body are the host's own text, in ChalkQL's SQL, whatever the statement
    /// that meets them is written in: a caller of either kind is given the same rows.
    /// </summary>
    [Fact]
    public async Task What_a_host_wrote_keeps_its_meaning()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("lots", Lots.Select(l => new Row(l.Id, l.Sku, l.Price, l.Ratio, l.Day, l.At)).ToArray())
            .AddFunction("nearest", f => f.Scalar<double?, int?>("x").Sql("CAST(x AS INTEGER)"))
            .AddFunction("bracketed", f => f.Scalar<string?, bool?>("s").Sql("s LIKE '[%'"))
            .AddFunction("alike", f => f.Scalar<string?, string?, bool?>("s", "p").Sql("s LIKE p"))
            .AddFunction("cheapest", f => f.TableFunction().Column<int>("id").Sql("SELECT id FROM lots ORDER BY price, id LIMIT 1"))
            .Build();
        var rules = new PocoSourceBuilder("db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(
                "ruled",
                Lots.Select(l => new Row(l.Id, l.Sku, l.Price, l.Ratio, l.Day, l.At)).ToArray(),
                t => t.Entitlement(new TableEntitlementDescriptor { RowPredicate = "sku LIKE '[JG]%' OR CAST(price AS INTEGER) = 3" }))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "sql-server-hosts-own", Sources = [source], Planner = sidecar.CreatePlanner() },
            TestContext.Current.CancellationToken);
        await using var ruled = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "sql-server-hosts-rules", Sources = [rules], Planner = sidecar.CreatePlanner() },
            TestContext.Current.CancellationToken);

        foreach (var options in new[] { SqlServer, new PrepareOptions() })
        {
            Task Same(string sql, IEnumerable<object> expected, object? values = null) =>
                SameAsync(engine, options.Dialect.ToString(), sql, expected, options: options, values: values);

            await Same("SELECT nearest(ratio) AS v FROM lots WHERE id = 1", [3]);
            await Same("SELECT id FROM lots WHERE bracketed(sku) ORDER BY id", [5]);
            await Same("SELECT id FROM lots WHERE alike(sku, '[JG]%') ORDER BY id", [5]);
            await Same("SELECT id FROM lots WHERE alike(sku, @p) ORDER BY id", [5], new { p = "[JG]%" });
            await Same("SELECT id FROM TABLE(cheapest()) AS c", [2]);

            var prepared = await ruled.WithEntitlements().PrepareAsync(
                "SELECT id FROM ruled ORDER BY id", new RequestContext { Scalars = new Dictionary<string, object?> { ["who"] = "anyone" } }, options, TestContext.Current.CancellationToken);
            await using var run = await ruled.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: TestContext.Current.CancellationToken);
            var allowed = new List<string>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    allowed.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => Text(row[0])));
                }
            }

            Assert.Equal(["1", "5", "6", "10"], allowed);
        }
    }

    private readonly record struct Ordinal(string Text) : IComparable
    {
        public int CompareTo(object? other) => string.CompareOrdinal(Text, ((Ordinal)other!).Text);
    }

    private static string Written(DateOnly? day, string format) => day?.ToString(format, CultureInfo.InvariantCulture) ?? "null";

    private static string Written(DateTime? at, string format) => at?.ToString(format, CultureInfo.InvariantCulture) ?? "null";

    /// <summary>SQL Server's LIKE under a binary collation, as a regular expression, whose sets are written alike.</summary>
    private static Func<string, bool> Matching(string pattern)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '[')
            {
                var end = pattern.IndexOf(']', i + 1);
                regex.Append('[').Append(pattern[(i + 1)..end].Replace("[", "\\[", StringComparison.Ordinal)).Append(']');
                i = end;
                continue;
            }

            regex.Append(pattern[i] switch { '%' => ".*", '_' => ".", var c => Regex.Escape(c.ToString()) });
        }

        var matcher = new Regex(regex.Append('$').ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return text => matcher.IsMatch(text);
    }

    private static string Text(object? value) => value switch
    {
        null => "null",
        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime at => at.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture)!,
    };

    private static async Task SameAsync<T>(
        ChalkEngine engine, string place, string sql, IEnumerable<T> expected, bool first = false, PrepareOptions? options = null, object? values = null)
    {
        List<string> found;
        try
        {
            found = await RowsAsync(engine, sql, values, options);
        }
        catch (Exception failed)
        {
            throw new InvalidOperationException($"{place}: {sql}: {failed.Message}", failed);
        }

        found = first ? [.. found.Select(row => row.Split('|')[0])] : found;
        var wanted = expected.Select(e => Text(e)).ToList();
        Assert.True(wanted.SequenceEqual(found), $"{place}: {sql}\nexpected {string.Join(' ', wanted)}\nfound    {string.Join(' ', found)}");
    }

    private static async Task<List<string>> RowsAsync(ChalkEngine engine, string sql, object? values = null, PrepareOptions? options = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, options ?? SqlServer, ct);
        await using var run = values is null
            ? await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: ct)
            : await engine.ExecuteAsync(prepared, values, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join("|", row.Select(Text))));
            }
        }

        return rows;
    }

    private static async Task<string> SentAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, SqlServer, TestContext.Current.CancellationToken);
        return PlanWalker.Rels(prepared.Plan).Single(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;
    }

    private async Task<ChalkEngine> EngineAsync(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        ISourceRuntime source = place switch
        {
            "sqlite" => await SqliteAsync(),
            "duckdb" => await DuckAsync(arrow: false),
            "duckdb-arrow" => await DuckAsync(arrow: true),
            "postgresql" => await PostgresAsync(),
            "oracle" => await OracleAsync(),
            _ => new PocoSourceBuilder("db")
                .NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable(
                    "lots",
                    Lots.Select(l => new Row(l.Id, l.Sku, l.Price, l.Ratio, l.Day, l.At)).ToArray(),
                    t =>
                    {
                        if (place == "indexed")
                        {
                            t.Index("ix_lots_sku", IndexKind.Ordered, unique: false, l => l.Sku)
                                .Index("ix_lots_price", IndexKind.Ordered, unique: false, l => l.Price)
                                .Index("ix_lots_id", IndexKind.Ordered, unique: true, l => l.Id);
                        }
                    })
                .Build(),
        };
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "sql-server-answers-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);
    }

    private sealed record Row(int Id, string? Sku, decimal? Price, double? Ratio, DateOnly? Day, DateTime? AtTime);

    private static IEnumerable<string> Values(string date = "", string timestamp = "") => Lots.Select(l =>
        string.Join(
            ", ",
            l.Id.ToString(CultureInfo.InvariantCulture),
            Quoted("", l.Sku),
            l.Price?.ToString(CultureInfo.InvariantCulture) ?? "NULL",
            l.Ratio?.ToString("R", CultureInfo.InvariantCulture) ?? "NULL",
            Quoted(date, l.Day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Quoted(timestamp, l.At?.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture))));

    private static string Quoted(string type, string? text) => text is null ? "NULL" : $"{type}'{text}'";

    private static string Insert => "INSERT INTO lots VALUES " + string.Join(", ", Values().Select(v => $"({v})"));

    private static int _databases;

    private async Task<ISourceRuntime> PostgresAsync()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var connection = postgres.Fixture.CreateDatabase(
            "sql_server_answers_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var create = new NpgsqlCommand(
            "CREATE TABLE lots(id integer NOT NULL PRIMARY KEY, sku text, price numeric(9, 2), ratio double precision, day date, at_time timestamp);" + Insert, db);
        await create.ExecuteNonQueryAsync();
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }

    private async Task<ISourceRuntime> DuckAsync(bool arrow)
    {
        var path = NewFile("duckdb");
        await using (var connection = new DuckDBConnection("DataSource=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText =
                "CREATE TABLE lots(id INTEGER NOT NULL PRIMARY KEY, sku VARCHAR, price DECIMAL(9, 2), ratio DOUBLE, day DATE, at_time TIMESTAMP);" + Insert;
            await create.ExecuteNonQueryAsync();
        }

        var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables();
        return (arrow ? builder.UseArrowReader() : builder).Build();
    }

    private async Task<ISourceRuntime> SqliteAsync()
    {
        var path = NewFile("sqlite");
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText =
                "CREATE TABLE lots(id INTEGER NOT NULL PRIMARY KEY, sku TEXT, price DECIMAL(9, 2), ratio DOUBLE, day DATE, at_time TIMESTAMP(6));" + Insert;
            await create.ExecuteNonQueryAsync();
        }

        return new AdoSourceBuilder("db", SqliteFactory.Instance, "Data Source=" + path, "main")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private async Task<ISourceRuntime> OracleAsync()
    {
        Assert.SkipWhen(oracle.Fixture.SkipReason is not null, oracle.Fixture.SkipReason ?? string.Empty);
        var connectionString = oracle.Fixture.CreateSchema("chalk_lots_" + Interlocked.Increment(ref _databases));
        await using var connection = new OracleConnection(connectionString);
        await connection.OpenAsync();
        foreach (var statement in Values("DATE ", "TIMESTAMP ").Select(v => $"INSERT INTO \"lots\" VALUES ({v})").Prepend(
                     "CREATE TABLE \"lots\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"sku\" VARCHAR2(40), \"price\" NUMBER(9, 2), "
                     + "\"ratio\" BINARY_DOUBLE, \"day\" DATE, \"at_time\" TIMESTAMP(6))"))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }

        // Oracle's DATE has a time of day, so a column of days is declared one.
        return OracleSources.Builder("db", connectionString, "db")
            .AddTable(
                "lots",
                [
                    new() { Name = "id", Type = ChalkType.Int32() },
                    new() { Name = "sku", Type = ChalkType.String(nullable: true) },
                    new() { Name = "price", Type = ChalkType.Decimal(9, 2, nullable: true) },
                    new() { Name = "ratio", Type = ChalkType.Float64(nullable: true) },
                    new() { Name = "day", Type = ChalkType.Date(nullable: true) },
                    new() { Name = "at_time", Type = ChalkType.Timestamp(6, nullable: true) },
                ],
                configure: t => t.UniqueKey("id"))
            .Build();
    }

    private string NewFile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-lots-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _files)
        {
            File.Delete(file);
        }

        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
