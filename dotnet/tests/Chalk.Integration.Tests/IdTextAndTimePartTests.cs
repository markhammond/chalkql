using Chalk.Catalog;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A UUID as text, and the hour, minute and second of a time of day: the same whichever source has them, and however
/// that source keeps or writes a UUID itself.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class IdTextAndTimePartTests(SharedSidecar sidecar, SharedPostgres postgres) : DealTables(sidecar, postgres, [Deal.Of(1, new DateTime(2026, 1, 31), 1)])
{
    private sealed record Visit(int Id, Guid? Ref, TimeOnly? Opened);

    // SQLite keeps the text it is given, here in upper case.
    private const string Table = "CREATE TABLE visits(id INTEGER NOT NULL, ref UUID, opened {0}); INSERT INTO visits VALUES "
        + "(1, '6F9619FF-8B86-D011-B42D-00C04FC964FF', '09:30:59.750000'), (2, '00000000-0000-0000-0000-0000000000AB', '00:00:00'), "
        + "(3, NULL, NULL), (4, 'FF000000-0000-0000-0000-000000000001', '23:59:59.999999')";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Statements => new()
    {
        {
            "SELECT id, CAST(ref AS VARCHAR) FROM visits ORDER BY id",
            "1|6f9619ff-8b86-d011-b42d-00c04fc964ff 2|00000000-0000-0000-0000-0000000000ab 3|null 4|ff000000-0000-0000-0000-000000000001"
        },
        { "SELECT id FROM visits WHERE CAST(ref AS VARCHAR) = '6f9619ff-8b86-d011-b42d-00c04fc964ff'", "1" },
        { "SELECT id FROM visits WHERE CAST(ref AS VARCHAR) LIKE '%ab'", "2" },
        { "SELECT CAST(ref AS VARCHAR(8)), COUNT(*) FROM visits GROUP BY CAST(ref AS VARCHAR(8)) ORDER BY 1", "00000000|1 6f9619ff|1 ff000000|1 null|1" },
        { "SELECT MAX('#' || CAST(ref AS VARCHAR)) FROM visits", "#ff000000-0000-0000-0000-000000000001" },
        {
            "SELECT id, EXTRACT(HOUR FROM opened), EXTRACT(MINUTE FROM opened), EXTRACT(SECOND FROM opened) FROM visits ORDER BY id",
            "1|9|30|59 2|0|0|0 3|null|null|null 4|23|59|59"
        },
        { "SELECT id FROM visits WHERE EXTRACT(HOUR FROM opened) = 9", "1" },
        { "SELECT EXTRACT(SECOND FROM opened), COUNT(*) FROM visits GROUP BY EXTRACT(SECOND FROM opened) ORDER BY 1", "0|1 59|2 null|1" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task They_are_the_same_wherever_they_are(string sql, string answer)
    {
        foreach (var row in Places)
        {
            var place = row.Data;
            using var held = new SqliteConnection("Data Source=visits;Mode=Memory;Cache=Shared");
            await using var engine = await EngineAsync(place, await SourceAsync(place, held));

            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await RowsAsync(engine, sql))}");
        }
    }

    /// <summary>A filter on the text is sent to the two databases that write it as ChalkQL does, and to no other.</summary>
    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("duckdb", true)]
    [InlineData("postgresql", true)]
    public async Task A_database_that_writes_an_id_otherwise_is_not_asked_to(string place, bool sent)
    {
        using var held = new SqliteConnection("Data Source=visits;Mode=Memory;Cache=Shared");
        await using var engine = await EngineAsync(place, await SourceAsync(place, held));

        var query = await SentAsync(engine, "SELECT id FROM visits WHERE CAST(ref AS VARCHAR) = '6f9619ff-8b86-d011-b42d-00c04fc964ff'");

        Assert.Equal(sent, query.Contains("6f9619ff", StringComparison.Ordinal));
    }

    private async Task<ISourceRuntime> SourceAsync(string place, SqliteConnection held)
    {
        switch (place)
        {
            case "postgresql":
                var connection = await PostgresDatabaseAsync();
                await using (var db = new NpgsqlConnection(connection))
                {
                    await db.OpenAsync(Ct);
                    await using var create = new NpgsqlCommand(Table.Replace("{0}", "TIME", StringComparison.Ordinal), db);
                    await create.ExecuteNonQueryAsync(Ct);
                }

                return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
                    .Dialect(DialectProfiles.PostgreSql).Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql)).DiscoverTables("public").Build();
            case "duckdb" or "duckdb-arrow":
                var file = "DataSource=" + await DuckFileAsync();
                await using (var db = new DuckDBConnection(file))
                {
                    await db.OpenAsync(Ct);
                    await using var create = db.CreateCommand();
                    create.CommandText = Table.Replace("{0}", "TIME", StringComparison.Ordinal);
                    await create.ExecuteNonQueryAsync(Ct);
                }

                var duck = DuckDbSources.AddDuckDbSource("db", file).Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb)).DiscoverTables();
                return (place == "duckdb-arrow" ? duck.UseArrowReader() : duck).Build();
            case "sqlite":
                await held.OpenAsync(Ct);
                await using (var create = held.CreateCommand())
                {
                    create.CommandText = Table.Replace("{0}", "TIME(6)", StringComparison.Ordinal);
                    await create.ExecuteNonQueryAsync(Ct);
                }

                return new AdoSourceBuilder("db", SqliteFactory.Instance, held.ConnectionString, "main")
                    .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite)).DiscoverTables().Build();
            default:
                return new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("visits", new Visit[]
                {
                    new(1, new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff"), new TimeOnly(9, 30, 59, 750)),
                    new(2, new Guid("00000000-0000-0000-0000-0000000000ab"), TimeOnly.MinValue),
                    new(3, null, null),
                    new(4, new Guid("ff000000-0000-0000-0000-000000000001"), new TimeOnly(23, 59, 59, 999, 999)),
                }).Build();
        }
    }
}
