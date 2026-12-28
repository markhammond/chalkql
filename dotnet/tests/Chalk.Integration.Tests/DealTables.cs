using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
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

/// <summary>A row of dates and times: a date, a wall clock, the instant that is in UTC, and a count.</summary>
public sealed record Deal(int Id, DateOnly? Day, DateTime? At, DateTimeOffset? Zoned, int? Months)
{
    public static Deal Of(int id, DateTime at, int? months) =>
        new(id, DateOnly.FromDateTime(at), at, new DateTimeOffset(at, TimeSpan.Zero), months);
}

/// <summary>
/// One table of <see cref="Deal"/>s in each place a table can be: in process, for either executor, and in
/// SQLite, DuckDB, by both of its readers, and PostgreSQL. The databases' sessions are in New York, where the
/// clocks went forward on 8 March 2026 and back on 1 November, so an answer that turns on a session's time
/// zone is seen whatever zone the machine is in.
/// </summary>
public abstract class DealTables(SharedSidecar sidecar, SharedPostgres postgres, IReadOnlyList<Deal> deals) : IAsyncDisposable
{
    private const string Session = "America/New_York";

    public static TheoryData<string> Places => ["vectorised", "reference", "sqlite", "duckdb", "duckdb-arrow", "postgresql"];

    private readonly List<DuckDBConnection> _held = [];
    private readonly List<string> _files = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _held)
        {
            await connection.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        foreach (var file in _files)
        {
            File.Delete(file);
        }

        GC.SuppressFinalize(this);
    }

    protected static string Text(object? value) => value switch
    {
        null => "null",
        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime at => at.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        DateTimeOffset at => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "Z",
        var other => Convert.ToString(other, CultureInfo.InvariantCulture)!,
    };

    /// <summary>The one statement the plan sends its database.</summary>
    protected static async Task<string> SentAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
        return PlanWalker.Rels(prepared.Plan).Single(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;
    }

    protected static async Task<List<string>> RowsAsync(ChalkEngine engine, string sql, params object?[] values) =>
        await RowsAsync(engine, await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken), values);

    protected static async Task<List<string>> RowsAsync(ChalkEngine engine, PreparedQuery prepared, object?[] values)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)values, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join("|", row.Select(Text))));
            }
        }

        return rows;
    }

    protected async Task<ChalkEngine> EngineAsync(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        ISourceRuntime source = place switch
        {
            "sqlite" => await SqliteAsync(),
            "duckdb" => await DuckAsync(arrow: false),
            "duckdb-arrow" => await DuckAsync(arrow: true),
            "postgresql" => await PostgresAsync(),
            _ => new PocoSourceBuilder("db")
                .NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("deals", deals.Select(d => new Row(d.Id, d.Day, d.At, d.Zoned, d.Months)).ToArray())
                .AddTable(
                    "ordered",
                    deals.Where(d => d.At is not null).OrderBy(d => d.At).Select(d => new Ordered(d.Id, d.At!.Value)).ToArray(),
                    t => t.OrderedBy(d => d.AtTime))
                .Build(),
        };
        return await EngineAsync(place, source);
    }

    protected async Task<ChalkEngine> EngineAsync(string place, ISourceRuntime source)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = GetType().Name + "-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);
    }

    private sealed record Row(int Id, DateOnly? Day, DateTime? AtTime, DateTimeOffset? Zoned, int? Months);

    private sealed record Ordered(int Id, DateTime AtTime);

    private string Insert(string zone) => "INSERT INTO deals VALUES " + string.Join(", ", deals.Select(d =>
        $"({d.Id}, {Quoted(d.Day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}, "
        + $"{Quoted(d.At?.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture))}, "
        + $"{Quoted(d.Zoned?.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + (d.Zoned is null ? null : zone))}, "
        + $"{d.Months?.ToString(CultureInfo.InvariantCulture) ?? "NULL"})"));

    private static string Quoted(string? text) => string.IsNullOrEmpty(text) ? "NULL" : $"'{text}'";

    private static int _databases;

    /// <summary>A database of the deals, whose connections are in New York.</summary>
    protected async Task<string> PostgresDatabaseAsync()
    {
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var connection = postgres.Fixture.CreateDatabase(
            "deals_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var create = new NpgsqlCommand(
            "CREATE TABLE deals(id integer NOT NULL, day date, at_time timestamp, zoned timestamptz, months integer);" + Insert("+00"), db);
        await create.ExecuteNonQueryAsync();
        return connection + ";Timezone=" + Session;
    }

    private async Task<ISourceRuntime> PostgresAsync() =>
        new AdoSourceBuilder("db", NpgsqlFactory.Instance, await PostgresDatabaseAsync())
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
            .DiscoverTables("public")
            .Build();

    protected async Task<string> DuckFileAsync()
    {
        var path = NewFile("duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText =
            "CREATE TABLE deals(id INTEGER NOT NULL, day DATE, at_time TIMESTAMP, zoned TIMESTAMPTZ, months INTEGER);" + Insert("+00");
        await create.ExecuteNonQueryAsync();
        return path;
    }

    /// <summary>
    /// A connection that puts every one to this file in New York. The setting is the open database's, and
    /// lasts while a connection to it does.
    /// </summary>
    protected static async Task<DuckDBConnection> HeldAsync(string path)
    {
        var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using var zone = connection.CreateCommand();
        zone.CommandText = $"SET GLOBAL TimeZone = '{Session}'";
        await zone.ExecuteNonQueryAsync();
        return connection;
    }

    private async Task<ISourceRuntime> DuckAsync(bool arrow)
    {
        var path = await DuckFileAsync();
        _held.Add(await HeldAsync(path));
        var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .DiscoverTables();
        return (arrow ? builder.UseArrowReader() : builder).Build();
    }

    private async Task<ISourceRuntime> SqliteAsync()
    {
        var path = NewFile("sqlite");
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText =
                "CREATE TABLE deals(id INTEGER NOT NULL, day DATE, at_time TIMESTAMP(6), zoned TIMESTAMPTZ, months INTEGER);" + Insert("+00:00");
            await create.ExecuteNonQueryAsync();
        }

        return new AdoSourceBuilder("db", SqliteFactory.Instance, "Data Source=" + path, "main")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .DiscoverTables()
            .Build();
    }

    private string NewFile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-deals-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }
}
