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
/// A time or a timestamp written in a statement, or in a policy, keeps every digit of its second, wherever the table is.
/// Digits past the milliseconds were lost from a time in process, from any calculation on constants, and from a list or a
/// range sent to a database, which then kept other rows.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConstantTimeTests(SharedSidecar sidecar, SharedPostgres postgres)
    : DealTables(sidecar, postgres, [Deal.Of(1, new DateTime(2026, 1, 31), 1)])
{
    private sealed record Bell(int Id, TimeOnly Rung, DateTime Seen);

    private static readonly Bell[] Bells =
    [
        new(1, new TimeOnly(9, 4, 7, 123, 456), new DateTime(2026, 1, 1, 9, 4, 7, 123, 456)),
        new(2, new TimeOnly(9, 4, 7, 123), new DateTime(2026, 1, 1, 9, 4, 7, 123)),
        new(3, new TimeOnly(9, 4, 7), new DateTime(2026, 1, 1, 9, 4, 7)),
    ];

    private const string Rows =
        "INSERT INTO bells VALUES (1, '09:04:07.123456', '2026-01-01 09:04:07.123456'),"
        + " (2, '09:04:07.123', '2026-01-01 09:04:07.123'), (3, '09:04:07', '2026-01-01 09:04:07')";

    private const string T = "TIME '09:04:07";
    private const string S = "TIMESTAMP '2026-01-01 09:04:07";

    private static readonly (string Sql, string Answer)[] Statements =
    [
        // The value itself, however it is written.
        ($"SELECT {T}.123456' FROM bells WHERE id = 1", "09:04:07.123456"),
        ("SELECT CAST('09:04:07.123456' AS TIME(6)) FROM bells WHERE id = 1", "09:04:07.123456"),
        ("SELECT CAST('09:04:07.123956' AS TIME(3)) FROM bells WHERE id = 1", "09:04:07.123000"),
        ($"SELECT CAST({T}.123456' AS TIME(4)) FROM bells WHERE id = 1", "09:04:07.123400"),
        ($"SELECT CASE WHEN id = 1 THEN {T}.123456' ELSE rung END FROM bells ORDER BY id", "09:04:07.123456 09:04:07.123000 09:04:07.000000"),
        ($"SELECT GREATEST({T}.123456', {T}.1234') FROM bells WHERE id = 1", "09:04:07.123456"),
        ($"SELECT {T}.123456' = {T}.123' FROM bells WHERE id = 1", "False"),

        // Worked out from constants.
        ($"SELECT CAST({S}.123456' AS TIME(6)) FROM bells WHERE id = 1", "09:04:07.123456"),
        ("SELECT CAST(TIMESTAMP '1901-01-01 09:04:07.123456' AS TIME(6)) FROM bells WHERE id = 1", "09:04:07.123456"),
        ($"SELECT CAST({S}.123456' + INTERVAL '1' HOUR AS TIME(6)) FROM bells WHERE id = 1", "10:04:07.123456"),
        ($"SELECT {T}.123456' + INTERVAL '1' HOUR FROM bells WHERE id = 1", "10:04:07.123456"),
        ($"SELECT {T}.123456' + INTERVAL '20' HOUR FROM bells WHERE id = 1", "05:04:07.123456"),
        ($"SELECT {T}.123456' - INTERVAL '10' HOUR FROM bells WHERE id = 1", "23:04:07.123456"),
        ($"SELECT TIMESTAMPADD(MICROSECOND, 5, {T}.123456') FROM bells WHERE id = 1", "09:04:07.123461"),
        ($"SELECT ({S}.123456' - {S}') DAY TO SECOND FROM bells WHERE id = 1", "00:00:00.1234560"),
        ($"SELECT (seen - {S}') DAY TO SECOND FROM bells WHERE id = 1", "00:00:00.1234560"),
        ($"SELECT CEIL({S}.000456' TO SECOND) FROM bells WHERE id = 1", "2026-01-01 09:04:08.000000"),

        // Compared with a column.
        ($"SELECT id FROM bells WHERE rung = {T}.123456'", "1"),
        ("SELECT id FROM bells WHERE rung = '09:04:07.123456'", "1"),
        ($"SELECT id FROM bells WHERE rung = CAST({S}.123456' AS TIME(6))", "1"),
        ($"SELECT id FROM bells WHERE rung < {T}.123456' ORDER BY id", "2 3"),
        ($"SELECT id FROM bells JOIN (VALUES ({T}.123456')) AS v (t) ON rung = t", "1"),
        ($"SELECT id FROM bells WHERE seen = {S}.123456'", "1"),

        // In a list or a range.
        ($"SELECT id FROM bells WHERE rung IN ({T}.123456', {T}') ORDER BY id", "1 3"),
        ($"SELECT id FROM bells WHERE rung NOT IN ({T}.123456', {T}') ORDER BY id", "2"),
        ($"SELECT id FROM bells WHERE rung BETWEEN {T}.123400' AND {T}.123499'", "1"),
        ($"SELECT id FROM bells WHERE seen IN ({S}.123456', {S}') ORDER BY id", "1 3"),
        ($"SELECT id FROM bells WHERE seen NOT IN ({S}.123456', {S}') ORDER BY id", "2"),
        ($"SELECT id FROM bells WHERE NOT (seen IN ({S}.123456', {S}')) OR id = 3 ORDER BY id", "2 3"),
        ($"SELECT id FROM bells WHERE seen BETWEEN {S}.123400' AND {S}.123499'", "1"),
        ($"SELECT id FROM bells WHERE seen NOT BETWEEN {S}.123400' AND {S}.123499' ORDER BY id", "2 3"),
        ($"SELECT id FROM bells WHERE seen > {S}.123' AND seen < {S}.1235'", "1"),
        ($"SELECT id FROM bells WHERE seen < {S}.1' OR seen > {S}.1234' ORDER BY id", "1 3"),
        ($"SELECT id FROM bells WHERE (seen, id) > ({S}.123', 2)", "1"),
        ($"SELECT COUNT(*) FROM bells WHERE seen >= {S}.1231' AND seen < {S}.1239' AND id < 3", "1"),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_constant_keeps_every_digit_of_its_second(string place)
    {
        await using var held = Held();
        await using var engine = await EngineAsync(place, await SourceAsync(place, held));

        List<(string, string)> answers = [];
        foreach (var (sql, _) in Statements)
        {
            answers.Add((sql, await ReadAsync(engine, await engine.PrepareAsync(sql, ct: Ct))));
        }

        Assert.Equal(Statements, answers);
    }

    /// <summary>A policy's own constants, and the caller's values that it reads.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_policys_times_keep_every_digit(string place)
    {
        var caller = new RequestContext
        {
            Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["until"] = new TimeOnly(9, 4, 7, 123, 456) },
        };
        List<(string, string)> answers = [];
        (string Condition, string Sees)[] expected =
        [
            ("rung = @ctx.until", "1"),
            ("rung < @ctx.until", "2 3"),
            ("rung >= @ctx.until", "1"),
            ("rung = @ctx.until OR id = 3", "1 3"),
            ($"rung BETWEEN {T}.1234' AND {T}.1235'", "1"),
            ($"seen BETWEEN {S}.1234' AND {S}.1235'", "1"),
            ($"seen NOT IN ({S}.123456', {S}')", "2"),
        ];

        foreach (var (condition, _) in expected)
        {
            await using var held = Held();
            await using var engine = await EngineAsync(
                place, await SourceAsync(place, held, new TableEntitlementDescriptor { RowPredicate = condition }));
            var entitled = await engine.WithEntitlements().PrepareAsync("SELECT id FROM bells ORDER BY id", caller, ct: Ct);
            answers.Add((condition, await ReadAsync(engine, entitled.Query)));
        }

        Assert.Equal(expected, answers);
    }

    private static async Task<string> ReadAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        List<string> rows = [];
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => row[0] is TimeOnly time
                    ? time.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture)
                    : Text(row[0])));
            }
        }

        return string.Join(' ', rows);
    }

    private static int _memories;

    /// <summary>What keeps a SQLite database in memory while an engine reads it.</summary>
    private static SqliteConnection Held() =>
        new($"Data Source=bells{Interlocked.Increment(ref _memories)};Mode=Memory;Cache=Shared");

    private async Task<ISourceRuntime> SourceAsync(string place, SqliteConnection held, TableEntitlementDescriptor? policy = null)
    {
        static string Table(string time, string timestamp) =>
            $"CREATE TABLE bells(id INTEGER NOT NULL, rung {time} NOT NULL, seen {timestamp} NOT NULL); {Rows}";
        AdoSourceBuilder Read(AdoSourceBuilder builder, DialectProfileDescriptor profile)
        {
            builder = builder.Dialect(profile).Capabilities(AdoCapabilities.For(profile)).DiscoverTables();
            return policy is null ? builder : builder.Entitlement("bells", policy);
        }

        switch (place)
        {
            case "postgresql":
                var connection = await PostgresDatabaseAsync();
                await RunAsync(new NpgsqlConnection(connection), Table("TIME", "TIMESTAMP"));
                return Read(new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection, "public"), DialectProfiles.PostgreSql).Build();
            case "duckdb" or "duckdb-arrow":
                var file = "DataSource=" + await DuckFileAsync();
                await RunAsync(new DuckDBConnection(file), Table("TIME", "TIMESTAMP"));
                var duck = DuckDbSources.AddDuckDbSource("db", file);
                return Read(place == "duckdb-arrow" ? duck.UseArrowReader() : duck, DialectProfiles.DuckDb).Build();
            case "sqlite":
                await held.OpenAsync(Ct);
                await RunAsync(new SqliteConnection(held.ConnectionString), Table("TIME(6)", "TIMESTAMP(6)"));
                return Read(new AdoSourceBuilder("db", SqliteFactory.Instance, held.ConnectionString, "main"), DialectProfiles.Sqlite).Build();
            default:
                return new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                    .AddTable("bells", Bells, t =>
                    {
                        if (policy is not null)
                        {
                            t.Entitlement(policy);
                        }
                    }).Build();
        }
    }

    private static async Task RunAsync(System.Data.Common.DbConnection connection, string sql)
    {
        await using (connection)
        {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Ct);
        }
    }
}
