using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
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
/// A policy's row condition that works something out: arithmetic on constants and on the caller's
/// values, a function of one, <c>COALESCE</c>, <c>CASE</c>, a flag of a set. The planner writes such a
/// condition more simply in the plan, and its check that the condition is still there refused the
/// statement. Here each gives the rows it says, whatever else the statement asks for.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PolicyConditionTests(SharedSidecar sidecar, SharedPostgres postgres) : IDisposable
{
    public sealed record Note(int Id, int? OrgId, int? Flags, string? Text, DateOnly? Day);

    private static readonly Note[] Notes =
    [
        new(1, 3, 1, "acme", new DateOnly(2026, 1, 1)),
        new(2, 3, 4, "ACME", new DateOnly(2026, 1, 5)),
        new(3, 2, 5, "beta", new DateOnly(2026, 1, 9)),
        new(4, null, 0, null, new DateOnly(2026, 1, 20)),
        new(5, 3, 7, "gamma", null),
        new(6, 1, null, "acme", new DateOnly(2026, 2, 1)),
    ];

    private const string Table =
        "CREATE TABLE notes(id INTEGER NOT NULL PRIMARY KEY, org_id INTEGER, flags INTEGER, text VARCHAR(20), day DATE);"
        + "INSERT INTO notes VALUES (1, 3, 1, 'acme', '2026-01-01'), (2, 3, 4, 'ACME', '2026-01-05'), (3, 2, 5, 'beta', '2026-01-09'),"
        + " (4, NULL, 0, NULL, '2026-01-20'), (5, 3, 7, 'gamma', NULL), (6, 1, NULL, 'acme', '2026-02-01');";

    /// <summary>
    /// Each condition, and the rows a caller with a limit of 2, the tenant <c>acme</c> and the flag 4 may
    /// see; the last column is for a caller with 4, <c>beta</c> and 1.
    /// </summary>
    private static readonly (string Condition, string First, string Second)[] Conditions =
    [
        ("id < 1 + 3", "1 2 3", "1 2 3"),
        ("id < @ctx.most + 2", "1 2 3", "1 2 3 4 5"),
        ("@ctx.most + 1 > 3", "", "1 2 3 4 5 6"),
        ("text = UPPER(@ctx.tenant)", "2", ""),
        ("UPPER(text) = UPPER(@ctx.tenant)", "1 2 6", "3"),
        ("text = 'be' || 'ta' OR id IN (1 + 1, 2 + 3)", "2 3 5", "2 3 5"),
        ("COALESCE(org_id, 3) = 3", "1 2 4 5", "1 2 4 5"),
        ("COALESCE(org_id, @ctx.most) = 2", "3 4", "3"),
        ("id < CASE WHEN org_id = 3 THEN @ctx.most + 1 ELSE 10 END", "1 2 3 4 6", "1 2 3 4 6"),
        ("CASE WHEN org_id = 3 THEN id < 2 ELSE id > 3 END", "1 4 6", "1 4 6"),
        ("id BETWEEN 1 + 1 AND 2 * @ctx.most", "2 3 4", "2 3 4 5 6"),
        ("day > DATE '2026-01-08' - INTERVAL '4' DAY", "2 3 4 6", "2 3 4 6"),
        ("MOD(flags / (2 * 2), 2) = 1", "2 3 5", "2 3 5"),
        ("MOD(flags / @ctx.flag, 2) = 1", "2 3 5", "1 3 5"),
        ("NOT (id < 10 - 7)", "3 4 5 6", "3 4 5 6"),
        ("BITAND(flags, @ctx.flag) <> 0", "2 3 5", "1 3 5"),
        ("BITAND(@ctx.flag, 4) = 4", "1 2 3 4 5 6", ""),
        ("org_id = 3 OR BITAND(@ctx.flag, 4) = 4", "1 2 3 4 5 6", "1 2 5"),
        ("BITAND(flags, BITNOT(@ctx.flag)) = 0", "2 4", "1 4"),
        ("BITAND(BITOR(@ctx.flag, 2), 6) = 6", "1 2 3 4 5 6", ""),
        ("BITAND(flags, 2 * 2) = BITXOR(5, 1)", "2 3 5", "2 3 5"),
    ];

    /// <summary>What a statement asks on top, and which of the visible rows it keeps.</summary>
    private static readonly (string Sql, Func<Note, bool> Keeps)[] Statements =
    [
        ("SELECT id FROM notes", _ => true),
        ("SELECT id FROM notes WHERE org_id = 3", n => n.OrgId == 3),
        ("SELECT id FROM notes WHERE org_id = 3 AND text = 'acme'", n => n is { OrgId: 3, Text: "acme" }),
        ("SELECT id FROM notes WHERE org_id IS NULL", n => n.OrgId is null),
        ("SELECT id FROM notes WHERE flags IS NULL OR id < 1 + 1", n => n.Flags is null || n.Id < 2),
        ("SELECT n.id FROM notes n JOIN notes m ON m.id = n.id AND m.org_id = 3", n => n.OrgId == 3),
        ("SELECT id FROM (SELECT id, COUNT(*) AS c FROM notes GROUP BY id) t WHERE c = 1", _ => true),
        ("SELECT id FROM notes WHERE id IN (SELECT id FROM notes WHERE day IS NOT NULL)", n => n.Day is not null),
    ];

    private readonly List<string> _files = [];
    private static int _databases;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _files.ForEach(File.Delete);

    [Theory]
    [InlineData("poco")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task A_condition_that_works_something_out_gives_its_rows(string place)
    {
        Skip(place);
        var database = await DatabaseAsync(place);
        List<string> wrong = [];
        foreach (var (condition, first, second) in Conditions)
        {
            await using var engine = await EngineAsync(place, database, condition);
            var entitled = engine.WithEntitlements();
            foreach (var (sql, keeps) in Statements)
            {
                var shared = await entitled.PrepareAsync(sql, Caller(2, "acme", 4).Shape(), ct: Ct);
                foreach (var (caller, sees) in new[] { (Caller(2, "acme", 4), first), (Caller(4, "beta", 1), second) })
                {
                    var expected = string.Join(" ", sees.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(id => Notes[int.Parse(id) - 1]).Where(keeps).Select(n => n.Id));
                    var own = await entitled.PrepareAsync(sql, caller, ct: Ct);
                    var byOwn = await IdsAsync(await engine.ExecuteAsync(own.Query, ct: Ct));
                    var byShared = await IdsAsync(await engine.ExecuteAsync(shared.Query, caller, ct: Ct));
                    if (byOwn != expected || byShared != expected)
                    {
                        wrong.Add($"{condition} | {sql}: expected '{expected}', own plan '{byOwn}', shared plan '{byShared}'");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// The same conditions in a column's rule: its value where the condition holds, and NULL elsewhere.
    /// Alone, and beside the same row condition, under which the rule always holds.
    /// </summary>
    [Theory]
    [InlineData("poco")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task A_rule_that_works_something_out_discloses_its_rows(string place)
    {
        Skip(place);
        var database = await DatabaseAsync(place);
        List<string> wrong = [];
        foreach (var (condition, first, second) in Conditions.Append(("@ctx.most * 2 = 4", "1 2 3 4 5 6", "")))
        {
            foreach (var row in new[] { string.Empty, condition })
            {
                await using var engine = await EngineAsync(place, database, row, rule: condition);
                var entitled = engine.WithEntitlements();
                foreach (var where in new[] { string.Empty, " WHERE org_id = 3", " WHERE org_id IS NULL" })
                {
                    var sql = "SELECT id, text FROM notes" + where;
                    var shared = await entitled.PrepareAsync(sql, Caller(2, "acme", 4).Shape(), ct: Ct);
                    foreach (var (caller, sees) in new[] { (Caller(2, "acme", 4), first), (Caller(4, "beta", 1), second) })
                    {
                        var held = sees.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
                        var expected = string.Join(" ", Notes
                            .Where(n => row.Length == 0 || held.Contains(n.Id))
                            .Where(n => where.Length == 0 || (where.EndsWith('3') ? n.OrgId == 3 : n.OrgId is null))
                            .Select(n => $"{n.Id}:{(held.Contains(n.Id) ? n.Text : null)}"));
                        var own = await entitled.PrepareAsync(sql, caller, ct: Ct);
                        var byOwn = await TextsAsync(await engine.ExecuteAsync(own.Query, ct: Ct));
                        var byShared = await TextsAsync(await engine.ExecuteAsync(shared.Query, caller, ct: Ct));
                        if (byOwn != expected || byShared != expected)
                        {
                            wrong.Add($"{condition} | {(row.Length == 0 ? "every row" : "its rows")} | {sql}: expected '{expected}', own plan '{byOwn}', shared plan '{byShared}'");
                        }
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Through ADO.NET, each connection's caller is given the rows its own values allow.</summary>
    [Fact]
    public async Task Each_connection_reads_what_its_callers_values_allow()
    {
        Skip("sqlite");
        await using var engine = await EngineAsync("sqlite", await DatabaseAsync("sqlite"), "MOD(flags / @ctx.flag, 2) = 1 AND id < @ctx.most + 2");
        await using var source = engine.AsDataSource();

        async Task<string> ReadAsync(RequestContext caller, bool ownPlan)
        {
            await using var connection = source.CreateConnection();
            connection.Context = caller;
            connection.PreparedFor = ownPlan ? caller : null;
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM notes ORDER BY id";
            await using var reader = await command.ExecuteReaderAsync(Ct);
            List<int> ids = [];
            while (await reader.ReadAsync(Ct))
            {
                ids.Add(reader.GetInt32(0));
            }

            return string.Join(" ", ids);
        }

        foreach (var ownPlan in (bool[])[false, true])
        {
            Assert.Equal("2 3", await ReadAsync(Caller(2, "acme", 4), ownPlan));
            Assert.Equal("1 3 5", await ReadAsync(Caller(4, "acme", 1), ownPlan));
        }
    }

    private static RequestContext Caller(int most, string tenant, int flag) => new()
    {
        Scalars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["most"] = most, ["tenant"] = tenant, ["flag"] = flag,
        },
    };

    private static async Task<string> TextsAsync(QueryExecution execution)
    {
        await using (execution)
        {
            List<string> rows = [];
            await foreach (var batch in execution.Batches.WithCancellation(Ct))
            {
                using (batch)
                {
                    rows.AddRange(batch.ToRows().Select(row => $"{row[0]}:{row[1]}"));
                }
            }

            return string.Join(" ", rows.Order(StringComparer.Ordinal));
        }
    }

    private static async Task<string> IdsAsync(QueryExecution execution)
    {
        await using (execution)
        {
            List<int> ids = [];
            await foreach (var batch in execution.Batches.WithCancellation(Ct))
            {
                using (batch)
                {
                    ids.AddRange(batch.ToRows().Select(row => Convert.ToInt32(row[0])));
                }
            }

            return string.Join(" ", ids.Order());
        }
    }

    private void Skip(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        if (place == "postgresql")
        {
            Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        }
    }

    /// <summary>Writes the table into a database of its own, and gives its connection string.</summary>
    private async Task<string> DatabaseAsync(string place)
    {
        var (connection, database) = place switch
        {
            "sqlite" => ("Data Source=" + NewFile(place) + ";Pooling=false", (System.Data.Common.DbConnection)new SqliteConnection()),
            "duckdb" => ("DataSource=" + NewFile(place), new DuckDBConnection()),
            "postgresql" => (
                postgres.Fixture.CreateDatabase($"conditions_{Environment.ProcessId}_{Interlocked.Increment(ref _databases)}") + ";Pooling=false",
                new NpgsqlConnection()),
            _ => (string.Empty, null!),
        };
        if (database is null)
        {
            return connection;
        }

        await using (database)
        {
            database.ConnectionString = connection;
            await database.OpenAsync(Ct);
            await using var create = database.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync(Ct);
        }

        return connection;
    }

    private string NewFile(string place)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-conditions-{Guid.NewGuid():N}.{place}");
        _files.Add(path);
        return path;
    }

    private async Task<ChalkEngine> EngineAsync(string place, string database, string condition, string? rule = null)
    {
        var policy = new TableEntitlementDescriptor
        {
            RowPredicate = condition,
            Columns = rule is null
                ? []
                : [new() { Column = 3, Rules = [new() { When = rule, Then = Disclosure.Full }], Otherwise = Disclosure.None }],
        };
        AdoSourceBuilder Ado(AdoSourceBuilder builder, DialectProfileDescriptor profile) =>
            builder.Dialect(profile).Capabilities(AdoCapabilities.For(profile)).DiscoverTables().Entitlement("notes", policy);
        ISourceRuntime source = place switch
        {
            "sqlite" => Ado(new AdoSourceBuilder("db", SqliteFactory.Instance, database, "main"), DialectProfiles.Sqlite).Build(),
            "duckdb" => Ado(DuckDbSources.AddDuckDbSource("db", database, "main"), DialectProfiles.DuckDb).Build(),
            "postgresql" => Ado(new AdoSourceBuilder("db", NpgsqlFactory.Instance, database, "public"), DialectProfiles.PostgreSql).Build(),
            _ => new PocoSourceBuilder("db", "main").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("notes", Notes, t => t.UniqueKey(n => n.Id).Entitlement(policy)).Build(),
        };
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "conditions-" + place, Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }
}
