using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// A statement that keeps the rows where a column is NULL, over an expression that has something else to
/// say then: <c>COALESCE(b, a) &lt; 2 … WHERE b IS NULL</c>. The planner worked out <c>NULL &lt; 2</c> with
/// the NULL read as 0, so a <c>CASE</c> took the wrong branch, and a policy's rule that did not hold
/// disclosed its column.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConstantNullTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Account(int Id, int? Parent, int? Level, string Number, string? Phone);

    private static readonly Account[] Accounts =
    [
        new(1, null, null, "n1", "p1"),
        new(2, null, 0, "n2", "p2"),
        new(3, null, 3, "n3", "p3"),
        new(4, 1, 3, "n4", "p4"),
        new(5, 3, 1, "n5", null),
    ];

    private readonly PeopleSources _people = new(sidecar, postgres);
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"chalk-nulls-{Guid.NewGuid():N}.db");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Sources => PeopleSources.All;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _people.DisposeAsync();
        File.Delete(_file);
    }

    /// <summary>The seventh of the people has a NULL for everything but its number.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task An_ordinary_statement_reads_the_other_value(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (value, expected) in new[]
        {
            ("CASE WHEN COALESCE(qty, id) < 5 THEN 1 ELSE 2 END", 2),
            ("CASE WHEN COALESCE(qty, id) = 0 THEN 1 ELSE 2 END", 2),
            ("CASE WHEN COALESCE(qty, id) <= 6 THEN 1 WHEN COALESCE(qty, id) = 7 THEN 3 ELSE 2 END", 3),
            ("CASE WHEN COALESCE(qty, NULL, id) < 5 THEN 1 ELSE 2 END", 2),
            ("CASE WHEN COALESCE(qty, id) > 5 THEN 1 ELSE 2 END", 1),
            ("CASE WHEN COALESCE(qty, NULLIF(id, 7)) < 5 THEN 1 ELSE 2 END", 2),
        })
        {
            foreach (var from in new[] { "db.people", $"(SELECT DISTINCT id, qty, {value} AS v FROM db.people) p" })
            {
                var statement = await engine.PrepareAsync(
                    $"SELECT {(from == "db.people" ? value : "v")} FROM {from} WHERE qty IS NULL", ct: Ct);

                var row = Assert.Single(await PeopleSources.RowsAsync(engine, statement));
                Assert.Equal((value, from, expected), (value, from, Convert.ToInt32(row[0], CultureInfo.InvariantCulture)));
            }
        }
    }

    /// <summary>
    /// A number may be read where the account's parent, or its own level without one, is below 2, and is
    /// masked at level 3. Through ADO.NET, with one plan for every caller and with the caller's own.
    /// </summary>
    [Theory]
    [InlineData("poco")]
    [InlineData("sqlite")]
    public async Task A_rule_that_does_not_hold_discloses_nothing(string source)
    {
        await using var engine = await EngineAsync(source);
        await using var connections = engine.AsDataSource();
        var caller = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["low"] = 2 } };
        foreach (var ownPlan in new[] { false, true })
        {
            await using var connection = connections.CreateConnection();
            (connection.Context, connection.PreparedFor) = (caller, ownPlan ? caller : null);
            await connection.OpenAsync(Ct);

            Assert.Equal("1:: 2:n2:p2 3:*:*", await ReadAsync(connection, "WHERE parent IS NULL"));
            Assert.Equal("1:: 2:n2:p2 3:*:* 4:n4:p4 5:*:*", await ReadAsync(connection, string.Empty));
            Assert.Equal("1::", await ReadAsync(connection, "WHERE parent IS NULL AND level IS NULL"));
            Assert.Equal("3:*:*", await ReadAsync(connection, "WHERE parent IS NULL AND level = 3"));
        }
    }

    private static async Task<string> ReadAsync(DbConnection connection, string where)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id, number, phone FROM accounts {where} ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        List<string> rows = [];
        while (await reader.ReadAsync(Ct))
        {
            rows.Add($"{reader.GetInt32(0)}:{(reader.IsDBNull(1) ? "" : reader.GetString(1))}:{(reader.IsDBNull(2) ? "" : reader.GetString(2))}");
        }

        return string.Join(" ", rows);
    }

    private async Task<ChalkEngine> EngineAsync(string source)
    {
        ColumnEntitlementDescriptor Rule(int column) => new()
        {
            Column = column,
            Rules =
            [
                new() { When = "COALESCE(parent, level) < @ctx.low", Then = Disclosure.Full },
                new() { When = "COALESCE(parent, level) = 3", Then = Disclosure.Masked },
            ],
            Otherwise = Disclosure.None,
            Mask = "'*'",
        };
        var policy = new TableEntitlementDescriptor { Columns = [Rule(3), Rule(4)] };
        ISourceRuntime runtime;
        if (source == "sqlite")
        {
            var text = $"Data Source={_file};Pooling=false";
            await using (var connection = new SqliteConnection(text))
            {
                await connection.OpenAsync(Ct);
                await using var create = connection.CreateCommand();
                create.CommandText = "CREATE TABLE accounts(id INTEGER NOT NULL PRIMARY KEY, parent INTEGER, level INTEGER, number VARCHAR(9) NOT NULL, phone VARCHAR(9));"
                    + "INSERT INTO accounts VALUES (1, NULL, NULL, 'n1', 'p1'), (2, NULL, 0, 'n2', 'p2'), (3, NULL, 3, 'n3', 'p3'), (4, 1, 3, 'n4', 'p4'), (5, 3, 1, 'n5', NULL);";
                await create.ExecuteNonQueryAsync(Ct);
            }

            runtime = new AdoSourceBuilder("db", SqliteFactory.Instance, text, "main")
                .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
                .DiscoverTables().Entitlement("accounts", policy).Build();
        }
        else
        {
            runtime = new PocoSourceBuilder("db", "main").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("accounts", Accounts, t => t.UniqueKey(a => a.Id).Entitlement(policy)).Build();
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "nulls-" + source, Sources = [runtime], Planner = sidecar.CreatePlanner() }, Ct);
    }
}
