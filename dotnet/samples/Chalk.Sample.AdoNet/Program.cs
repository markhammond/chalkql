using System.Data;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sources.Poco;
using Dapper;

namespace Chalk.Sample.AdoNet;

/// <summary>One day's rate for one currency, USD per one unit of it.</summary>
public sealed record UsdRate(string Currency, DateOnly Ts, double Rate);

/// <summary>
/// ChalkQL through ADO.NET: the engine as a data source, read with Dapper, with a plain reader and into
/// a <see cref="DataTable"/>. It starts its own planner, as the quickstart does.
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        var rates = new PocoSourceBuilder("mem")
            .AddTable("usd_rates", Rates(), t => t
                .OrderedBy(r => r.Ts).ThenBy(r => r.Currency)
                .UniqueKey(r => r.Ts, r => r.Currency))
            .Build();

        await using var sidecar = await PlannerProcess.StartAsync();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "ado-net",
            Sources = [rates],
            Planner = sidecar.CreatePlanner(),
        });

        // The engine is the data source's state: its sources, its planner and any policy. The data
        // source keeps each statement it prepares, so the same text runs again without planning.
        await using var dataSource = engine.AsDataSource();
        await using var connection = await dataSource.OpenConnectionAsync();

        // Dapper: rows mapped to a record, parameters from an anonymous object, a list it expands.
        var euro = (await connection.QueryAsync<UsdRate>(
            "SELECT currency, ts, rate FROM usd_rates WHERE currency IN @currencies AND ts >= @since ORDER BY ts",
            new { currencies = new[] { "EUR", "JPY" }, since = new DateOnly(2026, 1, 3) })).ToList();
        Console.WriteLine($"Dapper: {euro.Count} rates, first {euro[0]}");

        // A plain command and reader, the parameter typed from the column it is compared with.
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT currency, AVG(rate) AS mean FROM usd_rates WHERE ts < @until GROUP BY currency ORDER BY currency";
            command.Parameters.AddWithValue("until", new DateOnly(2026, 1, 4));
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                Console.WriteLine($"reader: {reader.GetString(0)} {reader.GetDouble(1):F4} ({reader.GetDataTypeName(1)})");
            }
        }

        // A DataTable, typed as ChalkQL reads each value.
        using var adapter = new ChalkDataAdapter("SELECT currency, ts, rate FROM usd_rates WHERE ts = DATE '2026-01-05'", connection);
        var table = new DataTable();
        adapter.Fill(table);
        Console.WriteLine($"DataTable: {table.Rows.Count} rows, ts is {table.Columns["ts"]!.DataType.Name}");

        Console.WriteLine($"statements kept: {dataSource.CachedStatements}");
        return 0;
    }

    private static List<UsdRate> Rates()
    {
        string[] currencies = ["EUR", "GBP", "JPY"];
        var rows = new List<UsdRate>();
        for (var day = 0; day < 5; day++)
        {
            for (var c = 0; c < currencies.Length; c++)
            {
                rows.Add(new UsdRate(currencies[c], new DateOnly(2026, 1, 1).AddDays(day), 1.0 + c * 0.25 + day * 0.01));
            }
        }

        return rows;
    }
}
