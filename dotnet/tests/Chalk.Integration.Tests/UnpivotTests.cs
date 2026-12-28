using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>UNPIVOT</c>, which makes a row of each of several columns. The planner read it and then could not
/// write its plan, so every one was refused.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class UnpivotTests(SharedSidecar sidecar)
{
    private sealed record Lot(int Id, double? Qty, double Price);

    private static readonly Lot[] Rows = [new(1, 5, 1.5), new(2, null, 2.25), new(3, -7, 0)];

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Each_column_becomes_a_row_with_its_name(bool overDatabase, bool includeNulls)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "unpivot-" + overDatabase,
            Sources = [overDatabase ? Sqlite() : Poco()],
            Planner = sidecar.CreatePlanner(),
        });

        // The names are of different lengths, and neither is made as long as the other.
        var rows = await RowsAsync(
            engine,
            "SELECT id, kind, CHAR_LENGTH(kind), amount FROM (SELECT id, qty, price FROM lots) UNPIVOT "
                + (includeNulls ? "INCLUDE NULLS " : "") + "(amount FOR kind IN (qty, price)) ORDER BY id, kind DESC");

        Assert.Equal(
            Rows.SelectMany(r => new (int Id, string Kind, double? Amount)[] { (r.Id, "qty", r.Qty), (r.Id, "price", r.Price) })
                .Where(r => includeNulls || r.Amount is not null)
                .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Id}:{r.Kind}:{r.Kind.Length}:{r.Amount}")),
            rows);
    }

    private static async Task<List<string>> RowsAsync(ChalkEngine engine, string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join(":", row.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)))));
            }
        }

        return rows;
    }

    private static ISourceRuntime Poco() =>
        new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("lots", Rows).Build();

    private static ISourceRuntime Sqlite()
    {
        var connection = "Data Source=" + Path.Combine(Path.GetTempPath(), $"chalk_unpivot_{Guid.NewGuid():N}.sqlite");
        using (var db = new SqliteConnection(connection))
        {
            db.Open();
            using var create = db.CreateCommand();
            create.CommandText = "CREATE TABLE lots(id INTEGER NOT NULL PRIMARY KEY, qty REAL, price REAL NOT NULL);"
                + string.Concat(Rows.Select(r => string.Create(
                    CultureInfo.InvariantCulture, $"INSERT INTO lots VALUES ({r.Id}, {(r.Qty is { } q ? q.ToString("0.0", CultureInfo.InvariantCulture) : "NULL")}, {r.Price:0.0##});")));
            create.ExecuteNonQuery();
        }

        return new AdoSourceBuilder("db", SqliteFactory.Instance, connection)
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }
}
