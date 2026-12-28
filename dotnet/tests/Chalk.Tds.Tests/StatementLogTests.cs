using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The statement log: who ran what, for support and audit, with every value a client wrote into a statement
/// replaced by a pseudonym. No value is in any line of the host's log, whether the statement ran, failed or
/// never parsed.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class StatementLogTests(SharedSidecar sidecar)
{
    private const string Category = "Chalk.Tds.Statements";

    [Fact]
    public async Task A_statement_is_logged_with_its_values_replaced()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        await TdsHost.QueryAsync(connection, "select top 5 [_].[Id] from [main].[trades] as [_] where [_].[Symbol] = 'ACME-4711' and [_].[Qty] > 90210");
        await TdsHost.QueryAsync(connection, "select top 5 [_].[Id] from [main].[trades] as [_] where [_].[Symbol] = 'ACME-4711' and [_].[Qty] > 90210");
        await TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Symbol] = @symbol", ("@symbol", "BOLT-0815"));

        var lines = Lines(host);
        Assert.Equal(3, lines.Count);
        Assert.StartsWith("subject alice on connection ", lines[0], StringComparison.Ordinal);
        Assert.Contains("ran a statement: 0 rows in ", lines[0], StringComparison.Ordinal);
        Assert.Contains("trades", lines[0], StringComparison.Ordinal);
        Assert.Contains("Symbol", lines[0], StringComparison.Ordinal);
        Assert.Contains("REDACTED", lines[0], StringComparison.Ordinal);
        Assert.Contains("5 ROWS ONLY", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Text(lines[0]), Text(lines[1]));
        Assert.Contains("@symbol", lines[2], StringComparison.Ordinal);
        AssertHolds(host, none: ["ACME-4711", "90210", "BOLT-0815"]);
    }

    /// <summary>One that fails is logged with its code, redacted too: even one that no parser reads, and whose message quotes it.</summary>
    [Theory]
    [InlineData("select [nope] from [main].[trades] where [Symbol] = 'ACME-4711'", "SqlValidation")]
    [InlineData("select from where [Symbol] = 'ACME-4711'", "SqlSyntax")]
    [InlineData("select top (5) percent [Id] from [main].[trades] where [Symbol] = 'ACME-4711' 'BOLT-0815'", "SqlSyntax")]
    public async Task A_statement_that_fails_is_logged_with_its_code_and_no_value(string sql, string code)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sql));

        var line = Assert.Single(Lines(host));
        Assert.Contains($"failed with {code} after", line, StringComparison.Ordinal);
        Assert.Contains("Symbol", line, StringComparison.Ordinal);
        AssertHolds(host, none: ["ACME-4711", "BOLT-0815"]);
    }

    /// <summary>A value is one however SQL Server's SQL lets it be written, and none is in the log.</summary>
    [Fact]
    public async Task A_value_written_in_sql_servers_own_ways_is_replaced_too()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        await TdsHost.QueryAsync(
            connection,
            "select distinct top 5 [_].[Id], 0xC0FFEE as [b], nchar(9733) + 'ACME' + '-4711' as [c], concat('BOLT', '-0815', [_].[Note]) as [d],"
                + " dateadd(\"d\", 90210, [_].[Day]) as [e], left('KESTREL', 6) as [f], [_].[Qty] % 31337 as [g]"
                + " from [main].[trades] as [_] where [_].[At] < convert(datetime2, '2031-07-19 10:00:00')");

        var line = Assert.Single(Lines(host));
        Assert.Contains("ran a statement", line, StringComparison.Ordinal);
        AssertHolds(host, none: ["C0FFEE", "c0ffee", "\u2605", "9733", "ACME", "4711", "BOLT", "0815", "90210", "KESTREL", "31337", "2031"]);
    }

    /// <summary>Nor is a pattern's set, or a value bound to one, in a statement that runs or one that is refused.</summary>
    [Fact]
    public async Task A_pattern_with_a_set_is_replaced_too()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        await TdsHost.QueryAsync(
            connection,
            "select convert(varchar(10), [Day], 101) as [d], cast([Price] as int) as [p] from [main].[trades] where [Symbol] like 'ACME[QZ]%' order by [Note]");
        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Symbol] like 'BOLT[QZ'"));
        await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Symbol] like @symbol", ("@symbol", "KESTREL[QZ]")));

        var lines = Lines(host);
        Assert.Equal(3, lines.Count);
        Assert.Contains("ran a statement", lines[0], StringComparison.Ordinal);
        Assert.Contains("failed with SqlSyntax", lines[1], StringComparison.Ordinal);
        Assert.Contains("failed with ParameterBinding", lines[2], StringComparison.Ordinal);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join("\n", lines));
        AssertHolds(host, none: ["ACME", "BOLT", "KESTREL", "[QZ", "QZ]"]);
    }

    /// <summary>
    /// The forms a program writes, and what its settings and a parameter of <c>TOP</c> say: the statement is logged
    /// without a value, and each setting by its name.
    /// </summary>
    [Fact]
    public async Task What_a_program_writes_is_replaced_too()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        await TdsHost.QueryAsync(
            connection,
            "set nocount on; set rowcount 1234; select top (@rows) t.[Id], isnull(t.[Note], 'ACME-4711') as [n], iif(t.[Qty] = 90210, 'BOLT', 'KESTREL') as [i],"
                + " charindex('ZEBRA', t.[Note]) as [c], datediff(day, '2031-07-19', t.[Day]) as [d], try_convert(int, '31337') as [t]"
                + " from [chalk].[main].[trades] t with (nolock) where t.[Symbol] != @symbol and t.[At] < getdate() order by t.[Id]",
            ("@rows", 5678), ("@symbol", "MANGO-0815"));
        await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(connection, "set nocount on; select [nope] from [chalk].[main].[trades] with (nolock) where [Symbol] = 'ACME-4711'"));

        var lines = Lines(host).Where(line => line.Contains("statement", StringComparison.Ordinal) || line.Contains("failed", StringComparison.Ordinal)).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join("\n", Lines(host)));
        Assert.Contains(lines, line => line.Contains("ran a statement", StringComparison.Ordinal) && line.Contains("trades", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("failed with SqlValidation", StringComparison.Ordinal) && line.Contains("REDACTED", StringComparison.Ordinal));
        AssertHolds(host, none: ["ACME", "4711", "90210", "BOLT", "KESTREL", "ZEBRA", "2031", "31337", "MANGO", "0815", "1234", "5678"]);
    }

    private static List<string> Lines(TdsHost host) => [.. host.Log.Lines.Where(l => l.Category == Category).Select(l => l.Text)];

    /// <summary>The statement in a line, after its time, which differs.</summary>
    private static string Text(string line) => line[(line.IndexOf(" ms: ", StringComparison.Ordinal) + 5)..];

    /// <summary>
    /// The log holds none of these values. A pseudonym is left out of the search: it is eight hexadecimal digits that
    /// differ from run to run, and now and then hold four of a value's by chance.
    /// </summary>
    private static void AssertHolds(TdsHost host, string[] none)
    {
        var log = Regex.Replace(host.Log.All, "REDACTED-[0-9a-f]{8}(?![0-9a-f])", "REDACTED");
        foreach (var value in none)
        {
            Assert.DoesNotContain(value, log, StringComparison.Ordinal);
        }
    }
}
