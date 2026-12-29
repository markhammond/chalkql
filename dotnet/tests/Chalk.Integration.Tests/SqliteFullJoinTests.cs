using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// A <c>FULL JOIN</c> of two SQLite tables. SQLite makes it, and the rows found on one side only are there
/// from either side, whether or not a key may be NULL.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SqliteFullJoinTests(SharedSidecar sidecar)
{
    private const string Tables =
        """
        CREATE TABLE a (id INTEGER NOT NULL, day INTEGER NOT NULL, maybe INTEGER, owner TEXT NOT NULL);
        CREATE TABLE b (key INTEGER NOT NULL, day INTEGER NOT NULL, maybe INTEGER, name TEXT);
        INSERT INTO a VALUES (1, 1, 1, 'ann'), (2, 5, 2, 'ann'), (4, 9, NULL, 'bob');
        INSERT INTO b VALUES (2, 5, 2, 'p'), (3, 6, 3, 'q'), (4, 1, NULL, 'r');
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A join, and its rows in order of their text.</summary>
    public static TheoryData<string, string> Joins => new()
    {
        { "SELECT a.id, b.name FROM a FULL JOIN b ON a.id = b.key", "1| 2|p 4|r |q" },
        { "SELECT b.name, a.id FROM b FULL JOIN a ON a.id = b.key", "p|2 q| r|4 |1" },
        { "SELECT a.id, b.name FROM a FULL JOIN b ON a.maybe = b.maybe", "1| 2|p 4| |q |r" },
        { "SELECT a.id, b.name FROM a FULL JOIN b ON a.id = b.key AND a.day = b.day", "1| 2|p 4| |q |r" },
        { "SELECT a.id, b.name FROM a FULL JOIN b ON a.id = b.key AND a.day <= b.day", "1| 2|p 4| |q |r" },
        { "SELECT a.id, b.name FROM (SELECT id FROM a WHERE day > 1) a FULL JOIN (SELECT key, name FROM b WHERE day > 1) b ON a.id = b.key", "2|p 4| |q" },
        { "SELECT COUNT(*) AS n, COUNT(a.id) AS lefts, COUNT(b.key) AS rights FROM a FULL JOIN b ON a.id = b.key", "4|3|3" },
        { "SELECT a.id, b.name, c.name AS again FROM a FULL JOIN b ON a.id = b.key LEFT JOIN b c ON c.key = a.id", "1|| 2|p|p 4|r|r |q|" },
    };

    [Theory]
    [MemberData(nameof(Joins))]
    public async Task Every_row_of_either_side_is_there(string sql, string rows)
    {
        await using var world = await StartAsync();

        var prepared = await world.Engine.PrepareAsync(sql, new PrepareOptions(), Ct);

        Assert.Equal(rows, await RowsAsync(world.Engine, prepared));
        var sent = Assert.Single(PlanWalker.Rels(prepared.Plan.Root), rel => rel.RemoteQuery is not null).RemoteQuery.QueryText;
        Assert.Contains(" FULL JOIN ", sent, StringComparison.Ordinal);
    }

    /// <summary>ChalkQL's own join gives the same rows.</summary>
    [Theory]
    [MemberData(nameof(Joins))]
    public async Task ChalkQL_answers_the_same_with_nothing_sent(string sql, string rows)
    {
        await using var world = await StartAsync();

        var prepared = await world.Engine.PrepareAsync(sql, new PrepareOptions { Pushdown = PushdownLevel.None }, Ct);

        Assert.Equal(rows, await RowsAsync(world.Engine, prepared));
    }

    /// <summary>Under an access policy the rows are those of the tables the caller sees.</summary>
    [Fact]
    public async Task Every_row_the_caller_may_see_is_there()
    {
        await using var world = await StartAsync(new TableEntitlementDescriptor { RowPredicate = "owner = @ctx.me" });
        var caller = new RequestContext { Scalars = new Dictionary<string, object?> { ["me"] = "ann" } };

        var prepared = await world.Engine.WithEntitlements(new EntitlementsOptions())
            .PrepareAsync("SELECT a.id, b.name FROM a FULL JOIN b ON a.id = b.key", caller, new PrepareOptions(), Ct);

        Assert.Equal("1| 2|p |q |r", await RowsAsync(world.Engine, prepared.Query));
    }

    [Fact]
    public async Task Every_row_is_there_through_a_data_source()
    {
        await using var world = await StartAsync();
        await using var source = world.Engine.AsDataSource();
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var command = new ChalkCommand("SELECT a.id, b.name FROM a FULL JOIN b ON a.id = b.key", connection);

        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add($"{(await reader.IsDBNullAsync(0, Ct) ? "" : reader.GetInt32(0))}|{(await reader.IsDBNullAsync(1, Ct) ? "" : reader.GetString(1))}");
        }

        Assert.Equal("1| 2|p 4|r |q", string.Join(' ', rows.Order(StringComparer.Ordinal)));
    }

    private static async Task<string> RowsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        var rows = new List<string>();
        await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>?)null, ct: Ct);
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch)
                    .Select(row => string.Join('|', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))));
            }
        }

        return string.Join(' ', rows.Order(StringComparer.Ordinal));
    }

    private Task<World> StartAsync(TableEntitlementDescriptor? a = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return World.CreateAsync(sidecar, a);
    }

    private sealed class World(SqliteConnection database, ChalkEngine engine) : IAsyncDisposable
    {
        public ChalkEngine Engine => engine;

        public static async Task<World> CreateAsync(SharedSidecar sidecar, TableEntitlementDescriptor? a)
        {
            var text = $"Data Source=full-join-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var database = new SqliteConnection(text);
            try
            {
                await database.OpenAsync(Ct);
                await using (var create = database.CreateCommand())
                {
                    create.CommandText = Tables;
                    await create.ExecuteNonQueryAsync(Ct);
                }

                var source = new AdoSourceBuilder("db", () => new SqliteConnection(text), "main")
                    .Dialect(DialectProfiles.Sqlite)
                    .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
                    .DiscoverTables();
                return new World(
                    database,
                    await ChalkEngine.CreateAsync(
                        new ChalkEngineOptions
                        {
                            Sources = [(a is null ? source : source.Entitlement("a", a)).Build()],
                            Planner = sidecar.CreatePlanner(),
                        },
                        Ct));
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await engine.DisposeAsync();
            await database.DisposeAsync();
        }
    }
}
