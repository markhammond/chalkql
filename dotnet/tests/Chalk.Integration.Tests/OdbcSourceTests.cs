using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Odbc;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A database behind its ODBC driver, read through <see cref="OdbcSources"/>, beside the same tables
/// through the database's own .NET driver. Skipped unless <c>CHALK_TEST_POSTGRES_ODBC</c> or
/// <c>CHALK_TEST_DUCKDB_ODBC</c> names the driver, as <c>odbcinst.ini</c> has it, or its path. DuckDB's
/// also needs <c>TZ=UTC</c> where the machine is in another zone.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OdbcSourceTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    public enum Db
    {
        PostgreSql,
        DuckDb,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The tables, columns, types and nullability are those the native driver's discovery finds.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public void Discovery_finds_what_the_native_driver_finds(Db db)
    {
        Skip(db);

        static ILookup<string, string> Found(AdoSource source) =>
            source.DescribeSchema().Tables
                .SelectMany(t => t.Columns.Select(c => (t.Name, Text: $"{c.Name} {c.Type}")))
                .ToLookup(c => c.Name, c => c.Text);

        var native = Found(Source(db, odbc: false));
        var odbc = Found(Source(db, odbc: true));

        Assert.Contains("kinds", native.Select(t => t.Key));
        Assert.All(native, table => Assert.Equal(table, odbc[table.Key]));
    }

    public static TheoryData<Db, string> Columns()
    {
        var data = new TheoryData<Db, string>();
        foreach (var db in Enum.GetValues<Db>())
        {
            foreach (var column in "b i2 i4 i8 f4 f8 n n38 n0 t vc y d ts tz u".Split(' '))
            {
                data.Add(db, column);
            }
        }

        return data;
    }

    /// <summary>Every type arrives as it does through the native driver, at its edges and NULL.</summary>
    [Theory]
    [MemberData(nameof(Columns))]
    public async Task A_column_reads_as_it_does_through_the_native_driver(Db db, string column)
    {
        Skip(db);
        Assert.Equal(4, (await SameAsync(db, $"SELECT id, {column} FROM kinds ORDER BY id")).Count);
    }

    public static TheoryData<Db, string, object> Parameters()
    {
        var data = new TheoryData<Db, string, object>();
        foreach (var db in Enum.GetValues<Db>())
        {
            data.Add(db, "b = @x", true);
            data.Add(db, "i2 = @x", (short)-32768);
            data.Add(db, "i4 = @x", int.MaxValue);
            data.Add(db, "i8 = @x", long.MinValue);
            data.Add(db, "f4 = @x", 1.5f);
            data.Add(db, "f4 = @x", -3.4028235e38f);
            data.Add(db, "f8 = @x", 0.1);
            data.Add(db, "f8 = @x", 1.7976931348623157e308);
            data.Add(db, "f8 < @x", Math.BitIncrement(0.1));
            data.Add(db, "n = @x", 1234567890.0123456789m);
            data.Add(db, "n > @x", -0.0000000001m);
            data.Add(db, "n38 = @x", -0.00000000000000000001m);
            data.Add(db, "t = @x", "naïve 🎈 ' \" ? @x");
            data.Add(db, "vc = @x", "plain");
            data.Add(db, "y = @x", new byte[] { 0, 255, 63 });
            data.Add(db, "d = @x", new DateOnly(1969, 12, 31));
            data.Add(db, "ts = @x", new DateTime(1969, 12, 31, 23, 59, 59, 999, 999, DateTimeKind.Unspecified));
            data.Add(db, "ts - INTERVAL '1' DAY < @x", new DateTime(2026, 12, 26, 14, 30, 0, 123, 457, DateTimeKind.Unspecified));
            data.Add(db, "tz = @x", new DateTimeOffset(2026, 12, 27, 14, 30, 0, 123, 456, TimeSpan.FromHours(8)));
            data.Add(db, "u = @x", Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        }

        return data;
    }

    /// <summary>A parameter of every type is sent to the database, and matches the rows it does natively.</summary>
    [Theory]
    [MemberData(nameof(Parameters))]
    public async Task A_parameter_matches_what_it_does_through_the_native_driver(Db db, string predicate, object value)
    {
        Skip(db);
        Assert.NotEmpty(await SameAsync(db, $"SELECT id FROM kinds WHERE {predicate} ORDER BY id", pushed: true, value));
    }

    /// <summary>
    /// A session that isn't in UTC is refused as the source is built: ODBC's timestamp has no zone, so a
    /// <c>TIMESTAMPTZ</c> would arrive nine hours out from Tokyo, and in winter alone right from London.
    /// </summary>
    [Theory]
    [InlineData("Asia/Tokyo", "21:00")]
    [InlineData("Europe/London", "13:00")]
    public void A_session_that_is_not_in_UTC_is_refused(string zone, string noon)
    {
        Skip(Db.PostgreSql);

        var refusal = Assert.Throws<CatalogValidationException>(
            () => Source(Db.PostgreSql, odbc: true, settings: $";ConnSettings={{SET TIME ZONE '{zone}'}}"));

        Assert.Contains($"it isn't in UTC: noon UTC arrives as {noon}", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// DuckDB's driver gives a zoned timestamp in the machine's zone, whatever the session's, so the refusal
    /// names what helps: the process's own zone.
    /// </summary>
    [Fact]
    public void Duckdb_outside_utc_is_refused_naming_the_process_s_zone()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Driver(Db.DuckDb)), $"set {Variable(Db.DuckDb)} to the ODBC driver's name");
        Assert.SkipWhen(MachineIsInUtc, "this machine, or TZ, is in UTC");

        var refusal = Assert.Throws<CatalogValidationException>(() => Source(Db.DuckDb, odbc: true));

        Assert.Contains("TZ=UTC", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>Keys looked up from another source reach the database typed, not as text.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_lookup_sends_its_keys_with_their_type(Db db)
    {
        Skip(db);
        var wanted = new PocoSourceBuilder("mem", "mem").AddTable("wanted", new[] { new Wanted(3), new Wanted(199_999) }).Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "odbc-lookup", Sources = [Source(db, odbc: true), wanted], Planner = sidecar.CreatePlanner() }, Ct);
        var schema = db == Db.PostgreSql ? "public" : "main";

        foreach (var strategy in new[] { "LOOKUP", "BROADCAST" })
        {
            var rows = await RowsAsync(
                engine, $"SELECT /*+ JOIN_STRATEGY_{strategy}(wanted, items) */ items.name FROM mem.wanted JOIN {schema}.items ON items.id = wanted.id ORDER BY items.id");

            Assert.Equal(["item 3", "item 199999"], rows.Select(r => (string)r[0]!));
        }
    }

    private sealed record Wanted(long Id);

    /// <summary>An optional filter: NULL keeps every row, a value keeps its own.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task An_optional_filter_takes_a_null_and_a_value(Db db)
    {
        Skip(db);
        const string sql = "SELECT id FROM kinds WHERE (@x IS NULL OR vc = @x) ORDER BY id";

        Assert.Equal(4, (await SameAsync(db, sql, pushed: false, [null])).Count);
        Assert.Single(await SameAsync(db, sql, pushed: false, "plain"));
    }

    public static TheoryData<Db, string> Statements()
    {
        var data = new TheoryData<Db, string>();
        foreach (var db in Enum.GetValues<Db>())
        {
            data.Add(db, "SELECT k.id, i.id FROM kinds AS k JOIN items AS i ON i.id = k.i2 ORDER BY 1, 2");
            data.Add(db, "SELECT id % 7 AS bucket, COUNT(*) AS n, SUM(CAST(id AS BIGINT)) AS total, AVG(CAST(id AS DECIMAL(18,4))) AS mean FROM items GROUP BY id % 7 ORDER BY 1");
            data.Add(db, "SELECT id FROM items WHERE id BETWEEN 100 AND 200 ORDER BY id DESC LIMIT 5 OFFSET 3");
            data.Add(db, "SELECT COUNT(DISTINCT id % 100) FROM items WHERE name LIKE 'item 1%'");
        }

        return data;
    }

    /// <summary>Joins, aggregates, ordering and paging are pushed, and answer alike.</summary>
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_pushed_statement_answers_alike(Db db, string sql)
    {
        Skip(db);
        await SameAsync(db, sql, pushed: true);
    }

    /// <summary>Two hundred thousand rows arrive whole.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_large_result_arrives_whole(Db db)
    {
        Skip(db);
        await using var engine = await EngineAsync(Source(db, odbc: true));

        var ids = (await RowsAsync(engine, "SELECT id FROM items")).Sum(r => Convert.ToInt64(r[0], CultureInfo.InvariantCulture));

        Assert.Equal(200_000L * 200_001 / 2, ids);
    }

    /// <summary>Sixteen statements at once, each on a connection of its own.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task Statements_run_at_once(Db db)
    {
        Skip(db);
        await using var engine = await EngineAsync(Source(db, odbc: true));
        var counts = await Task.WhenAll(Enumerable.Range(0, 16).Select(
            i => Task.Run(async () => (await RowsAsync(engine, $"SELECT id FROM items WHERE id <= {(i + 1) * 100}")).Count, Ct)));

        Assert.Equal(Enumerable.Range(1, 16).Select(i => i * 100), counts);
    }

    /// <summary>A failure in the database keeps its message, and its SQLSTATE where the driver gives one.</summary>
    [Theory]
    [InlineData(Db.PostgreSql, "22012", "division by zero")]
    [InlineData(Db.DuckDb, "HY000", "Could not convert string")]
    public async Task A_failure_keeps_the_databases_message(Db db, string state, string message)
    {
        Skip(db);
        await using var engine = await EngineAsync(Source(db, odbc: true));

        var failure = await Assert.ThrowsAsync<SourceExecutionException>(() => RowsAsync(engine, "SELECT id FROM fails"));

        Assert.Equal(state, failure.SqlState);
        Assert.Contains(message, failure.InnerException!.Message, StringComparison.Ordinal);
    }

    /// <summary>The host's token stops the statement in the database, and is the host's own cancellation.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_hosts_token_stops_the_database(Db db)
    {
        Skip(db);
        await using var engine = await EngineAsync(Source(db, odbc: true));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(300);
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RowsAsync(engine, "SELECT id FROM waits", deadline.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the database was waited out: {watch.Elapsed}");
    }

    /// <summary>ChalkQL's own limit stops it too, and is named as ChalkQL's.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_QueryTimeout_stops_the_database_as_ChalkQLs_limit(Db db)
    {
        Skip(db);
        await using var engine = await EngineAsync(
            Source(db, odbc: true, options: new SourceOptions { QueryTimeout = TimeSpan.FromMilliseconds(300) }));
        var watch = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(() => RowsAsync(engine, "SELECT id FROM waits"));

        Assert.Equal(SourceTimeLimit.QueryTimeout, failure.Limit);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the database was waited out: {watch.Elapsed}");
    }

    /// <summary>
    /// A limit set on the connection holds, and is named as the connection's. The provider would otherwise
    /// send thirty seconds of its own, which this driver sets as the server's <c>statement_timeout</c>.
    /// </summary>
    [Fact]
    public async Task A_statement_timeout_on_the_connection_holds()
    {
        Skip(Db.PostgreSql);
        await using var engine = await EngineAsync(Source(
            Db.PostgreSql, odbc: true, settings: ";ConnSettings={SET TIME ZONE 'UTC'; SET statement_timeout = 300}"));

        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(() => RowsAsync(engine, "SELECT id FROM waits"));

        Assert.Equal(SourceTimeLimit.Connection, failure.Limit);
    }

    /// <summary>A time of day keeps its fraction of a second, which ODBC's own type has no room for, and NULL.</summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_time_of_day_keeps_its_fraction_of_a_second(Db db)
    {
        Skip(db);
        await SameAsync(db, "SELECT id, tm FROM times ORDER BY id");
        Assert.Single(await SameAsync(db, "SELECT id FROM times WHERE tm = @x", pushed: true, new TimeOnly(14, 30, 0, 123, 456)));
    }

    // ---------------------------------------------------------------- the two sources

    public static TheoryData<Db> Databases() => [Db.PostgreSql, Db.DuckDb];

    private static string Variable(Db db) => db == Db.PostgreSql ? "CHALK_TEST_POSTGRES_ODBC" : "CHALK_TEST_DUCKDB_ODBC";

    private static string? Driver(Db db) => Environment.GetEnvironmentVariable(Variable(db));

    private static bool MachineIsInUtc => new[] { 1, 7 }.All(month =>
        TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, month, 15, 12, 0, 0, DateTimeKind.Utc)) == TimeSpan.Zero);

    private void Skip(Db db)
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Driver(db)), $"set {Variable(db)} to the ODBC driver's name");
        Assert.SkipWhen(db == Db.DuckDb && !MachineIsInUtc, "start the run with TZ=UTC: DuckDB's ODBC driver uses the machine's time zone");
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(db == Db.PostgreSql && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    /// <summary>Runs a statement over both drivers, compares every value, and answers the rows.</summary>
    private async Task<List<object?[]>> SameAsync(Db db, string sql, bool pushed = false, params object?[] values)
    {
        await using var native = await EngineAsync(Source(db, odbc: false));
        await using var odbc = await EngineAsync(Source(db, odbc: true));
        if (pushed)
        {
            var plan = (await odbc.PrepareAsync(sql, ct: Ct)).Plan;
            var remote = Assert.Single(PlanWalker.Rels(plan.Root), r => r.KindCase == Rel.KindOneofCase.RemoteQuery);
            Assert.Equal(values.Length, remote.RemoteQuery.Parameters.Count);
        }

        var expected = await RowsAsync(native, sql, Ct, values);
        var actual = await RowsAsync(odbc, sql, Ct, values);
        Assert.Equal(expected.Select(Text), actual.Select(Text));
        return actual;
    }

    private static string Text(object?[] row) => string.Join(" | ", row.Select(v => v switch
    {
        null => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        DateTime at => at.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset at => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        IFormattable other => other.GetType().Name + " " + other.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    }));

    private static async Task<List<object?[]>> RowsAsync(
        ChalkEngine engine, string sql, CancellationToken? token = null, params object?[] values)
    {
        var ct = token ?? Ct;
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, values.Length == 0 ? null : values, ct: ct);
        var rows = new List<object?[]>();
        await foreach (var batch in run.Batches.WithCancellation(ct))
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows());
            }
        }

        return rows;
    }

    private async Task<ChalkEngine> EngineAsync(ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = "odbc-source", Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);

    private AdoSource Source(Db db, bool odbc, SourceOptions? options = null, string? settings = null)
    {
        var profile = db == Db.PostgreSql ? DialectProfiles.PostgreSql : DialectProfiles.DuckDb;
        var connection = (db, odbc) switch
        {
            (Db.PostgreSql, false) => PostgresDatabase(),
            (Db.PostgreSql, true) => Translate(PostgresDatabase()) + (settings ?? ";ConnSettings={SET TIME ZONE 'UTC'}"),
            (_, false) => "Data Source=" + Duck(),
            _ => $"Driver={{{Driver(db)}}};Database={Duck()}",
        };
        var schema = db == Db.PostgreSql ? "public" : "main";
        var builder = odbc
            ? OdbcSources.Builder("db", connection, profile, schema)
            : new AdoSourceBuilder("db", db == Db.PostgreSql ? NpgsqlFactory.Instance : DuckDBClientFactory.Instance, connection, schema)
                .Dialect(profile)
                .Capabilities(AdoCapabilities.For(profile));
        builder.DiscoverTables(schema);
        if (!odbc && db == Db.DuckDb)
        {
            builder.UseNativeReader();
        }

        return (options is null ? builder : builder.Options(options)).Build();
    }

    /// <summary>The host is the directory with the server's socket in it, which libpq opens as it stands.</summary>
    private static string Translate(string npgsql)
    {
        var to = new NpgsqlConnectionStringBuilder(npgsql);
        return $"Driver={{{Driver(Db.PostgreSql)}}};Servername={to.Host};Port={to.Port};Database={to.Database};Uid={to.Username};SSLmode=disable";
    }

    private static readonly Lock Gate = new();
    private static string? _postgres;
    private static string? _duck;

    private string PostgresDatabase()
    {
        lock (Gate)
        {
            if (_postgres is not null) { return _postgres; }
            var name = postgres.Fixture.CreateDatabase("odbc_source_" + Environment.ProcessId);
            using var db = new NpgsqlConnection(name);
            db.Open();
            using var create = new NpgsqlCommand(PostgresTables, db);
            create.ExecuteNonQuery();
            return _postgres = name;
        }
    }

    private static string Duck()
    {
        lock (Gate)
        {
            if (_duck is not null) { return _duck; }
            var directory = Directory.CreateTempSubdirectory("chalk-odbc-");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => directory.Delete(recursive: true);
            var path = Path.Combine(directory.FullName, "db.duckdb");
            using var db = new DuckDBConnection("Data Source=" + path);
            db.Open();
            using var create = db.CreateCommand();
            create.CommandText = DuckTables;
            create.ExecuteNonQuery();
            return _duck = path;
        }
    }

    private const string Kinds = """
          (1, true, 1, 1, 1, 1.5, 0.1, 1234567890.0123456789, 1.5, 1234567890, 'naïve 🎈 '' " ? @x', 'plain',
           '\x00\xff\x3f', '2026-12-27', '2026-12-27 14:30:00.123456', '2026-12-27 14:30:00.123456+08',
           '00112233-4455-6677-8899-aabbccddeeff'),
          (2, false, -32768, 2147483647, -9223372036854775808, -3.4028235e38, 1.7976931348623157e308, -0.0000000001,
           99999999.12345678901234567890, -1, '', '', '', '1969-12-31', '1969-12-31 23:59:59.999999',
           '1969-12-31 23:59:59.999999+00', '00000000-0000-0000-0000-000000000000'),
          (3, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
          (4, true, 32767, -2147483648, 9223372036854775807, 1.17549435e-38, -5e-324, 999999999999999999.9999999999,
           -0.00000000000000000001, 0, 'tab	and
        newline', 'x', '\xde\xad\xbe\xef', '0001-01-01', '9999-12-31 23:59:59.999999',
           '0001-01-02 00:00:00+00', 'ffffffff-ffff-ffff-ffff-ffffffffffff');
        """;

    private const string Shared = """
          id integer NOT NULL PRIMARY KEY, b boolean, i2 smallint, i4 integer, i8 bigint, f4 real,
          f8 double precision, n numeric(28,10), n38 numeric(38,20), n0 numeric(20,0), t text, vc varchar(20)
        """;

    private static readonly string PostgresTables =
        "CREATE TABLE kinds (" + Shared + ", y bytea, d date, ts timestamp(6), tz timestamptz(6), u uuid);"
        + "INSERT INTO kinds VALUES " + Kinds.Replace(@"\x00\xff\x3f", @"\x00ff3f").Replace(@"\xde\xad\xbe\xef", @"\xdeadbeef")
        + """
        CREATE TABLE items AS SELECT i::integer AS id, 'item ' || i AS name FROM generate_series(1, 200000) AS i;
        ALTER TABLE items ALTER COLUMN id SET NOT NULL, ADD PRIMARY KEY (id);
        CREATE VIEW waits AS SELECT i.id FROM items AS i CROSS JOIN LATERAL (SELECT pg_sleep(5)) AS s WHERE i.id < 3;
        CREATE TABLE times AS SELECT 1 AS id, TIME '14:30:00.123456' AS tm UNION ALL SELECT 2, NULL UNION ALL SELECT 3, TIME '00:00:00';
        CREATE VIEW fails AS SELECT 1 / (id - 150000) AS id FROM items;
        """;

    private static readonly string DuckTables =
        "CREATE TABLE kinds (" + Shared + ", y blob, d date, ts timestamp, tz timestamptz, u uuid);"
        + "INSERT INTO kinds VALUES " + Kinds
        + """
        CREATE TABLE items AS SELECT i::integer AS id, 'item ' || i AS name FROM generate_series(1, 200000) AS s(i);
        ALTER TABLE items ALTER COLUMN id SET NOT NULL;
        CREATE TABLE times AS SELECT 1 AS id, TIME '14:30:00.123456' AS tm UNION ALL SELECT 2, NULL UNION ALL SELECT 3, TIME '00:00:00';
        CREATE VIEW waits AS SELECT COUNT(*) AS id FROM items AS a CROSS JOIN items AS b WHERE CAST(a.id AS BIGINT) * b.id % 1000003 = 7;
        CREATE VIEW fails AS SELECT CAST(name AS INTEGER) AS id FROM items;
        """;
}
