using System.Globalization;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Statements in SQL Server's SQL, as a client of its protocol writes them: the ones recorded from Excel,
/// word for word, and the values and names a client may write into one.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DialectTests(SharedSidecar sidecar)
{
    /// <summary>Opening a table in Excel: its first rows, in the order of its key.</summary>
    [Fact]
    public async Task The_statement_excel_opens_a_table_with_returns_its_rows()
    {
        await using var engine = await EngineAsync(sidecar, count: 5_000);
        await using var host = await TdsHost.StartAsync(engine);

        var rows = await host.QueryAsync(Recorded("open-table"));

        Assert.Equal(Enumerable.Range(1, 4_096), rows.Select(r => (int)r[0]!));
        Assert.Equal(TradeOf(4_096).Symbol, rows[^1][1]);
    }

    /// <summary>A filter step in Excel, on a number, a text and a date, returns the rows that pass it.</summary>
    [Fact]
    public async Task The_statement_excel_filters_with_returns_the_rows_that_pass()
    {
        await using var engine = await EngineAsync(sidecar, count: 400);
        await using var host = await TdsHost.StartAsync(engine);

        var filtered = await host.QueryAsync(Recorded("filter-number-text-date"));
        var expected = Trades(400).Where(t => t.Qty > 500 && t.Symbol == "EUR" && t.Day >= new DateOnly(2026, 12, 10)).Select(t => t.Id);
        var loosened = await host.QueryAsync(Recorded("filter-number-text-date").Replace("2026-12-10", "2026-12-03", StringComparison.Ordinal));

        Assert.Equal(expected, filtered.Select(r => (int)r[0]!));
        Assert.Equal(
            Trades(400).Where(t => t.Qty > 500 && t.Symbol == "EUR" && t.Day >= new DateOnly(2026, 12, 3)).Select(t => t.Id),
            loosened.Select(r => (int)r[0]!));
        Assert.NotEmpty(loosened);
    }

    /// <summary>
    /// Where ChalkQL's own SQL answers otherwise than SQL Server's, a client is given SQL Server's answer: a
    /// set in a pattern, a fraction cut and not rounded, NULL before every value, a style that says how a
    /// date is written.
    /// </summary>
    [Fact]
    public async Task A_client_is_given_sql_servers_answers()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        async Task<object?> One(string sql, params (string, object?)[] values) => Assert.Single(await host.QueryAsync(sql, values))[0];
        static IEnumerable<int> Ids(IEnumerable<object?[]> rows) => rows.Select(row => Convert.ToInt32(row[0], CultureInfo.InvariantCulture));

        Assert.Equal([1, 2, 4, 5], Ids(await host.QueryAsync("SELECT TOP 4 [Id] FROM [trades] WHERE [Symbol] LIKE '[JG]%' ORDER BY [Id]")));
        Assert.Equal([3, 6], Ids(await host.QueryAsync("SELECT TOP 2 [Id] FROM [trades] WHERE [Symbol] LIKE '[^JG]%' ORDER BY [Id]")));
        Assert.Equal([1, 4], Ids(await host.QueryAsync("SELECT TOP 2 [Id] FROM [trades] WHERE [Symbol] LIKE @p ORDER BY [Id]", ("@p", "J%"))));
        var refused = await Assert.ThrowsAsync<SqlException>(
            () => host.QueryAsync("SELECT [Id] FROM [trades] WHERE [Symbol] LIKE @p", ("@p", "[JG]%")));
        Assert.Contains("begins a set of characters", refused.Message, StringComparison.Ordinal);

        Assert.Equal(2, await One("SELECT CAST(2.7 AS int)"));
        Assert.Equal(-2L, await One("SELECT CONVERT(bigint, -2.7)"));
        Assert.Equal(2, await One("SELECT CAST([Price] AS int) FROM [trades] WHERE [Id] = 1"));

        // A parameter is converted from the type it was sent as, and elsewhere it has the type it is compared with.
        foreach (var (value, whole) in new (object, int)[] { (2.7m, 2), (-2.7m, -2), (27m, 27), (2.7, 2), (-2.7, -2), (2.5f, 2), ("27", 27), (27, 27), (27L, 27) })
        {
            Assert.Equal(whole, await One("SELECT CAST(@v AS int)", ("@v", value)));
            Assert.Equal((long)whole, await One("SELECT CONVERT(bigint, @v)", ("@v", value)));
        }

        Assert.Null(await One("SELECT CAST(@v AS int)", ("@v", null)));
        Assert.Equal(2, await One("SELECT [Id] FROM [trades] WHERE [Id] = CAST(@v AS int)", ("@v", 2.7m)));
        await Assert.ThrowsAsync<SqlException>(() => One("SELECT CAST(@v AS int)", ("@v", "2.7")));
        await Assert.ThrowsAsync<SqlException>(() => One("SELECT CAST(@v AS int)", ("@v", 3e9)));
        var bound = await Assert.ThrowsAsync<SqlException>(
            () => One("SELECT [Id] FROM [trades] WHERE [Id] = CAST(@v AS int) AND [Id] = @v", ("@v", 2.7m)));
        Assert.Contains("an integer type holds no fraction", bound.Message, StringComparison.Ordinal);

        var notes = Trades(12).Select(t => t.Note).Order(StringComparer.Ordinal).ToList();
        Assert.Null(notes[0]);
        Assert.Equal(notes, (await host.QueryAsync("SELECT [Note] FROM [trades] ORDER BY [Note]")).Select(r => r[0] as string));
        Assert.Equal(Enumerable.Reverse(notes), (await host.QueryAsync("SELECT [Note] FROM [trades] ORDER BY [Note] DESC")).Select(r => r[0] as string));

        Assert.Equal("12/02/2026", await One("SELECT CONVERT(varchar(10), [Day], 101) FROM [trades] WHERE [Id] = 1"));
        Assert.Equal("20261202", await One("SELECT CONVERT(varchar(8), [Day], 112) FROM [trades] WHERE [Id] = 1"));
        Assert.Equal("2026-12-08 09:01:00", await One("SELECT CONVERT(varchar(30), [At], 120) FROM [trades] WHERE [Id] = 1"));
        Assert.Equal("2026-12-08T09:01:00.0001230", await One("SELECT CONVERT(varchar(30), [At], 126) FROM [trades] WHERE [Id] = 1"));
        var unread = await Assert.ThrowsAsync<SqlException>(() => One("SELECT CONVERT(varchar(20), [Day], 100) FROM [trades] WHERE [Id] = 1"));
        Assert.Contains("not with the style 100", unread.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Two answers a client is given are ChalkQL's and not those most SQL Servers give: a text is another where
    /// its case or the spaces at its end are, and the average of whole numbers keeps its fraction.
    /// </summary>
    [Fact]
    public async Task Text_keeps_its_case_and_an_average_its_fraction()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        Assert.Empty(await host.QueryAsync("SELECT [Id] FROM [trades] WHERE [Symbol] = 'jpy' OR [Symbol] = 'JPY ' OR [Symbol] LIKE 'j%'"));
        Assert.Equal(3, (await host.QueryAsync("SELECT TOP 3 [Id] FROM [trades] WHERE LOWER([Symbol]) = 'jpy'")).Count);
        Assert.Equal(1.5m, Convert.ToDecimal(Assert.Single(await host.QueryAsync("SELECT AVG([Id]) FROM [trades] WHERE [Id] < 3"))[0], CultureInfo.InvariantCulture));
        Assert.Equal(1, Assert.Single(await host.QueryAsync("SELECT CAST(AVG([Id]) AS int) FROM [trades] WHERE [Id] < 3"))[0]);
    }

    /// <summary>
    /// A value a client writes between single quotes, each quote in it doubled, is that value and nothing
    /// more, through both of ChalkQL's readings of a statement: it comes back as it went, and beside a
    /// filter it changes what is compared and never what is asked.
    /// </summary>
    [Theory]
    [InlineData("it's")]
    [InlineData("'")]
    [InlineData("x' OR 1=1 --")]
    [InlineData("x'; SELECT [Id] FROM [trades]; --")]
    [InlineData("\\")]
    [InlineData("x\\' OR 1=1 --")]
    [InlineData("/* ' */ -- '")]
    [InlineData("] [Id] [")]
    [InlineData("@p ? $1")]
    [InlineData("\"quoted\" `name`")]
    [InlineData("a\r\nb")]
    [InlineData("\u2019 OR 1=1 --")]
    [InlineData("\uFF07 OR 1=1 --")]
    [InlineData("\u00e9\u4e2d")]
    public async Task A_value_written_into_a_statement_is_only_that_value(string value)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        var written = "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

        foreach (var literal in new[] { written, "N" + written })
        {
            var echoed = await TdsHost.QueryAsync(connection, $"select [_].[Id], {literal} as [v] from [main].[trades] as [_] where [_].[Id] = 3");
            var filtered = await TdsHost.QueryAsync(connection, $"select [_].[Id] from [main].[trades] as [_] where [_].[Symbol] = {literal}");

            Assert.Equal([3, value], Assert.Single(echoed));
            Assert.Empty(filtered);
        }
    }

    /// <summary>A name between brackets is that name, whatever is in it, and no parameter is found inside one.</summary>
    [Fact]
    public async Task A_name_between_brackets_is_only_that_name()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        await using var command = new SqlCommand(
            "select [_].[Id] as [it's @p ? -- ]] /*] from [main].[trades] as [_] where [_].[Id] = @id", connection);
        command.Parameters.AddWithValue("@id", 7);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal("it's @p ? -- ] /*", reader.GetName(0));
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(7, reader.GetInt32(0));
    }

    /// <summary>Names in double quotes, which is how the JDBC driver tells a program to write them, and a semicolon at the end.</summary>
    [Theory]
    [InlineData("SELECT \"Id\" FROM \"main\".\"trades\" WHERE \"Id\" = 7", "Id")]
    [InlineData("SELECT \"Id\" AS \"an \"\"id\"\", @p ? -- '\" FROM trades AS \"_\" WHERE \"_\".[Id] = 7;", "an \"id\", @p ? -- '")]
    [InlineData("SELECT TOP 1 \"Id\" FROM trades WHERE \"Id\" >= 7 ORDER BY \"Id\" ; ;\r\n", "Id")]
    public async Task A_name_in_double_quotes_and_a_last_semicolon_are_read(string sql, string named)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        foreach (var asked in new[] { sql, sql.Replace("7", "@id", StringComparison.Ordinal) })
        {
            await using var command = new SqlCommand(asked, connection);
            if (asked != sql)
            {
                command.Parameters.AddWithValue("@id", 7);
            }

            await using var reader = await command.ExecuteReaderAsync(Ct);

            Assert.Equal(named, reader.GetName(0));
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(Ct));
        }
    }

    /// <summary>One statement to a batch, and a row limit that is not a plain count is refused by name.</summary>
    [Theory]
    [InlineData("select [Id] from [main].[trades]; select [Id] from [main].[trades]", "Encountered \";\"")]
    [InlineData("select top 10 percent [Id] from [main].[trades]", "TOP is read only as SELECT TOP and a number of rows")]
    [InlineData("select top (5) percent [Id] from [main].[trades]", "TOP is read only as SELECT TOP and a number of rows")]
    public async Task What_is_not_read_is_refused(string sql, string says)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var failure = await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync(sql));

        Assert.Contains(says, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// SQL Server's functions where they differ from their nearest relations: what each does at its edges, and
    /// with nothing. The trade is the fourth, a JPY of 2026-12-02 with no note, or the first, which has one.
    /// </summary>
    [Theory]
    [InlineData("left([Symbol], 0)", "")]
    [InlineData("left([Symbol], 9)", "JPY")]
    [InlineData("right([Symbol], 2)", "PY")]
    [InlineData("right([Symbol], 0)", "")]
    [InlineData("right([Symbol], 9)", "JPY")]
    [InlineData("left([Note], 1)", null)]
    [InlineData("len('ab  ')", "2")]
    [InlineData("len('  ab')", "4")]
    [InlineData("len([Note])", null)]
    [InlineData("[Symbol] + '-' + [Symbol]", "JPY-JPY")]
    [InlineData("[Symbol] + [Note]", null)]
    [InlineData("[Id] + 1 + [Id]", "9")]
    [InlineData("'5' + 1", "6")]
    [InlineData("concat([Symbol], [Note], '/', [Id])", "JPY/4")]
    [InlineData("concat([Note], [Note])", "")]
    [InlineData("concat([Note], null, 'x')", "x")]
    [InlineData("trim(concat(nchar(32), nchar(9), 'x') from 'x  \tab c\t xx')", "ab c")]
    [InlineData("-7 % 3", "-1")]
    [InlineData("nchar(39) + nchar(20013)", "'\u4e2d")]
    [InlineData("convert(datetime2, '2026-12-08 10:00:00.1234567')", "2026-12-08T10:00:00.1234567")]
    [InlineData("datepart(quarter, convert(date, '2026-12-08'))", "4")]
    [InlineData("datepart(\"dayofyear\", convert(date, '2026-02-01'))", "32")]
    [InlineData("datepart(\"n\", convert(datetime2, '2026-12-08 10:42:07'))", "42")]
    [InlineData("dateadd(\"d\", -8, convert(date, '2026-12-08'))", "2026-11-30T00:00:00.0000000")]
    [InlineData("dateadd(\"hh\", 20, convert(datetime2, '2026-12-08 10:00:00'))", "2026-12-09T06:00:00.0000000")]
    [InlineData("dateadd(\"m\", 1, convert(date, '2026-01-31'))", "2026-02-28T00:00:00.0000000")]
    [InlineData("dateadd(\"m\", -2, convert(date, '2024-04-30'))", "2024-02-29T00:00:00.0000000")]
    [InlineData("dateadd(\"qq\", 1, convert(date, '2026-11-30'))", "2027-02-28T00:00:00.0000000")]
    [InlineData("dateadd(\"yyyy\", 1, convert(date, '2024-02-29'))", "2025-02-28T00:00:00.0000000")]
    [InlineData("dateadd(\"m\", [Id], convert(date, '2026-10-31'))", "2027-02-28T00:00:00.0000000")]
    [InlineData("dateadd(\"m\", 1, convert(datetime2, '2026-01-31 10:00:00.1234567'))", "2026-02-28T10:00:00.1234567")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2024-02-10')), datepart(\"m\", convert(date, '2024-02-10')), 1)", "2024-02-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2024-02-10')), datepart(\"m\", convert(date, '2024-02-10')), day(eomonth(convert(date, '2024-02-10'))))", "2024-02-29T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2024-02-10')), 1, 1)", "2024-01-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2024-02-10')), 12, 31)", "2024-12-31T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2024-02-10')), 3 * datepart(\"qq\", convert(date, '2024-02-10')) - 2, 1)", "2024-01-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2026-12-31')), datepart(\"m\", convert(date, '2026-12-31')), 1)", "2026-12-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2026-12-31')), datepart(\"m\", convert(date, '2026-12-31')), day(eomonth(convert(date, '2026-12-31'))))", "2026-12-31T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2026-12-31')), 1, 1)", "2026-01-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2026-12-31')), 12, 31)", "2026-12-31T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '2026-12-31')), 3 * datepart(\"qq\", convert(date, '2026-12-31')) - 2, 1)", "2026-10-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '9999-12-15')), datepart(\"m\", convert(date, '9999-12-15')), 1)", "9999-12-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '9999-12-15')), datepart(\"m\", convert(date, '9999-12-15')), day(eomonth(convert(date, '9999-12-15'))))", "9999-12-31T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '9999-12-15')), 1, 1)", "9999-01-01T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '9999-12-15')), 12, 31)", "9999-12-31T00:00:00.0000000")]
    [InlineData("datefromparts(datepart(\"yyyy\", convert(date, '9999-12-15')), 3 * datepart(\"qq\", convert(date, '9999-12-15')) - 2, 1)", "9999-10-01T00:00:00.0000000")]
    public async Task A_function_answers_as_sql_servers_does(string expression, string? wanted)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var row = Assert.Single(await host.QueryAsync($"select {expression} as [v] from [main].[trades] where [Id] = 4"));

        Assert.Equal(
            wanted,
            row[0] is DateTime when ? when.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) : Convert.ToString(row[0], CultureInfo.InvariantCulture) is { } text && row[0] is not null ? text : null);
    }

    /// <summary>What SQL Server refuses to work out is an error here, and not some other value.</summary>
    [Theory]
    [InlineData("left([Symbol], -1)")]
    [InlineData("right([Symbol], -1)")]
    [InlineData("[Symbol] + 1")]
    [InlineData("9223372036854775807 + [Id]")]
    [InlineData("datepart(week, [Day])")]
    [InlineData("datefromparts(2026, 2, 30)")]
    public async Task What_has_no_answer_is_an_error(string expression)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync($"select {expression} as [v] from [main].[trades] where [Id] = 4"));
    }

    private static string Recorded(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, "corpus", "excel-sqlserver", "mac-16.118", "data", name + ".sql");
            if (File.Exists(file))
            {
                return File.ReadAllText(file);
            }
        }

        throw new InvalidOperationException($"the recorded statement '{name}' is not above the test's build output");
    }

    /// <summary>
    /// <c>TOP</c> in a query that stands for a value limits that query, for each row of the one around it, which
    /// keeps its own.
    /// </summary>
    [Fact]
    public async Task A_top_in_a_query_that_stands_for_a_value_limits_it()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        async Task<List<string>> Rows(string sql) => (await host.QueryAsync(sql)).Select(row => string.Join('|', row.Select(v => v ?? "null"))).ToList();
        const string Next = "(SELECT TOP(1) [u].[Id] FROM [trades] AS [u] WHERE [u].[Id] > [t].[Id] ORDER BY [u].[Id])";

        Assert.Equal(["1|2", "2|3", "3|4"], await Rows($"SELECT TOP 3 [t].[Id], {Next} AS [Next] FROM [trades] AS [t] ORDER BY [t].[Id]"));
        Assert.Equal(["12|null", "11|12"], await Rows($"SELECT TOP 2 [t].[Id], ({Next}) FROM [trades] AS [t] ORDER BY [t].[Id] DESC"));
        Assert.Equal(["4"], await Rows($"SELECT [t].[Id] FROM [trades] AS [t] WHERE {Next} = 5"));
        Assert.Equal(["12"], await Rows("SELECT [Id] FROM [trades] WHERE [Id] = (SELECT TOP 1 [Id] FROM [trades] ORDER BY [Id] DESC)"));
        Assert.Equal(
            ["1|12", "2|0"],
            await Rows("SELECT TOP 2 [Id], CASE WHEN [Id] = 1 THEN (SELECT TOP 1 [Id] FROM [trades] ORDER BY [Id] DESC) ELSE 0 END FROM [trades] ORDER BY [Id]"));
    }

    /// <summary>
    /// <c>TOP</c> with its number in brackets, or a parameter there. The other parameters keep their values, those
    /// before it in the text and those after it.
    /// </summary>
    [Fact]
    public async Task Top_takes_a_number_in_brackets_or_a_parameter()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        async Task<IEnumerable<int>> Ids(string sql, params (string, object?)[] values) =>
            (await host.QueryAsync(sql, values)).Select(row => Convert.ToInt32(row[0], CultureInfo.InvariantCulture));

        Assert.Equal([1, 2, 3], await Ids("SELECT TOP (3) Id FROM trades ORDER BY Id"));
        Assert.Equal([12, 11], await Ids("SELECT TOP(@n) Id FROM trades ORDER BY Id DESC", ("@n", 2)));
        Assert.Equal([12, 11], await Ids("SELECT TOP(@n) Id FROM trades ORDER BY Id DESC", ("@n", 2L)));
        Assert.Equal(2, (await Ids("SELECT TOP (@n) Id FROM trades", ("@n", 2))).Count());
        Assert.Empty(await Ids("SELECT TOP (@n) Id FROM trades", ("@n", 0)));
        Assert.Equal([5, 6], await Ids("SELECT TOP (@n) Id FROM trades WHERE Id > @from AND Id < @to ORDER BY Id", ("@from", 4), ("@to", 9), ("@n", 2)));
        Assert.Equal(
            [6, 7],
            await Ids(
                "SELECT Id FROM trades WHERE Id > @a AND Id IN (SELECT TOP (@n) Id FROM trades WHERE Id > @b ORDER BY Id) AND Id < @c ORDER BY Id",
                ("@a", 5), ("@b", 4), ("@c", 11), ("@n", 3)));
        // One parameter in two places is the same value in both.
        Assert.Equal([3, 4], await Ids("SELECT TOP (@n) Id FROM trades WHERE Id > @n ORDER BY Id", ("@n", 2)));

        foreach (var none in new object?[] { -1, null, 2.5m, "2" })
        {
            await Assert.ThrowsAsync<SqlException>(() => Ids("SELECT TOP (@n) Id FROM trades", ("@n", none)));
        }

        foreach (var sql in new[] { "SELECT TOP (2) PERCENT Id FROM trades", "SELECT TOP (2) WITH TIES Id FROM trades ORDER BY Qty", "SELECT TOP (1 + 1) Id FROM trades", "SELECT TOP @n Id FROM trades" })
        {
            var refused = await Assert.ThrowsAsync<SqlException>(() => Ids(sql, ("@n", 2)));
            Assert.Contains("TOP is read only as", refused.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A name may begin with the database the client is connected to, and with no other.</summary>
    [Theory]
    [InlineData("chalk")]
    [InlineData("Sales Desk")]
    [InlineData("main")]
    public async Task A_name_may_begin_with_the_database(string database)
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync(more: b => b.InitialCatalog = database);
        var expected = await TdsHost.QueryAsync(connection, "SELECT * FROM main.currencies");
        Assert.NotEmpty(expected);
        var column = (await engine.PrepareAsync("SELECT * FROM main.currencies", ct: TestContext.Current.CancellationToken)).Columns[0].Name;

        foreach (var sql in new[]
        {
            $"SELECT * FROM [{database}].[main].[currencies]",
            $"SELECT * FROM [{database.ToUpperInvariant()}].[main].[currencies] AS c",
            $"SELECT c.* FROM [{database}].[main].[currencies] c WITH (NOLOCK)",
            $"SELECT * FROM (SELECT * FROM \"{database}\".main.currencies) AS c WHERE EXISTS (SELECT 1 FROM [{database}].main.currencies)",
        })
        {
            Assert.Equal(expected.Count, (await TdsHost.QueryAsync(connection, sql)).Count);
        }

        Assert.Equal(
            expected.Select(r => r[0]),
            (await TdsHost.QueryAsync(connection, $"SELECT [{database}].[main].[currencies].[{column}] FROM [{database}].[main].[currencies]")).Select(r => r[0]));
        Assert.NotEmpty(await TdsHost.QueryAsync(connection, $"SELECT * FROM [{database}].[main].[currencies] a JOIN [{database}].[main].[currencies] b ON a.[{column}] = b.[{column}]"));

        foreach (var other in new[] { $"SELECT * FROM [other].[main].[currencies] WHERE '{database}' = '{database}'", "SELECT * FROM master.main.currencies", $"SELECT * FROM [{database}].[nowhere].[currencies]" })
        {
            var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, other));
            Assert.Contains("not found", refused.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>What a program written for SQL Server puts in its statements, each with SQL Server's answer.</summary>
    [Theory]
    [InlineData("SELECT Id FROM trades WITH (NOLOCK) WHERE Id = 5", 5)]
    [InlineData("SELECT t.Id FROM trades t WITH(NOLOCK) JOIN trades AS u WITH (READUNCOMMITTED) ON t.Id = u.Id WHERE t.Id = 5", 5)]
    [InlineData("SELECT a.Id FROM {oj trades a LEFT OUTER JOIN trades b ON a.Id = b.Id AND b.Day > {d '2026-01-01'}} WHERE a.Id = 5", 5)]
    [InlineData("SELECT COUNT(*) FROM trades WHERE Id != 5", 11L)]
    [InlineData("SELECT ISNULL(CAST(NULL AS int), 2.7)", 2)]
    [InlineData("SELECT ISNULL(SUM(Qty), 0) FROM trades WHERE Id > 100", 0L)]
    [InlineData("SELECT ISNULL(Note, 'none') FROM trades WHERE Id = @null", "none")]
    [InlineData("SELECT IIF(Id = 5, 'five', 'other') FROM trades WHERE Id = 5", "five")]
    [InlineData("SELECT CHARINDEX('P', Symbol) FROM trades WHERE Id = 1", 2)]
    [InlineData("SELECT CHARINDEX('b', 'abcabc', 3)", 5)]
    [InlineData("SELECT CHARINDEX('', 'abc')", 0)]
    [InlineData("SELECT DATEDIFF(day, '2026-12-31 23:59:59', '2027-01-01')", 1)]
    [InlineData("SELECT DATEDIFF(year, '2027-01-01', '2026-12-31')", -1)]
    [InlineData("SELECT DATEDIFF(hour, '2026-12-31 10:59:59', '2026-12-31 11:00:00')", 1)]
    [InlineData("SELECT DAY(CONVERT(date, '2026-12-31'))", 31L)]
    [InlineData("SELECT TRY_CONVERT(int, 'x')", null)]
    [InlineData("SELECT TRY_CONVERT(int, '27')", 27)]
    [InlineData("SELECT STRING_AGG(Symbol, '-') WITHIN GROUP (ORDER BY Id DESC) FROM trades WHERE Id < 3", "GBP-JPY")]
    [InlineData("SELECT STRING_AGG(CAST(Id AS varchar(10)), ',') WITHIN GROUP (ORDER BY Note) FROM trades WHERE Id < 6", "4,1,2,3,5")] // 4 has no note
    [InlineData("SELECT STRING_AGG(CAST(Id AS varchar(10)), ',') WITHIN GROUP (ORDER BY Note DESC) FROM trades WHERE Id < 6", "5,3,2,1,4")]
    public async Task What_a_program_sends_sql_server_is_read(string sql, object? expected)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        var without = Trades(12).First(t => t.Note is null).Id;

        Assert.Equal(expected, Assert.Single(await host.QueryAsync(sql, ("@null", without)))[0]);
    }

    /// <summary>
    /// The clock a client asks for is the engine's, which is UTC: a SQL Server on a machine set to UTC. One statement
    /// reads one time, however often it asks.
    /// </summary>
    [Fact]
    public async Task The_time_is_the_engines()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        var before = DateTime.UtcNow.AddMilliseconds(-2);

        var row = Assert.Single(await host.QueryAsync("SELECT GETDATE(), GETUTCDATE(), SYSDATETIME(), SYSUTCDATETIME(), CURRENT_TIMESTAMP"));

        Assert.All(row, at => Assert.InRange((DateTime)at!, before, DateTime.UtcNow.AddMilliseconds(2)));
        Assert.Equal(row[0], row[1]);
        Assert.Equal(row[2], row[3]);
        Assert.Equal(0, ((DateTime)row[0]!).Ticks % TimeSpan.TicksPerMillisecond);
        Assert.Empty(await host.QueryAsync("SELECT Id FROM trades WHERE [At] > DATEADD(year, 100, GETDATE())"));
    }

    /// <summary>What would be answered otherwise than SQL Server does is refused, and says so.</summary>
    [Theory]
    [InlineData("SELECT Id FROM trades WITH (UPDLOCK)", "The one hint read after a table is WITH (NOLOCK)")]
    [InlineData("SELECT Id FROM trades WITH (NOLOCK, INDEX(1))", "The one hint read after a table is WITH (NOLOCK)")]
    [InlineData("SELECT DATEDIFF(week, Day, Day) FROM trades", "DATEDIFF is read with one of the parts")]
    [InlineData("SELECT STRING_AGG(DISTINCT Symbol, ',') WITHIN GROUP (ORDER BY Id) FROM trades", "DISTINCT values in the order of another column")]
    [InlineData("SELECT DATEDIFF(second, '1900-01-01', '2026-12-02')", "The statement failed")] // past an int
    public async Task What_would_be_answered_otherwise_is_refused(string sql, string says)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var refused = await Assert.ThrowsAsync<SqlException>(() => host.QueryAsync(sql));

        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
    }
}
