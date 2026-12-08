using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// ChalkQL through ADO.NET over databases (design 83 §5, D379): a provider reads through ChalkQL from a
/// provider. SQLite and DuckDB sit behind ChalkQL's ADO.NET source, a statement's parameters reach the
/// SQL ChalkQL sends them, and a database table joins an in-process one.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetDatabaseTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A SQLite table read through ChalkQL's data source, with a named parameter.</summary>
    [Fact]
    public async Task A_command_reads_a_SQLite_table_through_ChalkQL()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (source, keepAlive) = Sqlite();
        await using var _ = keepAlive;
        await using var engine = await EngineAsync(source);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT id, symbol, qty FROM fills WHERE symbol = @symbol AND qty >= @least ORDER BY id", connection);
        command.Parameters.AddWithValue("symbol", "EUR");
        command.Parameters.AddWithValue("least", 300L);

        var rows = new List<(int, string, long)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2)));
        }

        Assert.Equal([(3, "EUR", 300L), (6, "EUR", 600L)], rows);
    }

    /// <summary>A SQLite table and an in-process one, joined in one command.</summary>
    [Fact]
    public async Task A_command_joins_a_database_table_to_an_in_process_one()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (source, keepAlive) = Sqlite();
        await using var _ = keepAlive;
        var desk = new Chalk.Sources.Poco.PocoSourceBuilder("desk")
            .AddTable("trades", AdoNetDesk.Trades(6), t => t.UniqueKey(x => x.Id))
            .Build();
        await using var engine = await EngineAsync(source, desk);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT t.Id, t.Symbol, f.qty FROM main.trades AS t JOIN db.fills AS f ON f.id = t.Id WHERE t.Live ORDER BY t.Id",
            connection);

        var rows = new List<string>();
        await using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add($"{reader.GetInt32(0)}|{reader.GetString(1)}|{reader.GetInt64(2)}");
        }

        Assert.Equal(["2|GBP|200", "4|JPY|400", "6|EUR|600"], rows);
    }

    /// <summary>A DuckDB table read through ChalkQL's data source, its decimals and dates typed exactly.</summary>
    [Fact]
    public async Task A_command_reads_a_DuckDB_table_through_ChalkQL()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        using var file = DuckDbFile.Create("ado-net");
        await using (var setup = new DuckDBConnection(file.ConnectionString))
        {
            setup.Open();
            await using var create = setup.CreateCommand();
            create.CommandText =
                "CREATE TABLE prices (id INTEGER NOT NULL, day DATE NOT NULL, price DECIMAL(10, 2) NOT NULL);"
                + "INSERT INTO prices VALUES (1, DATE '2026-12-01', 10.25), (2, DATE '2026-12-02', 11.50), (3, DATE '2026-12-03', 9.75);";
            create.ExecuteNonQuery();
        }

        var source = new AdoSourceBuilder("duck", () => new DuckDBConnection(file.ConnectionString), "duck")
            .Dialect(DialectProfiles.DuckDb)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables()
            .Build();
        await using var engine = await EngineAsync(source);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT id, day, price FROM prices WHERE day >= @from ORDER BY id", connection);
        command.Parameters.AddWithValue("from", new DateOnly(2026, 12, 2));

        await using var reader = command.ExecuteReader();
        Assert.Equal(typeof(DateOnly), reader.GetFieldType(1));
        Assert.Equal("DECIMAL(10, 2)", reader.GetDataTypeName(2));
        var rows = new List<(int, DateOnly, decimal)>();
        while (reader.Read())
        {
            rows.Add((reader.GetInt32(0), reader.GetFieldValue<DateOnly>(1), reader.GetDecimal(2)));
        }

        Assert.Equal([(2, new DateOnly(2026, 12, 2), 11.50m), (3, new DateOnly(2026, 12, 3), 9.75m)], rows);
    }

    private async Task<ChalkEngine> EngineAsync(params Chalk.Sources.ISourceRuntime[] sources) =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = sources, Planner = sidecar.CreatePlanner() }, Ct);

    /// <summary>A private in-memory SQLite with one table of six fills.</summary>
    internal static (AdoSource Source, DbConnection KeepAlive) Sqlite()
    {
        var connectionString = $"Data Source=chalk-ado-net-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        DbConnection Connect() => new SqliteConnection(connectionString);

        var keepAlive = Connect();
        keepAlive.Open();
        using (var command = keepAlive.CreateCommand())
        {
            command.CommandText =
                "CREATE TABLE fills (id INTEGER NOT NULL, symbol TEXT NOT NULL, qty INTEGER NOT NULL);"
                + "INSERT INTO fills VALUES (1, 'JPY', 100), (2, 'GBP', 200), (3, 'EUR', 300),"
                + " (4, 'JPY', 400), (5, 'GBP', 500), (6, 'EUR', 600);";
            command.ExecuteNonQuery();
        }

        var source = new AdoSourceBuilder("db", Connect, "db")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
        return (source, keepAlive);
    }
}
