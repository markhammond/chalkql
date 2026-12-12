using System.Data.Common;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// A limit with an <c>ORDER BY</c> keeps its first rows by that order, whatever order the statement around it
/// asks for (F315): the rows a limit keeps are decided by the order they arrive in, and the planner asked the
/// limit's input for the outer statement's order instead, so <c>ORDER BY id FETCH FIRST 5</c> under
/// <c>ORDER BY id DESC</c> answered the last five rows. Over a SQLite database through ADO.NET, where it was
/// found, and over in-process rows clustered on the key.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class LimitOrderTests(SharedSidecar sidecar) : IDisposable
{
    private sealed record Order(int Id, int Amount);

    // The dearest five are 2, 4, 6, 8 and 9; the first five by key are 1 to 5.
    private static readonly Order[] Orders =
    [
        new(1, 10), new(2, 90), new(3, 20), new(4, 80), new(5, 30), new(6, 70), new(7, 40), new(8, 60), new(9, 50),
    ];

    private readonly List<DbConnection> _open = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Hosts => ["sqlite", "in-process"];

    /// <summary>The first five by key, reversed: five down to one, not nine down to five.</summary>
    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task The_first_rows_by_key_are_kept_when_reversed(string host)
    {
        await using var engine = await EngineAsync(host);

        Assert.Equal(
            [5, 4, 3, 2, 1],
            await IdsAsync(engine,
                "SELECT t.id FROM (SELECT id FROM orders ORDER BY id FETCH FIRST 5 ROWS ONLY) AS t ORDER BY t.id DESC"));
    }

    /// <summary>The last row after skipping the first three by key: nine, not the sixth from the top.</summary>
    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task The_rows_after_an_offset_by_key_are_kept_when_reversed(string host)
    {
        await using var engine = await EngineAsync(host);

        Assert.Equal(
            [9],
            await IdsAsync(engine,
                "SELECT t.id FROM (SELECT id FROM orders ORDER BY id OFFSET 3 ROWS) AS t "
                + "ORDER BY t.id DESC FETCH FIRST 1 ROWS ONLY"));
    }

    /// <summary>The five dearest, listed by key: two, four, six, eight and nine, not the first five keys.</summary>
    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task The_first_rows_by_another_column_are_kept_when_listed_by_key(string host)
    {
        await using var engine = await EngineAsync(host);

        Assert.Equal(
            [2, 4, 6, 8, 9],
            await IdsAsync(engine,
                "SELECT t.id FROM (SELECT id, amount FROM orders ORDER BY amount DESC FETCH FIRST 5 ROWS ONLY) AS t "
                + "ORDER BY t.id"));
    }

    public void Dispose()
    {
        foreach (var connection in _open)
        {
            connection.Dispose();
        }
    }

    private async Task<ChalkEngine> EngineAsync(string host)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        ISourceRuntime source = host switch
        {
            "sqlite" => Database(),
            "in-process" => new PocoSourceBuilder("db")
                .AddTable("orders", Orders, t => t.UniqueKey(o => o.Id).OrderedBy(o => o.Id))
                .Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(host), host, "no such host"),
        };
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    /// <summary>A private in-memory SQLite holding the orders under their primary key, discovered.</summary>
    private AdoSource Database()
    {
        var connectionString = $"Data Source=chalk-limit-order-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        DbConnection Connect() => new SqliteConnection(connectionString);

        var keepAlive = Connect();
        keepAlive.Open();
        _open.Add(keepAlive);

        using (var command = keepAlive.CreateCommand())
        {
            command.CommandText = "CREATE TABLE orders (id INTEGER NOT NULL PRIMARY KEY, amount INTEGER NOT NULL); "
                + "INSERT INTO orders VALUES " + string.Join(", ", Orders.Select(o => $"({o.Id}, {o.Amount})"));
            command.ExecuteNonQuery();
        }

        return new AdoSourceBuilder("db", Connect)
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables()
            .Build();
    }

    private static async Task<List<long>> IdsAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var ids = new List<long>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                ids.AddRange(batch.ToRows().Select(row => Convert.ToInt64(row[0])));
            }
        }

        return ids;
    }
}
