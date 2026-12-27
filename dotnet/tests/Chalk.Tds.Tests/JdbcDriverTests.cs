using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The statements Microsoft's JDBC driver sends by itself when a Java program asks what there is, as they were
/// recorded, each answered in the shape the driver reads. <see cref="JdbcProbe"/> asks the same through the
/// driver itself, where there is one.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed partial class JdbcDriverTests(SharedSidecar sidecar)
{
    /// <summary>Values like those the driver gives each statement that takes any, about the table <c>main.trades</c>.</summary>
    private static readonly Dictionary<string, object?[]> Values = new(StringComparer.Ordinal)
    {
        ["columns-100"] = ["trades", "main", "chalk", "%", 2, 3],
        ["columns-170"] = ["trades", "main", "chalk", "%", 2, 3],
        ["index-info"] = ["trades", "main", "chalk", "%", "N", "Q", "trades", "main"],
        ["foreign-keys"] = [null, null, null, "trades", "main", "chalk"],
        ["schemas-like"] = ["ma%"],
    };

    private static (string, object?)[] Given(params object?[] values) => [.. values.Select((v, i) => ($"@P{i}", v))];

    /// <summary>Every statement kept is answered, by the adapter, under its own name: none is recorded and then forgotten.</summary>
    [Fact]
    public async Task Each_recorded_statement_is_answered()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var (name, sql) in JdbcDriver.Recorded.All)
        {
            await TdsHost.QueryAsync(connection, sql, Given(Values.GetValueOrDefault(name) ?? []));
        }

        Assert.Equal(18, JdbcDriver.Recorded.All.Count);
        Assert.Equal(JdbcDriver.Recorded.All.Keys.Select(name => "jdbc/" + name), host.Requests.Where(r => r.Kind == "answered").Select(r => r.Text));
    }

    /// <summary>The driver reads an answer's columns by the names its own statement gives them, in the statement's order.</summary>
    [Fact]
    public async Task Each_answer_has_the_columns_its_statement_selects()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        var named = 0;

        foreach (var (name, sql) in JdbcDriver.Recorded.All)
        {
            await using var command = new SqlCommand(sql, connection);
            foreach (var (parameter, value) in Given(Values.GetValueOrDefault(name) ?? []))
            {
                command.Parameters.AddWithValue(parameter, value ?? DBNull.Value);
            }

            await using var reader = await command.ExecuteReaderAsync(Ct);

            var selected = Selected(sql);
            Assert.Equal((name, string.Join(", ", selected)), (name, string.Join(", ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName))));
            named += selected.Count(c => c.Length > 0);
        }

        Assert.True(named > 100, $"only {named} columns were read out of the statements");
    }

    /// <summary>The names of the columns a recorded statement's own SELECT gives: the one after its call, where it makes one.</summary>
    private static List<string> Selected(string sql)
    {
        var select = LastSelect().Match(sql).Groups["columns"].Value;
        var columns = new List<string>();
        var (depth, from) = (0, 0);
        for (var i = 0; i <= select.Length; i++)
        {
            if (i == select.Length || (select[i] == ',' && depth == 0))
            {
                // What is not a name, such as SYSTEM_USER, is a column without one.
                var name = NameOf().Match(select[from..i].Trim());
                columns.Add(name.Success ? name.Groups["name"].Value : string.Empty);
                from = i + 1;
            }
            else
            {
                depth += select[i] switch { '(' => 1, ')' => -1, _ => 0 };
            }
        }

        return columns;
    }

    [GeneratedRegex(@"(?:^|;) ?select +(?<columns>.+?)(?: +from +(?!\()| +where +0| +union +|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LastSelect();

    [GeneratedRegex(@"(?: as +(?<name>\w+)|'(?<name>\w+)'|^(?:t\.)?(?<name>(?!SYSTEM_USER$)[A-Z_]+))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameOf();

    [Fact]
    public async Task A_tables_columns_have_jdbcs_names_and_codes()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var name in new[] { "columns-100", "columns-170" })
        {
            // The driver takes a table's name as it is: _ in it is sent as [_].
            var rows = await TdsHost.QueryAsync(connection, JdbcDriver.Recorded[name], Given("fil[l]s", "main", "chalk", "%", 2, 3));

            Assert.Equal(
                [
                    "chalk main fills TradeId 4 int 10 4 0 10 0 1 NO NO NO",
                    "chalk main fills Number 4 int 10 4 0 10 0 2 NO NO NO",
                    "chalk main fills Venue -9 nvarchar 1073741823 2147483646 null null 1 3 YES NO NO",
                    "chalk main fills Price 3 decimal 28 30 10 10 0 4 NO NO NO",
                ],
                rows.Select(r => string.Join(' ', new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 16, 17, 22, 23 }.Select(i => r[i] ?? "null"))));
        }
    }

    /// <summary>
    /// The driver gives the procedure six values by their places: the fifth asks for sparse columns too, and the
    /// sixth says it speaks ODBC's version 3, whose numbers for a date and a time are JDBC's own.
    /// </summary>
    [Fact]
    public async Task A_date_is_listed_with_jdbcs_own_number()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        foreach (var name in new[] { "columns-100", "columns-170" })
        {
            var rows = await TdsHost.QueryAsync(connection, JdbcDriver.Recorded[name], Given("trades", "main", "chalk", "%", 2, 3));

            Assert.Equal(
                ["At 93 datetime2", "Day 91 date"],
                rows.Where(r => r[5] is "date" or "datetime2").Select(r => $"{r[3]} {r[4]} {r[5]}").Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task A_tables_relations_and_indexes_are_listed()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();

        var imported = await TdsHost.QueryAsync(connection, JdbcDriver.Recorded["foreign-keys"], Given(null, null, null, "fills", "main", "chalk"));
        var indexes = await TdsHost.QueryAsync(
            connection, JdbcDriver.Recorded["index-info"], Given("trades", "main", "chalk", "%", "Y", "Q", "trades", "main"));

        Assert.Equal<object?[]>(
            [
                ["chalk", "main", "trades", "Id", "chalk", "main", "fills", "TradeId", (short)1, 3, 3, "fk_fills_trades_0", "PK_trades", (short)7],
                ["chalk", "ref", "venues", "Code", "chalk", "main", "fills", "Venue", (short)1, 3, 3, "FK_fills_venues", "PK_venues", (short)7],
            ],
            imported);
        Assert.Equal([null, "PK_trades"], indexes.Select(r => r[5]));
    }

    [Fact]
    public async Task The_schemas_and_the_database_are_the_connections()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync(more: b => b.InitialCatalog = "o'brien [x]");
        var like = JdbcDriver.Recorded["schemas-like"].Replace("[chalk]", "[o'brien [x]]]", StringComparison.Ordinal)
            .Replace("'chalk'", "'o''brien [x]'", StringComparison.Ordinal);

        Assert.Equal<object?[]>([["o'brien [x]"]], await TdsHost.QueryAsync(connection, JdbcDriver.Recorded["catalogs"]));
        Assert.Equal<object?[]>([["main", "o'brien [x]"], ["ref", "o'brien [x]"]], await TdsHost.QueryAsync(connection, JdbcDriver.Recorded["schemas"]));
        Assert.Equal<object?[]>([["ref", "o'brien [x]"]], await TdsHost.QueryAsync(connection, like, Given("r%")));

        // The same question about another database is not one this connection answers.
        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, JdbcDriver.Recorded["schemas-like"], Given("r%")));
    }

    /// <summary>
    /// A prepared statement's columns are given without running it, with <c>?</c> or NULL where its parameters
    /// go, which is how the driver asks; and its parameters as the statement uses them.
    /// </summary>
    [Fact]
    public async Task A_statement_is_described_without_running_it()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        await using var connection = await host.OpenAsync();
        foreach (var value in new[] { "?", "null" })
        {
            await using var command = new SqlCommand($"set fmtonly on SELECT Id, Price AS cost FROM trades WHERE Id = {value}\nset fmtonly off", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);

            Assert.Equal(["Id int", "cost decimal"], Enumerable.Range(0, reader.FieldCount).Select(i => $"{reader.GetName(i)} {reader.GetDataTypeName(i)}"));
            Assert.False(await reader.ReadAsync(Ct));
        }

        var parameters = await TdsHost.QueryAsync(
            connection, "exec sp_describe_undeclared_parameters @P0", ("@P0", "SELECT Id FROM trades WHERE Id = @P0 AND Symbol = @P1 AND Price < @P2 AND Day = @P1x"));

        Assert.Equal(
            ["1 @P0 int 10 0", "2 @P1 nvarchar(max) 0 0", "3 @P2 decimal(28,10) 28 10", "4 @P1x date 10 0"],
            parameters.Select(r => $"{r[0]} {r[1]} {r[3]} {r[5]} {r[6]}"));
        Assert.Equal(
            ["@P1"],
            (await TdsHost.QueryAsync(connection, "exec sp_describe_undeclared_parameters N'SELECT Id FROM trades WHERE Id = @P0 AND Symbol = @P1', N'@P0 int'")).Select(r => r[1]));
        var refused = await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(connection, "set fmtonly on SELECT nothing FROM trades\nset fmtonly off"));
        Assert.Contains("nothing", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_caller_is_told_their_own_name()
    {
        await using var engine = await CatalogEngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        Assert.Equal(["alice"], Assert.Single(await host.QueryAsync(JdbcDriver.Recorded["user-name"])));
        Assert.Equal([3], Assert.Single(await host.QueryAsync(JdbcDriver.Recorded["engine-edition"])));
        Assert.Equal(["TABLE"], Assert.Single(await host.QueryAsync(JdbcDriver.Recorded["table-types"])));
    }
}
