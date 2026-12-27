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
    [InlineData("select top (5) [Id] from [main].[trades]", "TOP is read only as SELECT TOP and a number of rows")]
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
}
