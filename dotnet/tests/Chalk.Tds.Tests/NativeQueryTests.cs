using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources.Ado;
using Microsoft.Data.Sqlite;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Queries in the database's own SQL, registered as tables, behind the endpoint: one with no arguments is
/// listed and read as a table, and one with arguments is called, and is in no list of tables.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class NativeQueryTests(SharedSidecar sidecar) : IAsyncDisposable
{
    private const string Script =
        """
        CREATE TABLE trades(id INTEGER NOT NULL PRIMARY KEY, desk VARCHAR(10) NOT NULL, qty INTEGER NOT NULL);
        INSERT INTO trades VALUES (1, 'FX', 10), (2, 'FX', 20), (3, 'RATES', 30), (4, 'RATES', 40);
        """;

    private readonly string _database = $"Data Source=chalk-tds-native-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _held;

    public async ValueTask DisposeAsync()
    {
        if (_held is not null)
        {
            await _held.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("SELECT id FROM largest ORDER BY id", "2 4")]
    [InlineData("SELECT TOP 1 id FROM [main].[largest] WHERE desk = N'RATES'", "4")]
    [InlineData("SELECT id FROM above(@P0) ORDER BY id", "3 4")]
    [InlineData("SELECT TOP 1 a.id FROM above(@P0) AS a JOIN trades t ON t.id = a.id ORDER BY a.id DESC", "4")]
    [InlineData("SELECT id FROM above(35)", "4")]
    public async Task A_native_query_is_read(string sql, string expected)
    {
        await using var engine = await EngineAsync(policy: false);
        await using var host = await TdsHost.StartAsync(engine);

        Assert.Equal(expected, string.Join(' ', (await host.QueryAsync(sql, ("@P0", 20))).Select(r => r[0])));
    }

    [Fact]
    public async Task One_that_takes_arguments_is_in_no_list_of_tables()
    {
        await using var engine = await EngineAsync(policy: false);
        await using var host = await TdsHost.StartAsync(engine);

        Assert.Equal(["largest", "mine", "trades"], (await host.QueryAsync("EXEC sp_tables")).Select(r => r[2]));
        Assert.Empty(await host.QueryAsync("EXEC sp_columns_100 'above'"));
        Assert.Equal(["id", "desk", "qty"], (await host.QueryAsync("EXEC sp_columns_100 'largest'")).Select(r => r[3]));
    }

    /// <summary>Under a policy each table is asked for as the caller, and one that cannot be read by its name must not fail the list.</summary>
    [Fact]
    public async Task Under_a_policy_the_list_has_what_the_caller_can_read()
    {
        await using var engine = await EngineAsync(policy: true);
        await using var host = await TdsHost.StartAsync(engine.WithEntitlements(), Login);

        await using (var trader = await host.OpenAsync("trader"))
        {
            Assert.Equal(["largest", "mine", "trades"], (await TdsHost.QueryAsync(trader, "EXEC sp_tables")).Select(r => r[2]));
            Assert.Equal([3, 4], (await TdsHost.QueryAsync(trader, "SELECT id FROM mine ORDER BY id")).Select(r => r[0]));
            Assert.Equal([3, 4], (await TdsHost.QueryAsync(trader, "SELECT id FROM above(5) WHERE desk = 'RATES' ORDER BY id")).Select(r => r[0]));
        }

        // A caller whose context has no desks can read neither what is filtered by them nor the table under the policy.
        await using var guest = await host.OpenAsync("guest");
        Assert.Equal(["largest"], (await TdsHost.QueryAsync(guest, "EXEC sp_tables")).Select(r => r[2]));
    }

    /// <summary>SQL Server's own tables tell of the same ones, with a policy and without.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_system_tables_have_the_same_list(bool policy)
    {
        await using var engine = await EngineAsync(policy);
        await using var host = policy
            ? await TdsHost.StartAsync(engine.WithEntitlements(), Login, new ChalkDataSourceOptions(), systemTables: true)
            : await TdsHost.StartWithSystemTablesAsync(engine, Login);
        await using var trader = await host.OpenAsync("trader");

        Assert.Equal(["largest", "mine", "trades"], (await TdsHost.QueryAsync(trader, "SELECT name FROM sys.tables ORDER BY name")).Select(r => r[0]));
        Assert.Equal(
            ["id", "desk", "qty"],
            (await TdsHost.QueryAsync(trader, "SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID('main.largest') ORDER BY c.column_id")).Select(r => r[0]));
        Assert.Null(Assert.Single(await TdsHost.QueryAsync(trader, "SELECT OBJECT_ID('main.above')"))[0]);
        Assert.Empty(await TdsHost.QueryAsync(trader, "SELECT * FROM sys.all_objects WHERE name = 'above'"));
    }

    /// <summary>The trader has a desk; every other caller has a name and no desks.</summary>
    private static TdsLoginResult Login(TdsLoginAttempt attempt) => TdsLoginResult.Accept(
        attempt.UserName,
        attempt.UserName == "trader"
            ? new RequestContext { Lists = new Dictionary<string, ContextRelation>(StringComparer.Ordinal) { ["desks"] = ContextRelation.Of("desk", "RATES") } }
            : new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["user"] = attempt.UserName } });

    private async Task<ChalkEngine> EngineAsync(bool policy)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        _held = new SqliteConnection(_database);
        await _held.OpenAsync(Ct);
        await using (var create = _held.CreateCommand())
        {
            create.CommandText = Script;
            await create.ExecuteNonQueryAsync(Ct);
        }

        var source = new AdoSourceBuilder("db", () => new SqliteConnection(_database))
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .AddNativeQuery("largest", "SELECT id, desk, qty FROM trades t WHERE qty = (SELECT MAX(qty) FROM trades o WHERE o.desk = t.desk)", t => t.Public())
            .AddNativeQuery("above", "SELECT id, desk, qty FROM trades WHERE qty > @least", t => t.Parameter("least", ChalkType.Int32()).Public())
            .AddNativeQuery("mine", "SELECT id, desk, qty FROM trades WHERE desk IN (@ctx.desks)", t => t.ContextList("desks", ChalkType.String()).Public());
        if (policy)
        {
            source.Entitlement("trades", new TableEntitlementDescriptor { RowPredicate = "desk IN (@ctx.desks)" });
        }

        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source.Build()], Planner = sidecar.CreatePlanner() }, Ct);
    }
}
