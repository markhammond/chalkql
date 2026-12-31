using System.Text.RegularExpressions;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// Where NULL comes in a statement's order: last when ascending and first when descending, or where NULLS FIRST or
/// NULLS LAST puts it, over every source. MySQL and SQL Server have no such clause, and are sent another way to say
/// it, which SQLite and DuckDB can run in their place.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class NullOrderTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Lot(int Id, int? Qty, int Side);

    private static readonly Lot[] Lots = [new(1, 5, 1), new(2, null, 2), new(3, 9, 1), new(4, null, 1), new(5, 7, 2)];

    private const string Table =
        "CREATE TABLE lots(id INTEGER NOT NULL, qty INTEGER, side INTEGER NOT NULL); "
        + "INSERT INTO lots VALUES (1, 5, 1), (2, NULL, 2), (3, 9, 1), (4, NULL, 1), (5, 7, 2)";

    private readonly TablePlaces _places = new(sidecar, postgres);
    private readonly List<string> _files = [];

    public async ValueTask DisposeAsync()
    {
        await _places.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
    }

    /// <summary>A statement, its answer, and whether it asks for part of the rows, which SQL Server's TOP does.</summary>
    private static readonly (string Sql, string Answer, bool Part)[] Statements =
    [
        ("SELECT id FROM lots ORDER BY qty, id", "1 5 3 2 4", false),
        ("SELECT id FROM lots ORDER BY qty DESC, id", "2 4 3 5 1", false),
        ("SELECT id FROM lots ORDER BY qty NULLS LAST, id", "1 5 3 2 4", false),
        ("SELECT id FROM lots ORDER BY qty NULLS FIRST, id", "2 4 1 5 3", false),
        ("SELECT id FROM lots ORDER BY qty DESC NULLS LAST, id", "3 5 1 2 4", false),
        ("SELECT id FROM lots ORDER BY qty DESC NULLS FIRST, id DESC", "4 2 3 5 1", false),
        ("SELECT id, qty FROM lots WHERE side = 1 ORDER BY qty, id", "1 3 4", false),
        ("SELECT side FROM lots WHERE id > 3 OR id = 2 GROUP BY side ORDER BY MAX(qty), side", "2 1", false),
        ("SELECT qty FROM lots GROUP BY qty ORDER BY qty", "5 7 9 null", false),
        ("SELECT DISTINCT qty FROM lots ORDER BY qty DESC", "null 9 7 5", false),
        ("SELECT id AS qty, qty AS k FROM lots ORDER BY lots.qty, lots.id", "1 5 3 2 4", false),
        ("SELECT a.id FROM lots AS a LEFT JOIN lots AS b ON a.qty = b.qty AND b.side = 2 ORDER BY b.id, a.id", "5 1 2 3 4", false),
        ("SELECT id FROM lots ORDER BY id DESC", "5 4 3 2 1", false),
        ("SELECT id FROM lots ORDER BY qty, id LIMIT 4", "1 5 3 2", true),
        ("SELECT id FROM lots ORDER BY qty DESC, id LIMIT 3", "2 4 3", true),
        ("SELECT id FROM lots ORDER BY qty, id OFFSET 2 ROWS FETCH NEXT 2 ROWS ONLY", "3 2", true),
        ("SELECT id FROM (SELECT id FROM lots ORDER BY qty, id LIMIT 4) AS t ORDER BY id", "1 2 3 5", true),
        ("SELECT id FROM lots ORDER BY id DESC LIMIT 2", "5 4", true),
    ];

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task NULL_has_the_same_place_over_every_source(string place)
    {
        await using var engine = await _places.EngineAsync(place, "lots", Lots, Table);
        var wrong = new List<string>();
        foreach (var (sql, answer, _) in Statements)
        {
            await TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        }

        TablePlaces.AssertNone(wrong);
    }

    /// <summary>
    /// A database described as MySQL or SQL Server is: without the clause, and with where it puts NULL itself.
    /// Each statement's order is the database's work, so a LIMIT reads no more rows than it asks for.
    /// </summary>
    [Theory]
    [InlineData("mysql", "sqlite")]
    [InlineData("mysql", "duckdb")]
    [InlineData("mssql", "sqlite")]
    [InlineData("mssql", "duckdb")]
    public async Task A_database_without_the_clause_is_sent_another_way_to_say_it(string dialect, string runs)
    {
        await using var engine = await EngineAsync(dialect, runs, runs == "sqlite" ? NullCollation.Low : NullCollation.Last);
        var wrong = new List<string>();
        foreach (var (sql, answer, part) in Statements)
        {
            if (part && dialect == "mssql")
            {
                continue;
            }

            await TablePlaces.ExpectAsync(engine, wrong, sql, answer);
            var sent = await SentAsync(engine, sql);
            if (!sent.Contains("ORDER BY", StringComparison.Ordinal) || sent.Contains("NULLS", StringComparison.Ordinal))
            {
                wrong.Add($"{sql}\n   sent {sent}");
            }
        }

        TablePlaces.AssertNone(wrong);
    }

    /// <summary>Not told where the database puts NULL, ChalkQL sorts the rows itself, but for a key that is never NULL.</summary>
    [Fact]
    public async Task A_database_that_does_not_say_where_it_puts_NULL_is_not_asked_to()
    {
        await using var engine = await EngineAsync("mysql", "sqlite", NullCollation.Unspecified);
        var wrong = new List<string>();
        foreach (var (sql, answer, _) in Statements)
        {
            await TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        }

        TablePlaces.AssertNone(wrong);
        Assert.DoesNotContain("ORDER BY", await SentAsync(engine, "SELECT id FROM lots ORDER BY qty LIMIT 2"));
        Assert.EndsWith("ORDER BY \"id\" DESC LIMIT 2", await SentAsync(engine, "SELECT id FROM lots ORDER BY id DESC LIMIT 2"));
    }

    /// <summary>The SQL a database is sent for a statement.</summary>
    private static async Task<string> SentAsync(ChalkEngine engine, string sql)
    {
        var plan = (await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken)).Plan.ToPlanText();
        return Assert.Single(Regex.Matches(plan, "sql='(.*)' pushed_plan")).Groups[1].Value;
    }

    /// <summary>A database of one kind, described as another that has no NULLS FIRST.</summary>
    private async Task<ChalkEngine> EngineAsync(string dialect, string runs, NullCollation puts)
    {
        var profile = new DialectProfileDescriptor
        {
            Dialect = dialect,
            Quoting = IdentifierQuoting.DoubleQuote,
            StringCollation = StringCollation.Binary,
            DefaultNullCollation = puts,
            SupportsNullOrderingClause = false,
        };
        string connection;
        if (runs == "sqlite")
        {
            connection = "Data Source=" + await _places.SqliteFileAsync(Table);
        }
        else
        {
            var path = Path.Combine(Path.GetTempPath(), $"chalk-null-order-{Guid.NewGuid():N}.duckdb");
            _files.Add(path);
            connection = "DataSource=" + path;
            await using var db = new DuckDBConnection(connection);
            await db.OpenAsync();
            await using var create = db.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync();
        }

        var source = new AdoSourceBuilder("db", runs == "sqlite" ? SqliteFactory.Instance : DuckDBClientFactory.Instance, connection)
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .AddTable("lots", [Column("id", false), Column("qty", true), Column("side", false)])
            .Build();
        return await _places.EngineAsync(runs, null, source);
    }

    private static ColumnDescriptor Column(string name, bool nullable) =>
        new() { Name = name, Type = ChalkType.Int32(nullable) };
}
