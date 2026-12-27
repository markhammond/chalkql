using System.Data;
using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.TestKit;
using DuckDB.NET.Data;

namespace Chalk.Integration.Tests;

/// <summary>
/// DuckDB gets each parameter in the type the planner gave it (F498). A decimal was sent as text, and so
/// was a timestamp by every reader but the native one. DuckDB then refused it in a product, or guessed:
/// it read <c>1.5</c> as the integer 2 beside an integer, and added <c>0.10</c> to a DECIMAL as a DOUBLE.
/// </summary>
/// <remarks>
/// Each condition is asked with a parameter and with its value written out, over each reader. A value
/// written out has a type, so its answer was right all along.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class DuckDbParameterTests : IDisposable
{
    private readonly SharedSidecar _sidecar;
    private readonly DuckDbFile _file = DuckDbFile.Create("parameters");

    public DuckDbParameterTests(SharedSidecar sidecar)
    {
        _sidecar = sidecar;
        using var connection = new DuckDBConnection(_file.ConnectionString);
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE deals (
              id INTEGER, qty INTEGER, price DECIMAL(10, 2), score DOUBLE, at_time TIMESTAMP, day DATE);
            INSERT INTO deals VALUES
              (1, 2, 0.20, 1.5, TIMESTAMP '2026-01-02 10:00:00', DATE '2026-01-02'),
              (2, 3, 1.51, 2.5, TIMESTAMP '2026-01-03 10:00:00.5', DATE '2026-01-03');
            """;
        create.ExecuteNonQuery();
    }

    public void Dispose() => _file.Dispose();

    /// <summary>A condition, the value of its <c>@x</c> and that value written out, and the ids it keeps.</summary>
    private static readonly (string Where, object Value, string Written, string Keeps)[] Cases =
    [
        ("price = @x", 0.20m, "0.20", "1"),
        ("price + @x = 0.30", 0.10m, "0.10", "1"),
        ("price + @x IN (0.30, 9)", 0.10m, "0.10", "1"),
        ("price - @x = 0.10", 0.10m, "0.10", "1"),
        ("price * @x > 0.10", 0.10m, "0.10", "2"),
        ("ABS(price - @x) < 0.2", 0.10m, "0.10", "1"),
        ("GREATEST(price, @x) = 0.20", 0.10m, "0.10", "1"),
        ("COALESCE(@x, price) + 0.10 = 0.30", 0.20m, "0.20", "1,2"),
        ("CASE WHEN id = 1 THEN @x ELSE price END > 1.5", 0.10m, "0.10", "2"),
        ("qty * CAST(@x AS DECIMAL(6, 2)) > 3", 1.5m, "1.5", "2"),
        ("at_time = @x", new DateTime(2026, 1, 3, 10, 0, 0, 500), "TIMESTAMP '2026-01-03 10:00:00.5'", "2"),
        ("at_time > @x", new DateTime(2026, 1, 3, 10, 0, 0, 400), "TIMESTAMP '2026-01-03 10:00:00.4'", "2"),
        ("at_time >= @x - INTERVAL '1' HOUR", new DateTime(2026, 1, 3, 11, 0, 0), "TIMESTAMP '2026-01-03 11:00:00'", "2"),
        ("TIMESTAMPDIFF(HOUR, CAST(@x AS TIMESTAMP(6)), at_time) > 1", new DateTime(2026, 1, 2, 9, 0, 0), "TIMESTAMP '2026-01-02 09:00:00'", "2"),
        ("day >= @x", new DateOnly(2026, 1, 3), "DATE '2026-01-03'", "2"),
    ];

    /// <summary>The same where the host declares the parameter a DECIMAL, of more digits than what is beside it.</summary>
    private static readonly (string Where, decimal Value, int Precision, int Scale, string Keeps)[] Declared =
    [
        ("qty * @x > 3", 1.5m, 6, 2, "2"),
        ("qty + @x > 4", 1.5m, 6, 2, "2"),
        ("qty > @x", 2.4m, 6, 2, "2"),
        ("qty = @x", 1.5m, 6, 2, ""),
        ("score * @x > 3", 1.5m, 6, 2, "2"),
        ("price > @x", 1.505m, 6, 4, "2"),
        ("price < @x", 0.205m, 6, 4, "1"),
        ("price * @x = 0.02", 0.10m, 8, 6, "1"),
        ("ABS(@x) > 1 AND id = 1", -1.5m, 6, 2, "1"),
        ("price < @x", 12345678901234567890.123456m, 38, 6, "1,2"),
        ("price > @x", -0.000001m, 38, 6, "1,2"),
        ("price < @x", 99999999999999999999999999.99m, 38, 2, "1,2"),
    ];

    [Theory]
    [InlineData("native")]
    [InlineData("arrow")]
    [InlineData("driver")]
    [InlineData("plain")]
    public async Task A_parameter_answers_as_its_value_written_out(string reader)
    {
        await using var engine = await EngineAsync(reader);
        var wrong = new List<string>();
        foreach (var (where, value, written, keeps) in Cases)
        {
            await CompareAsync(engine, wrong, where, value, written, null, keeps);
        }

        foreach (var (where, value, precision, scale, keeps) in Declared)
        {
            await CompareAsync(
                engine, wrong, where, value, value.ToString(CultureInfo.InvariantCulture), ChalkType.Decimal(precision, scale), keeps);
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong:\n" + string.Join("\n", wrong));
    }

    /// <summary>A selected parameter comes back as it went in: every digit, and no fraction lost.</summary>
    [Theory]
    [InlineData("native")]
    [InlineData("arrow")]
    [InlineData("driver")]
    [InlineData("plain")]
    public async Task A_parameter_in_a_select_list_keeps_every_digit(string reader)
    {
        await using var engine = await EngineAsync(reader);
        var when = new DateTime(2026, 1, 3, 10, 0, 0, 123).AddTicks(4560);
        var query = await engine.PrepareAsync(
            "SELECT price + @x AS e, CASE WHEN id = 1 THEN @at ELSE at_time END AS t FROM db.deals WHERE id = 1");
        await using var result = await engine.ExecuteAsync(
            query, new Dictionary<string, object?> { ["x"] = 0.10m, ["at"] = when });
        var rows = new List<object?[]>();
        await foreach (var batch in result.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        var row = Assert.Single(rows);
        Assert.Equal(0.30m, row[0]);
        Assert.Equal(when, row[1]);
    }

    private static async Task CompareAsync(
        ChalkEngine engine, List<string> wrong, string where, object value, string written, ChalkType? declared, string keeps)
    {
        var parameter = await IdsAsync(engine, where, value, declared);
        var literal = await IdsAsync(engine, where.Replace("@x", written, StringComparison.Ordinal), null, null);
        if (parameter != keeps || literal != keeps)
        {
            wrong.Add($"{where} with {written}: [{parameter}] for [{keeps}], and written out [{literal}]");
        }
    }

    private static async Task<string> IdsAsync(ChalkEngine engine, string where, object? value, ChalkType? declared)
    {
        try
        {
            var query = await engine.PrepareAsync(
                $"SELECT id FROM db.deals WHERE {where} ORDER BY id",
                new PrepareOptions { ParameterTypes = declared is { } type ? [type] : null });
            await using var result = value is null
                ? await engine.ExecuteAsync(query)
                : await engine.ExecuteAsync(query, new Dictionary<string, object?> { ["x"] = value });
            var ids = new List<int>();
            await foreach (var batch in result.Batches)
            {
                using (batch)
                {
                    ids.AddRange(batch.ToRows().Select(row => (int)row[0]!));
                }
            }

            return string.Join(",", ids);
        }
        catch (ChalkException refusal)
        {
            return refusal.Message.ReplaceLineEndings(" ");
        }
    }

    private async Task<ChalkEngine> EngineAsync(string reader)
    {
        var builder = DuckDbSources.AddDuckDbSource("db", _file.ConnectionString, "db")
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables();
        builder = reader switch
        {
            // Without Chalk.Sources.DuckDb, as the guide says to register it.
            "plain" => new AdoSourceBuilder("db", DuckDBClientFactory.Instance, _file.ConnectionString, "db")
                .Dialect(DialectProfiles.DuckDb)
                .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                .DiscoverTables()
                .Provider(new AdoProviderTraits
                {
                    ConfigureParameter = (parameter, type) =>
                    {
                        if (parameter.Value is decimal)
                        {
                            parameter.DbType = DbType.Currency;
                        }
                        else if (parameter.Value is DateTime)
                        {
                            parameter.DbType = DbType.DateTime;
                        }
                    },
                }),
            "arrow" => builder.UseArrowReader(),
            "driver" => builder.Fetch(DbDataReaderFetch.Instance),
            _ => builder,
        };
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = $"duckdb-parameters-{reader}-{Guid.NewGuid():N}",
            Planner = _sidecar.CreatePlanner(),
            Sources = [builder.Build()],
        });
    }
}
