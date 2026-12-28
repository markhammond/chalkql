using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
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
/// Statements of five joins or more, whose order is chosen before the rest of the plan (D44). A table is joined
/// to a subquery that starts with the same table, or that holds one row of it, and each column is still read from
/// the side it was asked of (F568).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ManyJoinTests(SharedSidecar sidecar, SharedPostgres postgres) : IDisposable
{
    private static readonly Team[] Teams =
        [new(1, "acme", "red", 2), new(2, "acme", "blue", 3), new(3, "bolt", "grey", null), new(4, "bolt", null, 1), new(5, "acme", "green", 5)];

    private static readonly Member[] Members =
        [new(1, "bolt", "ann", 1), new(2, "acme", "bob", 1), new(3, "acme", null, 4), new(4, "cog", "dee", 3), new(6, "bolt", "eve", null)];

    /// <summary>Four joins more, so that the order is chosen beforehand. Members 1 to 4 have a team of their number.</summary>
    private const string FourMore =
        " JOIN members p ON p.id = l.id JOIN members q ON q.id = l.id JOIN members s ON s.id = l.id JOIN members t ON t.id = l.id";

    private readonly List<string> _files = [];
    private static int _databases;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Places => ["vectorised", "reference", "sqlite", "duckdb", "postgresql"];

    public static TheoryData<string, string> Statements => new()
    {
        // The first team, and every team of its company.
        {
            "SELECT l.id, r.id, r.name FROM (SELECT * FROM teams ORDER BY id LIMIT 1) l JOIN teams r ON r.company = l.company" + FourMore + " ORDER BY 2",
            "1|1|red 1|2|blue 1|5|green"
        },
        {
            "SELECT l.id, r.id, r.name FROM teams l JOIN teams r ON r.company = l.company" + FourMore + " WHERE l.id = 1 ORDER BY 2",
            "1|1|red 1|2|blue 1|5|green"
        },
        // A subquery that starts with the same table, and whose other columns come from another one.
        {
            "SELECT a.id, a.name, g.k, g.name FROM teams a JOIN (SELECT s.id AS k, m.name, m.lead, m.id AS c FROM teams s JOIN members m ON m.id > s.id) g ON g.k = a.id "
            + "JOIN members n ON n.id = a.id JOIN members x ON x.id = g.c JOIN members y ON y.id = g.c WHERE a.id > 1 AND g.c < 6 ORDER BY 1, 4",
            "2|blue|2|dee 2|blue|2| 3|grey|3|dee"
        },
        {
            "SELECT a.id, g.k, g.c FROM teams a JOIN (SELECT s.id AS k, m.id AS c FROM teams s JOIN members m ON m.lead <> s.id) g ON g.k = a.id "
            + "JOIN members n ON n.company = a.company JOIN members x ON x.id = g.c JOIN members y ON y.id = g.c WHERE n.id < 3 AND a.id > 2 ORDER BY 1, 3",
            "3|3|1 3|3|2 3|3|3 4|4|1 4|4|2 4|4|4 5|5|1 5|5|2 5|5|3 5|5|4"
        },
        // One whose other columns come from another row of the same table.
        {
            "SELECT a.id, a.name, b.id, c.id, d.id, e.id, g.id FROM teams a JOIN teams b ON b.id = a.id AND b.id >= a.id JOIN teams c ON c.id = a.lead JOIN teams d ON d.id = b.id "
            + "JOIN teams e ON e.lead = a.id JOIN (SELECT s.id AS id, m.id AS lead, s.company AS company, m.name AS name FROM members s LEFT JOIN teams m ON m.id = s.lead) g ON g.id = e.id WHERE g.id = 1",
            "2|blue|2|3|2|1|1"
        },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Each_column_is_read_from_the_side_it_was_asked_of(string sql, string answer)
    {
        List<string> answers = [];
        foreach (var place in Places)
        {
            await using var engine = await EngineAsync(place.Data);
            answers.Add($"{place.Data}: {await RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct))}");
        }

        Assert.Equal(Places.Select(place => $"{place.Data}: {answer}"), answers);
    }

    /// <summary>
    /// The same under a policy. A team's name is masked for the caller beyond the second team, and a member's lead
    /// may only be added up: neither is read in the place of a column they may see.
    /// </summary>
    [Fact]
    public async Task Each_column_keeps_its_own_rule()
    {
        await using var engine = await EngineAsync("sqlite", entitled: true);
        var context = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["most"] = 2 } };
        var prepared = await engine.WithEntitlements().PrepareAsync(
            "SELECT a.id, a.name, g.k, g.name, SUM(g.lead) FROM teams a JOIN (SELECT s.id AS k, m.name, m.lead, m.id AS c FROM teams s JOIN members m ON m.id > s.id) g ON g.k = a.id "
            + "JOIN members n ON n.id = a.id JOIN members x ON x.id = g.c JOIN members y ON y.id = g.c WHERE a.id > 1 AND g.c < 6 GROUP BY a.id, a.name, g.k, g.name ORDER BY 1, 5",
            context,
            ct: Ct);

        Assert.Equal("2|blue|2|dee|3 2|blue|2||4 3|*|3|dee|3", await RowsAsync(engine, prepared));
    }

    private static async Task<string> RowsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join('|', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))));
            }
        }

        return string.Join(' ', rows);
    }

    private async Task<ChalkEngine> EngineAsync(string place, bool entitled = false)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = $"many-joins-{place}-{entitled}",
                Sources = [await SourceAsync(place, entitled)],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            Ct);
    }

    private async Task<ISourceRuntime> SourceAsync(string place, bool entitled) => place switch
    {
        "sqlite" => await SqliteAsync(entitled),
        "duckdb" => await DuckAsync(),
        "postgresql" => await PostgresAsync(),
        _ => new PocoSourceBuilder("db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("teams", Teams, t => t.UniqueKey(x => x.Id))
            .AddTable("members", Members, t => t.UniqueKey(x => x.Id))
            .Build(),
    };

    private async Task<ISourceRuntime> SqliteAsync(bool entitled)
    {
        var connection = "Data Source=" + NewFile("db");
        await using (var db = new SqliteConnection(connection))
        {
            await db.OpenAsync(Ct);
            await using var create = db.CreateCommand();
            create.CommandText = Create;
            await create.ExecuteNonQueryAsync(Ct);
        }

        var source = new AdoSourceBuilder("db", SqliteFactory.Instance, connection)
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables();
        return entitled
            ? source
                .Entitlement("teams", new TableEntitlementDescriptor
                {
                    Columns = [new() { Column = 2, Mask = "'*'", Rules = [new() { When = "id <= @ctx.most", Then = Disclosure.Full }], Otherwise = Disclosure.Masked }],
                })
                .Entitlement("members", new TableEntitlementDescriptor
                {
                    Columns = [new() { Column = 3, AggregateOnlyFunctions = ["SUM"], MinGroupSize = 1, Otherwise = Disclosure.AggregateOnly }],
                })
                .Build()
            : source.Build();
    }

    private async Task<ISourceRuntime> DuckAsync()
    {
        var connection = "DataSource=" + NewFile("duckdb");
        await using (var db = new DuckDBConnection(connection))
        {
            await db.OpenAsync(Ct);
            await using var create = db.CreateCommand();
            create.CommandText = Create;
            await create.ExecuteNonQueryAsync(Ct);
        }

        return DuckDbSources.AddDuckDbSource("db", connection)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables()
            .Build();
    }

    private async Task<ISourceRuntime> PostgresAsync()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var connection = postgres.Fixture.CreateDatabase($"many_joins_{Environment.ProcessId}_{Interlocked.Increment(ref _databases)}") + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(Ct);
        await using var create = new NpgsqlCommand(Create, db);
        await create.ExecuteNonQueryAsync(Ct);
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }

    private static string Create =>
        "CREATE TABLE teams(id INTEGER NOT NULL PRIMARY KEY, company VARCHAR(9) NOT NULL, name VARCHAR(9), lead INTEGER);"
        + "CREATE TABLE members(id INTEGER NOT NULL PRIMARY KEY, company VARCHAR(9) NOT NULL, name VARCHAR(9), lead INTEGER);"
        + $"INSERT INTO teams VALUES {string.Join(", ", Teams.Select(t => Row(t.Id, t.Company, t.Name, t.Lead)))};"
        + $"INSERT INTO members VALUES {string.Join(", ", Members.Select(m => Row(m.Id, m.Company, m.Name, m.Lead)))};";

    private static string Row(int id, string company, string? name, int? lead) =>
        $"({id}, '{company}', {(name is null ? "NULL" : $"'{name}'")}, {lead?.ToString(CultureInfo.InvariantCulture) ?? "NULL"})";

    private string NewFile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-many-joins-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    public sealed record Team(int Id, string Company, string? Name, int? Lead);

    public sealed record Member(int Id, string Company, string? Name, int? Lead);
}
