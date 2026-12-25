using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Execution;
using Chalk.Ir;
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
/// F465: <c>CAST(x AS VARCHAR(n))</c> and <c>CHAR(n)</c> keep the first n characters, over a column,
/// a parameter or a constant, whichever source holds the value. A character is a code point.
/// </summary>
/// <remarks>
/// A constant was cut and a column was not: <c>CAST(name AS VARCHAR(2))</c> gave <c>SMITH</c>. On
/// PostgreSQL a <c>CHAR(n)</c> of any length kept one character (F482), as a bare <c>CHAR</c> is one there.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class CastToLengthTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Person(int Id, string? Name, long? Qty);

    private static readonly Person[] People =
    [
        new(1, "SMITH", 12345), new(2, "ab", 7), new(3, "abc", -45), new(4, "a\U0001F600bc", 0), new(5, "", 1), new(6, " x y", 2), new(7, null, null),
    ];

    private sealed record Member(int Id, string Company, string Name);

    private static readonly Member[] Members = [new(1, "acme", "SMITH"), new(2, "acme", "abc"), new(3, "zenith", "NEUMANN")];

    private readonly List<IAsyncDisposable> _held = [];
    private string? _file;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var held in _held)
        {
            await held.DisposeAsync();
        }

        if (_file is not null)
        {
            File.Delete(_file);
        }
    }

    public static TheoryData<string> Sources => ["poco", "poco-reference", "sqlite", "duckdb", "postgres"];

    /// <summary>Each value of <c>name</c>, in order of id, under each cast.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_cast_to_a_length_keeps_its_first_characters(string source)
    {
        await using var engine = await EngineAsync(source);
        foreach (var (cast, expected) in new (string, string?[])[]
        {
            ("CAST(name AS VARCHAR(2))", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("CAST(name AS CHAR(2))", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("name::VARCHAR(2)", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("SAFE_CAST(name AS VARCHAR(2))", ["SM", "ab", "ab", "a\U0001F600", "", " x", null]),
            ("CAST(name AS VARCHAR(20))", ["SMITH", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("CAST(name AS VARCHAR(0))", ["", "", "", "", "", "", null]),
            ("CAST(name AS VARCHAR)", ["SMITH", "ab", "abc", "a\U0001F600bc", "", " x y", null]),
            ("CAST(CAST(name AS VARCHAR(3)) AS VARCHAR(1))", ["S", "a", "a", "a", "", " ", null]),
            ("CAST(CAST(name AS VARCHAR(1)) AS VARCHAR(3))", ["S", "a", "a", "a", "", " ", null]),
            ("CAST(UPPER(name) AS VARCHAR(2)) || '|'", ["SM|", "AB|", "AB|", "A\U0001F600|", "|", " X|", null]),
            ("COALESCE(CAST(name AS VARCHAR(2)), 'none')", ["SM", "ab", "ab", "a\U0001F600", "", " x", "none"]),
            ("CAST(qty AS VARCHAR(2))", ["12", "7", "-4", "0", "1", "2", null]),
        })
        {
            Assert.Equal((cast, string.Join(",", expected.Select(Shown))), (cast, await ColumnAsync(engine, cast)));
        }
    }

    /// <summary>
    /// A constant and a parameter are cut as a column is. The emoji is one character, and was cut in
    /// two.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_constant_and_a_parameter_are_cut_alike(string source)
    {
        await using var engine = await EngineAsync(source);

        Assert.Equal("SM", await OneAsync(engine, "SELECT CAST('SMITH' AS VARCHAR(2)) FROM db.people WHERE id = 1"));
        Assert.Equal("a\U0001F600", await OneAsync(engine, "SELECT CAST('a\U0001F600bc' AS VARCHAR(2)) FROM db.people WHERE id = 1"));
        Assert.Equal("2.5", await OneAsync(engine, "SELECT CAST(2.523 AS VARCHAR(3)) FROM db.people WHERE id = 1"));
        Assert.Equal("SM", await OneAsync(engine, "SELECT CAST(@x AS VARCHAR(2)) FROM db.people WHERE id = 1", new { x = "SMITH" }));
        Assert.Equal("a\U0001F600", await OneAsync(engine, "SELECT CAST(@x AS VARCHAR(2)) FROM db.people WHERE id = 1", new { x = "a\U0001F600bc" }));
    }

    /// <summary>A filter and a grouping see the cut value, and the database works both out.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_filter_and_a_grouping_use_the_cut_value(string source)
    {
        await using var engine = await EngineAsync(source);

        foreach (var (condition, value, expected) in new (string, string?, string)[]
        {
            ("CAST(name AS VARCHAR(2)) = 'ab'", null, "2,3"),
            ("CAST(name AS CHAR(2)) = 'ab'", null, "2,3"),
            ("CAST(name AS VARCHAR(8)) = 'ab'", null, "2"),
            ("CAST(name AS VARCHAR(2)) = 'abc'", null, ""),
            ("CAST(name AS VARCHAR(2)) IN ('ab', 'SM')", null, "1,2,3"),
            ("CAST(name AS VARCHAR(2)) = @x", "ab", "2,3"),
            ("CAST(name AS VARCHAR(2)) = @x", "abc", ""),
            ("CAST(name AS VARCHAR(2)) = CAST(@x AS VARCHAR(2))", "abZ", "2,3"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {condition}", ct: Ct);
            var ids = (await RowsAsync(engine, statement, value is null ? null : new { x = value })).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture));
            Assert.Equal((condition, expected), (condition, string.Join(",", ids.Order())));
            Assert.All(Sent(statement), sql => Assert.Contains("SUBSTRING(\"name\", 1, ", sql, StringComparison.Ordinal));
        }

        var grouped = await engine.PrepareAsync("SELECT CAST(name AS VARCHAR(1)) AS k, COUNT(*) AS n FROM db.people GROUP BY CAST(name AS VARCHAR(1))", ct: Ct);
        Assert.Equal(["' ':1", "'':1", "'S':1", "'a':3", "NULL:1"], (await RowsAsync(engine, grouped)).Select(r => Shown((string?)r[0]) + ":" + r[1]).Order(StringComparer.Ordinal));
        Assert.All(Sent(grouped), sql => Assert.Contains("GROUP BY", sql, StringComparison.Ordinal));
    }

    /// <summary>
    /// Only a length the statement writes cuts. ChalkQL types this parameter by the one character it
    /// is compared with, and <c>ab</c> is still not <c>a</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_length_the_planner_gives_a_parameter_does_not_cut_it(string source)
    {
        await using var engine = await EngineAsync(source);

        var statement = await engine.PrepareAsync("SELECT id FROM db.people WHERE SUBSTRING(name, 1, 1) = @x", ct: Ct);

        Assert.Empty(await RowsAsync(engine, statement, new { x = "ab" }));
        Assert.Equal(3, (await RowsAsync(engine, statement, new { x = "a" })).Count);
    }

    /// <summary>
    /// <c>CAST(name AS CHAR)</c> is the same on every source: PostgreSQL was sent <c>CHAR</c>, which
    /// is one character there.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_char_with_no_length_is_the_same_everywhere(string source)
    {
        await using var engine = await EngineAsync(source);

        Assert.Equal("'SMITH','ab','abc','a\U0001F600bc','',' x y',NULL", await ColumnAsync(engine, "CAST(name AS CHAR)"));
    }

    /// <summary>F483: a mask written as a cast to one character discloses one character, not the name.</summary>
    [Fact]
    public async Task A_mask_that_casts_to_a_length_is_cut()
    {
        static PocoSource Source(TenancyEntitlements? entitlements) => new PocoSourceBuilder("db", "db")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("members", Members, t =>
            {
                t.UniqueKey(m => m.Id);
                if (entitlements?.For("db", "members") is { } declared)
                {
                    t.Entitlement(declared);
                }
            })
            .Build();
        var catalog = new Chalk.Catalog.CatalogContext { ContextId = "cast-mask", Schemas = [Source(null).DescribeSchema()] };
        var policy = TenancyPolicy.Declare(catalog);
        var tenancy = policy.Tenancy("company");
        var reader = policy.Role("reader");
        var table = policy.Source("db").Table("members");
        table.Tenancy(t => t.Direct(tenancy, table.Column("company")));
        table.Access(new AccessRule
        {
            Roles = [reader], Column = table.Column("name"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: CAST(v AS VARCHAR(1))"),
        });
        var entitlements = policy.Compile(catalog);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "cast-mask", Sources = [Source(entitlements)], Planner = sidecar.CreatePlanner() }, Ct);
        var context = entitlements.Bind(new TenancyPrincipal { User = "u", Grants = [Grant.ForTenancy(tenancy, "acme", reader)] });

        var statement = await engine.WithEntitlements().PrepareAsync("SELECT id, name FROM db.members ORDER BY id", context, ct: Ct);
        var names = (await RowsAsync(engine, statement.Query)).Select(r => (string?)r[1]);

        Assert.Equal(["S", "a"], names);
    }

    private static string Shown(string? value) => value is null ? "NULL" : "'" + value + "'";

    private static async Task<string> ColumnAsync(ChalkEngine engine, string cast)
    {
        var options = new PrepareOptions
        {
            Conformance = cast.Contains("::", StringComparison.Ordinal) ? SqlConformance.Babel : SqlConformance.Default,
            Libraries = cast.Contains("::", StringComparison.Ordinal) ? [SqlLibrary.Postgresql]
                : cast.StartsWith("SAFE_", StringComparison.Ordinal) ? [SqlLibrary.BigQuery] : [],
        };
        var statement = await engine.PrepareAsync($"SELECT id, {cast} AS v FROM db.people ORDER BY id", options, Ct);
        return string.Join(",", (await RowsAsync(engine, statement)).Select(r => Shown((string?)r[1])));
    }

    private static async Task<string?> OneAsync(ChalkEngine engine, string sql, object? parameters = null) =>
        (string?)Assert.Single(await RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct), parameters))[0];

    private static async Task<List<object?[]>> RowsAsync(ChalkEngine engine, PreparedQuery statement, object? parameters = null)
    {
        await using var result = parameters is null ? await engine.ExecuteAsync(statement, ct: Ct) : await engine.ExecuteAsync(statement, parameters, ct: Ct);
        var rows = new List<object?[]>();
        await foreach (var batch in result.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        return rows;
    }

    private static IEnumerable<string> Sent(PreparedQuery statement) =>
        PlanWalker.Rels(statement.Plan.Root).Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).Select(r => r.RemoteQuery.QueryText);

    private async Task<ChalkEngine> EngineAsync(string source) => await ChalkEngine.CreateAsync(
        new ChalkEngineOptions
        {
            ContextId = "cast-length-" + source,
            Sources =
            [
                source switch
                {
                    "sqlite" => await SqliteAsync(),
                    "duckdb" => await DuckDbAsync(),
                    "postgres" => await PostgresAsync(),
                    _ => PocoSource(),
                },
            ],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions
            {
                Engine = source == "poco-reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
            },
        },
        Ct);

    private static PocoSource PocoSource() => new PocoSourceBuilder("db", "db")
        .NamingPolicy(PocoNamingPolicy.SnakeCase)
        .AddTable("people", People, t => t.UniqueKey(p => p.Id))
        .Build();

    private static string Script() =>
        "CREATE TABLE people (id INTEGER NOT NULL PRIMARY KEY, name VARCHAR(10), qty BIGINT);"
        + string.Concat(People.Select(p => string.Create(
            CultureInfo.InvariantCulture, $"INSERT INTO people VALUES ({p.Id}, {Shown(p.Name)}, {(p.Qty is null ? "NULL" : p.Qty)});")));

    private async Task<ISourceRuntime> SqliteAsync()
    {
        var connection = $"Data Source=chalk-cast-length-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connection);
        _held.Add(keep);
        await keep.OpenAsync(Ct);
        await using var create = keep.CreateCommand();
        create.CommandText = Script();
        await create.ExecuteNonQueryAsync(Ct);
        return new AdoSourceBuilder("db", () => new SqliteConnection(connection), "db")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private async Task<ISourceRuntime> DuckDbAsync()
    {
        _file = Path.Combine(Path.GetTempPath(), $"chalk-cast-length-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + _file);
        await connection.OpenAsync(Ct);
        await using var create = connection.CreateCommand();
        create.CommandText = Script();
        await create.ExecuteNonQueryAsync(Ct);
        return DuckDbSources.AddDuckDbSource("db", "DataSource=" + _file, "db")
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables()
            .Build();
    }

    private async Task<ISourceRuntime> PostgresAsync()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var connectionString = postgres.Fixture.CreateDatabase("cast_length_" + Guid.NewGuid().ToString("N")[..8]);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var create = new NpgsqlCommand("DROP TABLE IF EXISTS people; " + Script(), connection);
        await create.ExecuteNonQueryAsync(Ct);
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connectionString, "db")
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();
    }
}
