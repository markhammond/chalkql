using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A table is read where the catalog says it is, whether ChalkQL scans it or sends SQL over it (F273).
/// Every schema here has a table called <c>deals</c>, the default schema's holding other rows, so SQL that
/// leaves the schema off answers from the wrong table and nothing says so.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class RemoteTableNameTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private const string Tables =
        "CREATE SCHEMA sales; CREATE SCHEMA risk;"
        + " CREATE TABLE deals(id INTEGER NOT NULL, desk VARCHAR(10), qty INTEGER);"
        + " CREATE TABLE sales.deals(id INTEGER NOT NULL, desk VARCHAR(10), qty INTEGER);"
        + " CREATE TABLE risk.deals(id INTEGER NOT NULL, desk VARCHAR(10), qty INTEGER);"
        + " INSERT INTO deals VALUES (1, 'WRONG', 999), (2, 'WRONG', 999), (3, 'WRONG', 999);"
        + " INSERT INTO sales.deals VALUES (1, 'FX', 10), (2, 'FX', 20), (3, 'RATES', 30);"
        + " INSERT INTO risk.deals VALUES (1, 'FX', 100), (3, 'RATES', 300);"

        // A table named as its schema is: "sales"."deals" is then a table and "sales"."id" a column.
        + " CREATE TABLE sales.sales(id INTEGER NOT NULL, deals VARCHAR(10), qty INTEGER);"
        + " INSERT INTO sales.sales VALUES (1, 'a', 1), (2, 'b', 2), (4, 'd', 4)";

    /// <summary>Each statement and its answer, rows sorted, columns joined with <c>:</c>.</summary>
    private static readonly (string Sql, string Answer)[] Statements =
    [
        ("SELECT id, qty FROM sold", "1:10 2:20 3:30"),
        ("SELECT id, qty FROM sold WHERE desk = 'FX'", "1:10 2:20"),
        ("SELECT desk, SUM(qty) FROM sold GROUP BY desk", "FX:30 RATES:30"),
        ("SELECT COUNT(*) FROM sold s WHERE s.qty > 100", "0"),
        ("SELECT s.id, r.qty FROM sold s JOIN limits r ON r.id = s.id WHERE s.qty >= 10", "1:100 3:300"),
        ("SELECT a.id, b.id FROM sold a JOIN sold b ON a.desk = b.desk AND a.id < b.id", "1:2"),
        ("SELECT id FROM sold s WHERE EXISTS (SELECT 1 FROM limits r WHERE r.id = s.id AND r.qty > s.qty)", "1 3"),
        ("SELECT id FROM sold ORDER BY qty DESC LIMIT 1", "3"),
        ("SELECT o.id, o.deals FROM own o WHERE EXISTS (SELECT 1 FROM sold s WHERE s.id = o.id)", "1:a 2:b"),
        ("SELECT o.id FROM own o WHERE EXISTS (SELECT 1 FROM sold s WHERE s.id = o.id)"
            + " AND EXISTS (SELECT 1 FROM limits r WHERE r.id = o.id) AND EXISTS (SELECT 1 FROM sold t WHERE t.qty > o.qty)", "1"),
        ("SELECT o.id FROM own o WHERE o.id NOT IN (SELECT s.id FROM sold s)", "4"),
        ("SELECT o.deals, s.desk, r.qty FROM own o JOIN sold s ON s.id = o.id JOIN limits r ON r.id = s.id", "a:FX:100"),
    ];

    private static ColumnDescriptor[] Columns =>
    [
        new() { Name = "id", Type = ChalkType.Int32() },
        new() { Name = "desk", Type = ChalkType.String(nullable: true) },
        new() { Name = "qty", Type = ChalkType.Int32(nullable: true) },
    ];

    private static ColumnDescriptor[] OwnColumns =>
    [
        new() { Name = "id", Type = ChalkType.Int32() },
        new() { Name = "deals", Type = ChalkType.String(nullable: true) },
        new() { Name = "qty", Type = ChalkType.Int32(nullable: true) },
    ];

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("duckdb")]
    [InlineData("duckdb, native")]
    [InlineData("postgresql")]
    public async Task A_table_in_another_schema_is_named_in_full(string place)
    {
        Skip(place);
        await using var engine = await EngineAsync(place, "trading", source => source
            .AddTable("sold", Columns, "sales.deals")
            .AddTable("limits", Columns, "risk.deals")
            .AddTable("own", OwnColumns, "sales.sales"));

        foreach (var (sql, answer) in Statements)
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            Assert.True(await AnswerAsync(engine, prepared) == answer, $"{place}: {sql} did not answer {answer}");
            foreach (var sent in TenancyRemoteBindingTests.RemoteSql(prepared.Plan))
            {
                Assert.Contains("\"sales\".\"deals\"", sent, StringComparison.Ordinal);
            }
        }

        // The filter, the grouping and the join are the database's work, or this tests the scan alone.
        foreach (var (sql, _) in Statements[1..5])
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            Assert.Single(TenancyRemoteBindingTests.RemoteSql(prepared.Plan));
        }
    }

    /// <summary>
    /// A host that names the source's schema once says the table's name alone. The connection's default
    /// schema has a table of that name too, and neither the scan nor a filter may read it.
    /// </summary>
    [Theory]
    [InlineData("duckdb", false)]
    [InlineData("duckdb", true)]
    [InlineData("duckdb, native", true)]
    [InlineData("postgresql", false)]
    [InlineData("postgresql", true)]
    public async Task A_table_found_in_the_sources_schema_is_read_there(string place, bool byName)
    {
        Skip(place);
        await using var engine = await EngineAsync(
            place, "sales", source => byName ? source.AddTable("deals") : source.DiscoverTables("sales"));

        foreach (var (sql, answer) in ((string, string)[])
            [
                ("SELECT id, qty FROM deals", "1:10 2:20 3:30"),
                ("SELECT SUM(qty) FROM deals WHERE desk = 'FX'", "30"),
            ])
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            Assert.True(await AnswerAsync(engine, prepared) == answer, $"{place}: {sql} did not answer {answer}");
        }
    }

    /// <summary>The default schema is still left off, so SQL over it reads as it did.</summary>
    [Theory]
    [InlineData("duckdb", "main")]
    [InlineData("postgresql", "public")]
    public async Task The_default_schema_is_not_written(string place, string schema)
    {
        Skip(place);
        await using var engine = await EngineAsync(place, schema, source => source.DiscoverTables(schema));

        var prepared = await engine.PrepareAsync(
            "SELECT id FROM deals WHERE qty = 999", ct: TestContext.Current.CancellationToken);
        Assert.Contains("FROM \"deals\"", Assert.Single(TenancyRemoteBindingTests.RemoteSql(prepared.Plan)), StringComparison.Ordinal);
        Assert.Equal("1 2 3", await AnswerAsync(engine, prepared));
    }

    private void Skip(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(
            place == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(
                    row => string.Join(":", row.Select(v => Convert.ToString(v ?? "NULL", CultureInfo.InvariantCulture)))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return string.Join(" ", rows);
    }

    private static int _databases;

    private async Task<ChalkEngine> EngineAsync(
        string place, string schema, Func<AdoSourceBuilder, AdoSourceBuilder> tables)
    {
        AdoSourceBuilder builder;
        if (place == "postgresql")
        {
            var connection = postgres.Fixture.CreateDatabase(
                "names_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            await using var create = new NpgsqlCommand(Tables, db);
            await create.ExecuteNonQueryAsync();
            builder = new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection, schema)
                .Dialect(DialectProfiles.PostgreSql)
                .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql));
        }
        else
        {
            var path = Path.Combine(Path.GetTempPath(), $"chalk-names-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
            _files.Add(path);
            await using (var db = new DuckDBConnection("DataSource=" + path))
            {
                await db.OpenAsync();
                await using var create = db.CreateCommand();
                create.CommandText = Tables;
                await create.ExecuteNonQueryAsync();
            }

            builder = place == "duckdb"
                ? new AdoSourceBuilder("db", DuckDBClientFactory.Instance, "DataSource=" + path, schema)
                    .Dialect(DialectProfiles.DuckDb)
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                : DuckDbSources.AddDuckDbSource("db", "DataSource=" + path, schema)
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb));
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "names-" + place,
                Sources = [tables(builder).Build()],
                Planner = sidecar.CreatePlanner(),
            },
            TestContext.Current.CancellationToken);
    }
}
