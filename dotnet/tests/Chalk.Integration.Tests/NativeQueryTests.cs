using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Incremental;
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
/// A query in the database's own SQL, registered as a table (D426): ChalkQL sends its text as it is and
/// puts filters, joins, limits and aggregates on top; <c>Build()</c> refuses one it can't be sure of; and
/// a policy on it holds, while an engine with policies refuses one that has none.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class NativeQueryTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private const string Tables =
        "CREATE TABLE trades(id INTEGER NOT NULL PRIMARY KEY, desk VARCHAR(10), qty INTEGER, price DECIMAL(12, 2), day DATE);"
        + " INSERT INTO trades VALUES (1, 'FX', 10, 1.25, '2026-01-01'), (2, 'FX', 20, 2.50, '2026-01-02'),"
        + " (3, 'RATES', 30, 3.75, '2026-01-01'), (4, 'RATES', 40, 5.00, '2026-01-03'), (5, NULL, 50, 6.25, '2026-01-03');"
        + " CREATE TABLE desks(name VARCHAR(10) NOT NULL, head VARCHAR(20));"
        + " INSERT INTO desks VALUES ('FX', 'Ann'), ('RATES', 'Bo');";

    /// <summary>
    /// The last trade of each desk. A comment holds an apostrophe and a <c>?</c>, a literal holds a
    /// <c>?</c>, and the last line is a comment: each would shift a value or swallow the rest of the
    /// statement if ChalkQL joined the lines or counted it.
    /// </summary>
    private const string Latest =
        """
        WITH ranked AS (            -- the newest first: isn't it?
            SELECT t.*, row_number() OVER (PARTITION BY desk ORDER BY day DESC, id DESC) AS place
            FROM trades t /* every desk's */
        )
        SELECT id, desk, qty, price, day, 'why?' AS note
        FROM ranked WHERE place = 1 -- that's all
        """;

    /// <summary>Each statement and its answer, rows sorted, columns joined with <c>:</c>.</summary>
    private static readonly (string Sql, string Answer)[] Statements =
    [
        ("SELECT id, desk, qty FROM latest", "2:FX:20 4:RATES:40 5:NULL:50"),
        ("SELECT id FROM latest WHERE desk = 'FX'", "2"),
        ("SELECT id, note FROM latest WHERE note = 'why?' AND qty > 30", "4:why? 5:why?"),
        ("SELECT COUNT(*), SUM(price) FROM latest WHERE desk IS NOT NULL", "2:7.50"),
        ("SELECT id FROM latest ORDER BY qty DESC LIMIT 1", "5"),
        ("SELECT desk, MAX(qty) FROM latest GROUP BY desk HAVING MAX(qty) > 20", "NULL:50 RATES:40"),
        ("SELECT l.id, d.head FROM latest l JOIN desks d ON d.name = l.desk WHERE l.qty < 40", "2:Ann"),
        ("SELECT a.id, b.id FROM latest a JOIN latest b ON a.id < b.id WHERE b.desk = 'RATES'", "2:4"),
        ("SELECT t.id FROM trades t WHERE EXISTS (SELECT 1 FROM latest l WHERE l.id = t.id) AND t.qty > 20", "4 5"),
        ("SELECT id FROM latest WHERE -(-qty) = 20", "2"),

        // Twice in one statement: a name shared by the two would compare a row with itself.
        ("SELECT a.id FROM latest a WHERE EXISTS (SELECT 1 FROM latest b WHERE b.qty > a.qty)", "2 4"),
        ("SELECT a.id FROM latest a WHERE NOT EXISTS (SELECT 1 FROM latest b WHERE b.qty > a.qty)", "5"),
        ("SELECT a.id FROM latest a WHERE EXISTS (SELECT 1 FROM latest b WHERE b.desk = a.desk AND b.id <> a.id)", ""),
        ("SELECT id FROM latest WHERE qty = (SELECT MAX(qty) FROM latest)", "5"),
        ("SELECT id FROM latest WHERE id IN (SELECT id FROM latest WHERE qty < 45) AND qty NOT IN (SELECT qty FROM latest WHERE id = 2)", "4"),
        ("SELECT a.id, b.id, c.id FROM latest a JOIN latest b ON b.id = a.id JOIN latest c ON c.qty = b.qty + 10", "4:4:5"),
        ("SELECT id FROM latest UNION ALL SELECT id FROM trades WHERE id = 1", "1 2 4 5"),
    ];

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _files.ForEach(File.Delete);
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string> Places => ["duckdb", "duckdb, native", "sqlite", "postgresql"];

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_native_query_is_read_as_a_table(string place)
    {
        Skip(place);
        await using var engine = await EngineAsync(await SourceAsync(place, s => WithLatest(s, place)));

        foreach (var (sql, answer) in Statements)
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            Assert.True(await AnswerAsync(engine, prepared) == answer, $"{place}: {sql} did not answer {answer}");

            // The filter, the join and the limit are the database's work, on top of the host's text as
            // the host wrote it. ChalkQL reads the arms of a UNION ALL apart.
            var sent = TenancyRemoteBindingTests.RemoteSql(prepared.Plan);
            Assert.Equal(sql.Contains("UNION ALL", StringComparison.Ordinal) ? 2 : 1, sent.Count);
            Assert.Contains("(" + Latest + "\n)", sent[0], StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Every column of it read, on both sides of a semi-join, so no select stands between the two: each
    /// has a name of its own, or a condition would compare a row with itself and hold for all.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task It_is_told_apart_from_itself(string place)
    {
        Skip(place);
        await using var engine = await EngineAsync(await SourceAsync(place, s => s.AddNativeQuery(
            "pair",
            "SELECT id, qty FROM trades",
            [new() { Name = "id", Type = ChalkType.Int32() }, new() { Name = "qty", Type = ChalkType.Int32(nullable: true) }],
            t => t.UniqueKey("id"))
            .AddNativeQuery("ids", "SELECT id FROM trades", [new() { Name = "id", Type = ChalkType.Int32() }])));

        foreach (var (sql, answer) in ((string, string)[])
            [
                ("SELECT id FROM ids a WHERE EXISTS (SELECT 1 FROM ids b WHERE b.id > a.id)", "1 2 3 4"),
                ("SELECT id FROM ids a WHERE NOT EXISTS (SELECT 1 FROM ids b WHERE b.id > a.id)", "5"),
                ("SELECT id FROM ids a WHERE EXISTS (SELECT 1 FROM ids b WHERE b.id = a.id AND b.id <> a.id)", ""),
                ("SELECT id FROM ids a WHERE EXISTS (SELECT 1 FROM ids b WHERE b.id = a.id) AND NOT EXISTS (SELECT 1 FROM ids c WHERE c.id < a.id)", "1"),
                ("SELECT a.id, b.id FROM ids a JOIN ids b ON b.id = a.id + 3", "1:4 2:5"),
                ("SELECT * FROM pair a WHERE EXISTS (SELECT 1 FROM pair b WHERE b.qty = a.qty + 10)", "1:10 2:20 3:30 4:40"),
                ("SELECT * FROM pair a WHERE NOT EXISTS (SELECT 1 FROM pair b WHERE b.qty = a.qty + 10)", "5:50"),
                ("SELECT * FROM pair a WHERE EXISTS (SELECT 1 FROM pair b WHERE b.qty > a.qty AND b.id = a.id + 1)", "1:10 2:20 3:30 4:40"),
                ("SELECT * FROM pair a WHERE EXISTS (SELECT 1 FROM pair b WHERE b.id = a.qty)", ""),
                ("SELECT * FROM pair WHERE id IN (SELECT qty FROM pair)", ""),
                ("SELECT * FROM pair WHERE id NOT IN (SELECT qty FROM pair WHERE qty IS NOT NULL) AND id > 4", "5:50"),
                ("SELECT * FROM pair a WHERE EXISTS (SELECT 1 FROM pair b WHERE b.id = a.qty) OR EXISTS (SELECT 1 FROM pair c WHERE c.id > a.id + 3)", "1:10"),
                ("SELECT * FROM (SELECT * FROM pair a WHERE EXISTS (SELECT 1 FROM pair b WHERE b.id = a.id + 1)) x WHERE EXISTS (SELECT 1 FROM pair c WHERE c.id = x.id + 3)", "1:10 2:20"),
            ])
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            foreach (var sent in TenancyRemoteBindingTests.RemoteSql(prepared.Plan))
            {
                TestContext.Current.SendDiagnosticMessage("{0} | {1}", place, sent.ReplaceLineEndings(" "));
            }

            Assert.True(await AnswerAsync(engine, prepared) == answer, $"{place}: {sql} did not answer {answer}");
        }
    }

    /// <summary>Values bound around the text reach their own markers, a bound limit among them.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task Values_bound_around_the_text_reach_their_own_markers(string place)
    {
        Skip(place);
        await using var engine = await EngineAsync(await SourceAsync(place, s => WithLatest(s, place)));

        foreach (var (sql, values, answer) in ((string, object?[], string)[])
            [
                ("SELECT id FROM latest WHERE desk = ? AND qty = ?", ["RATES", 40], "4"),
                ("SELECT id FROM latest WHERE qty - (-1) = ? OR note = ?", [21, "no"], "2"),
                ("SELECT id FROM latest WHERE qty > ? ORDER BY qty LIMIT ?", [10, 2], "2 4"),
                ("SELECT id FROM latest WHERE qty > ? AND note <> '\u0001 a\n  b \u0002 ?'", [30], "4 5"),
                ("SELECT t.id FROM trades t JOIN latest l ON l.id = t.id WHERE t.qty > ? AND l.desk = ?", [5, "FX"], "2"),
            ])
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            Assert.True(await AnswerAsync(engine, prepared, values) == answer, $"{place}: {sql} did not answer {answer}");
        }
    }

    /// <summary>Keys from another source are looked up in it, a call's keys bound into the text around it.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task It_joins_another_source(string place)
    {
        Skip(place);
        var limits = new PocoSourceBuilder("mem", "mem").AddTable("limits", (IReadOnlyList<Limit>)[new(2, 200), new(5, 500), new(9, 900)]).Build();
        await using var engine = await EngineAsync(
            await SourceAsync(place, s => WithLatest(s, place, rows: 1_000_000)), limits);

        var prepared = await engine.PrepareAsync(
            "SELECT m.Cap, l.qty FROM mem.limits m JOIN latest l ON l.id = m.Id WHERE l.note = 'why?'",
            ct: TestContext.Current.CancellationToken);
        Assert.Equal("200:20 500:50", await AnswerAsync(engine, prepared));
        Assert.Contains("IN (?)", Assert.Single(TenancyRemoteBindingTests.RemoteSql(prepared.Plan)), StringComparison.Ordinal);
    }

    private sealed record Limit(int Id, int Cap);

    /// <summary>The columns are the database's answer, exact in kind and size.</summary>
    [Theory]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task The_columns_are_the_databases_answer(string place)
    {
        Skip(place);
        var source = await SourceAsync(place, s => s.AddNativeQuery(
            "shape",
            "SELECT id, desk, price, CAST(price * 2 AS DECIMAL(14, 3)) AS twice, CAST(qty AS DECIMAL(9, 0)) AS whole, day,"
            + " CAST(day AS TIMESTAMP) AS at, qty > 20 AS big, CAST(qty AS BIGINT) AS n, CAST(qty AS DOUBLE PRECISION) AS d FROM trades;"));

        Assert.Equal(
            [
                ("id", TypeKind.I32, 0, 0), ("desk", TypeKind.String, 0, 0), ("price", TypeKind.Decimal, 12, 2),
                ("twice", TypeKind.Decimal, 14, 3), ("whole", TypeKind.Decimal, 9, 0), ("day", TypeKind.Date, 0, 0),
                ("at", TypeKind.Timestamp, 6, 0), ("big", TypeKind.Bool, 0, 0), ("n", TypeKind.I64, 0, 0), ("d", TypeKind.Fp64, 0, 0),
            ],
            Table(source, "shape").Columns.Select(c => (c.Name, c.Type.Kind, (int)c.Type.Precision, (int)c.Type.Scale)));
        Assert.All(Table(source, "shape").Columns, c => Assert.True(c.Type.Nullable));

        await using var engine = await EngineAsync(source);
        var prepared = await engine.PrepareAsync(
            "SELECT twice, whole, big FROM shape WHERE twice = 5.000", ct: TestContext.Current.CancellationToken);
        Assert.Equal("5.000:20:False", await AnswerAsync(engine, prepared));
    }

    /// <summary>Asking for the columns runs nothing: each of these fails or takes a second when it runs.</summary>
    [Theory]
    [InlineData("duckdb", "SELECT error('ran') AS x FROM trades")]
    [InlineData("duckdb", "SELECT max(error('ran')) AS x FROM trades")]
    [InlineData("postgresql", "SELECT 1 / (id - id) AS x FROM trades")]
    [InlineData("postgresql", "SELECT sum(1 / (id - id)) AS x FROM trades ORDER BY 1")]
    public async Task Build_does_not_run_the_query(string place, string sql)
    {
        Skip(place);
        var source = await SourceAsync(place, s => s.AddNativeQuery("trap", sql));
        Assert.Equal("x", Assert.Single(Table(source, "trap").Columns).Name);

        await using var engine = await EngineAsync(source);
        var prepared = await engine.PrepareAsync("SELECT x FROM trap", ct: TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<SourceExecutionException>(() => AnswerAsync(engine, prepared));
    }

    /// <summary>Each refused by <c>Build()</c>, saying what to write instead.</summary>
    [Theory]
    [InlineData("duckdb", "SELECT id FROM trades WHERE id = ?", "outside quotes and comments")]
    [InlineData("duckdb", "SELECT id FROM trades WHERE id = $1", "holds '$1'")]
    [InlineData("duckdb", "SELECT id FROM trades WHERE id = $p0", "holds '$p0'")]
    [InlineData("duckdb", "SELECT id, id FROM trades; SELECT 2", "the database refused it")]
    [InlineData("duckdb", "DELETE FROM trades RETURNING id", "the database refused it")]
    [InlineData("duckdb", "SELECT id FROM nowhere", "nowhere")]
    [InlineData("duckdb", "SELECT [id] AS ids FROM trades", "column 'ids' is INTEGER[]")]
    [InlineData("duckdb", "SELECT id FROM trades -- 'open\n WHERE desk = 'x", "leaves a quote or a comment open")]
    [InlineData("duckdb", "SELECT id FROM trades /* open", "leaves a quote or a comment open")]
    [InlineData("sqlite", "SELECT id, qty * 2 AS twice FROM trades", "column 'twice' is computed")]
    [InlineData("sqlite", "SELECT price FROM trades", "column 'price' is a decimal")]
    [InlineData("sqlite", "PRAGMA table_info('trades')", "the database refused it")]
    [InlineData("postgresql", "SELECT id FROM trades WHERE jsonb_build_object('k', id) ? 'k'", "jsonb_exists(doc, 'key')")]
    [InlineData("postgresql", "SELECT id FROM trades WHERE id = $1", "holds '$1'")]
    [InlineData("postgresql", "SELECT id FROM trades WHERE id = @p0", "holds '@p0'")]
    [InlineData("postgresql", "SELECT price * 2 AS twice FROM trades", "column 'twice' is numeric with no size")]
    [InlineData("postgresql", "SELECT CAST(price AS NUMERIC(50, 2)) AS wide FROM trades", "ChalkQL holds 38")]
    [InlineData("postgresql", "SELECT a.id, b.id FROM trades a JOIN trades b ON a.id = b.id", "two columns are called 'id'")]
    [InlineData("postgresql", "SELECT id + 1 FROM trades", "column 1 has no name")]
    [InlineData("postgresql", "SHOW server_version", "the database refused it")]
    [InlineData("postgresql", "WITH gone AS (DELETE FROM trades RETURNING id) SELECT id FROM gone", "the database refused it")]
    public async Task Build_refuses_what_it_cannot_be_sure_of(string place, string sql, string because)
    {
        Skip(place);
        var refused = await Assert.ThrowsAsync<CatalogValidationException>(
            () => SourceAsync(place, s => s.AddNativeQuery("odd", sql)));
        Assert.Equal(ChalkErrorCodes.InvalidNativeQuery, refused.Code);
        Assert.Contains("native query 'odd'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(because, refused.Message, StringComparison.Ordinal);
    }

    /// <summary>PostgreSQL's function for its <c>?</c> operator, and what only looks like a marker, are taken.</summary>
    [Fact]
    public async Task PostgreSql_text_that_only_looks_like_a_marker_is_taken()
    {
        Skip("postgresql");
        await using var engine = await EngineAsync(await SourceAsync("postgresql", s => s.AddNativeQuery(
            "docs",
            "SELECT id, '$1 @p0'::text AS label, (ARRAY[id, qty])[1:2]::text AS pair FROM trades"
            + " WHERE jsonb_exists(jsonb_build_object('k', id), 'k') AND id = 1")));
        var prepared = await engine.PrepareAsync(
            "SELECT id, label, pair FROM docs WHERE label = ?", ct: TestContext.Current.CancellationToken);
        Assert.Equal("1:$1 @p0:{1,10}", await AnswerAsync(engine, prepared, "$1 @p0"));
    }

    /// <summary>
    /// PostgreSQL compares <c>citext</c>, <c>character(n)</c> and a column under a case-blind collation
    /// its own way, so ChalkQL compares them itself, as it does for a table's.
    /// </summary>
    [Fact]
    public async Task PostgreSql_text_compared_its_own_way_is_compared_in_ChalkQL()
    {
        Skip("postgresql");
        await using var engine = await EngineAsync(await SourceAsync(
            "postgresql",
            s => s.AddNativeQuery(
                "names", "SELECT id, desk COLLATE blind AS loose, desk COLLATE \"C\" AS strict, desk::character(5) AS padded FROM trades"),
            "CREATE COLLATION blind (provider = icu, locale = 'und-u-ks-level2', deterministic = false)"));

        foreach (var (sql, answer, sent) in ((string, string, bool)[])
            [
                ("SELECT id FROM names WHERE strict = 'FX'", "1 2", true),
                ("SELECT id FROM names WHERE strict = 'fx'", "", true),
                ("SELECT id FROM names WHERE loose = 'fx'", "", false),
                ("SELECT id FROM names WHERE loose = 'FX'", "1 2", false),
                ("SELECT id FROM names WHERE padded = 'RATES'", "3 4", false),
            ])
        {
            var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
            Assert.True(await AnswerAsync(engine, prepared) == answer, $"{sql} did not answer {answer}");
            Assert.Equal(sent, Assert.Single(TenancyRemoteBindingTests.RemoteSql(prepared.Plan)).Contains(" WHERE ", StringComparison.Ordinal));
        }
    }

    /// <summary>With the host's own columns nothing is asked, and what they say is held to.</summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task The_hosts_own_columns_are_taken_without_asking(string place)
    {
        Skip(place);
        ColumnDescriptor[] columns =
        [
            new() { Name = "id", Type = ChalkType.Int32() },
            new() { Name = "twice", Type = ChalkType.Int64(nullable: true) },
        ];
        var asked = 0;
        await using var engine = await EngineAsync(
            await SourceAsync(place, s => s.AddNativeQuery("doubled", "SELECT id, qty * 2 AS twice FROM trades", columns), opened: () => asked++));
        Assert.Equal(0, asked);

        var prepared = await engine.PrepareAsync("SELECT id FROM doubled WHERE twice > 70", ct: TestContext.Current.CancellationToken);
        Assert.Equal("4 5", await AnswerAsync(engine, prepared));
    }

    /// <summary>A refresh asks again: a column the query gained is there, and one it lost is refused by name.</summary>
    [Fact]
    public async Task A_refresh_reads_the_columns_again()
    {
        Skip("duckdb");
        var ct = TestContext.Current.CancellationToken;
        var source = await SourceAsync("duckdb", s => s.AddNativeQuery("everything", "FROM desks"));
        await using var engine = await EngineAsync(source);
        await ExecuteAsync("ALTER TABLE desks ADD COLUMN floor INTEGER DEFAULT 7");

        await Assert.ThrowsAnyAsync<ChalkException>(async () => await engine.PrepareAsync("SELECT floor FROM everything", ct: ct));
        await engine.RefreshAsync();
        Assert.Equal("7 7", await AnswerAsync(engine, await engine.PrepareAsync("SELECT floor FROM everything", ct: ct)));
    }

    /// <summary>A standing view reads it as it reads a table: again after each refresh of its source.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_standing_view_reads_it(string place)
    {
        Skip(place);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync(await SourceAsync(place, s => WithLatest(s, place)));
        await using var view = await engine.MaterializeAsync(
            "SELECT id, qty FROM latest WHERE desk IS NOT NULL",
            new ViewOptions<Number, Number>
            {
                Key = ["id"],
                LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                DatabaseReads = ViewDatabaseReads.WhenRefreshed,
                Map = static (in ViewRow row, out Number key, out Number value) =>
                {
                    key = new Number { Value = row.GetInt32(0) };
                    value = new Number { Value = row.GetInt32(1) };
                },
            },
            ct);
        Assert.Equal("2:20 4:40", Drained(view));

        await ExecuteAsync("INSERT INTO trades VALUES (6, 'FX', 60, 7.50, '2026-01-09')");
        await engine.RefreshAsync(ct);
        await view.UpdateAsync(ct);
        Assert.Equal("4:40 6:60", Drained(view));
    }

    private struct Number
    {
        public int Value;
    }

    private static string Drained(StandingView<Number, Number> view)
    {
        var rows = new Rows();
        var cursor = ViewCursor.Start;
        Assert.Equal(DrainOutcome.Complete, view.Drain(ref cursor, rows));
        return string.Join(" ", rows.Held.Select(r => $"{r.Key}:{r.Value}"));
    }

    private sealed class Rows : IViewSink<Number, Number>
    {
        public SortedDictionary<int, int> Held { get; } = [];

        public void Reset() => Held.Clear();

        public void Upsert(in Number key, in Number row) => Held[key.Value] = row.Value;

        public void Delete(in Number key) => Held.Remove(key.Value);

        public void Commit(long version, uint checksum)
        {
        }
    }

    /// <summary>A discovered table of the same name gives way, a registered one is a clash, and nothing is counted.</summary>
    [Fact]
    public async Task It_replaces_a_discovered_table_of_its_name_and_is_never_counted()
    {
        Skip("duckdb");
        var source = await SourceAsync("duckdb", s => s
            .AddNativeQuery("desks", "SELECT name FROM desks WHERE name = 'FX'")
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables());
        Assert.Equal(["name"], Table(source, "desks").Columns.Select(c => c.Name));
        Assert.Equal(-1, Table(source, "desks").RowCount);
        Assert.Equal(5, Table(source, "trades").RowCount);

        await using var engine = await EngineAsync(source);
        Assert.Equal("FX", await AnswerAsync(
            engine, await engine.PrepareAsync("SELECT name FROM desks", ct: TestContext.Current.CancellationToken)));

        var clash = await Assert.ThrowsAsync<InvalidOperationException>(() => SourceAsync("duckdb", s => s
            .AddNativeQuery("one", "SELECT 1 AS a").AddNativeQuery("ONE", "SELECT 2 AS a")));
        Assert.Contains("more than once", clash.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A row rule, a withheld column and a masked one hold. The same text as a view in the database, under
    /// the same policy, answers every statement alike: what holds for a table holds for a native query.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_policy_on_it_holds_as_it_does_for_a_table(string place)
    {
        Skip(place);
        var policy = new TableEntitlementDescriptor
        {
            RowPredicate = "desk = 'FX' OR qty = 50",
            DefaultDisclosure = Chalk.Entitlements.Disclosure.Full,
            Columns =
            [
                new ColumnEntitlementDescriptor { Column = 3, Otherwise = Chalk.Entitlements.Disclosure.None },
                new ColumnEntitlementDescriptor
                {
                    Column = 5,
                    Rules = [new Chalk.Entitlements.DisclosureRule { When = "qty > 0", Then = Chalk.Entitlements.Disclosure.Masked }],
                    Mask = "'***'",
                },
            ],
        };
        var source = await SourceAsync(
            place,
            s => s
                .AddNativeQuery("latest", Latest, LatestColumns)
                .AddTable("latest_view", LatestColumns, "latest_view")
                .AddTable(
                    "desks",
                    [
                        new() { Name = "name", Type = ChalkType.String() },
                        new() { Name = "head", Type = ChalkType.String(nullable: true) },
                    ],
                    "desks")
                .Entitlement("latest", policy)
                .Entitlement("latest_view", policy),
            "CREATE VIEW latest_view AS " + Latest);
        await using var engine = await EngineAsync(source);

        // Every price is NULL to this caller. Sorted by the price itself, the two with a limit would answer 5 and 2.
        foreach (var (sql, answer) in ((string, string)[])
            [
                ("SELECT id FROM latest", "2 5"),
                ("SELECT COUNT(*) FROM latest", "2"),
                ("SELECT id FROM latest WHERE qty = 40 OR 1 = 1", "2 5"),
                ("SELECT id, note FROM latest", "2:*** 5:***"),
                ("SELECT id FROM latest WHERE note = 'why?'", ""),
                ("SELECT l.id, d.head FROM desks d LEFT JOIN latest l ON d.name = l.desk", "2:Ann NULL:Bo"),
                ("SELECT id, price FROM latest", "2:NULL 5:NULL"),
                ("SELECT id FROM latest WHERE price > 1", ""),
                ("SELECT id FROM latest ORDER BY price DESC, id LIMIT 1", "2"),
                ("SELECT id FROM latest ORDER BY price, id DESC LIMIT 1", "5"),
                ("SELECT MAX(price) FROM latest", "NULL"),
                ("SELECT note, COUNT(*) FROM latest GROUP BY note", "***:2"),
            ])
        {
            var ofTheView = sql.Replace(" latest", " latest_view", StringComparison.Ordinal);
            Assert.True(await AnswerAsync(engine, await EntitledAsync(engine, sql)) == answer, $"{place}: {sql} did not answer {answer}");
            Assert.True(await AnswerAsync(engine, await EntitledAsync(engine, ofTheView)) == answer, $"{place}: {ofTheView} did not answer {answer}");
        }
    }

    /// <summary>
    /// A policy of tenancies and roles governs a native query as it does a table: by a column of its own
    /// (<c>by_desk</c>) or through a foreign key to a table that has one (<c>latest</c>). Two callers of
    /// two desks and two roles each read their own, in a plan made for the caller and in the one they
    /// share, and the policy's own prediction agrees with each plan.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_tenancy_policy_governs_it(string place)
    {
        Skip(place);
        var ct = TestContext.Current.CancellationToken;
        async Task<AdoSource> SourceWith(TenancyEntitlements? policy)
        {
            return (AdoSource)await SourceAsync(place, s =>
            {
                ColumnDescriptor id = new() { Name = "id", Type = ChalkType.Int32() };
                ColumnDescriptor desk = new() { Name = "desk", Type = ChalkType.String(nullable: true) };
                s.AddTable("trades", [id, desk], "trades")
                    .AddTable("desks", [new() { Name = "name", Type = ChalkType.String() }], "desks", t => t.UniqueKey("name"))
                    .AddNativeQuery("latest", Latest, LatestColumns, t => t.UniqueKey("id").ForeignKey("desk", ["desk"], "desks", ["name"]))
                    .AddNativeQuery(
                        "by_desk",
                        "SELECT desk, CAST(SUM(qty) AS BIGINT) AS total FROM trades GROUP BY desk",
                        [desk, new() { Name = "total", Type = ChalkType.Int64(nullable: true) }]);
                foreach (var table in (string[])["trades", "desks", "latest", "by_desk"])
                {
                    if (policy?.For(place == "postgresql" ? "public" : "main", table) is { } rules)
                    {
                        s.Entitlement(table, rules);
                    }
                }

                return s;
            });
        }

        var bare = new Chalk.Catalog.CatalogContext { ContextId = "desks", Epoch = 1, Schemas = [(await SourceWith(null)).DescribeSchema()] };
        var policy = TenancyPolicy.Declare(bare);
        var source = policy.Source(bare.Schemas[0].Name);
        var desk = policy.Tenancy("desk");
        var trader = policy.Role("trader");
        var viewer = policy.Role("viewer");
        foreach (var (name, column) in ((string, string)[])[("trades", "desk"), ("desks", "name"), ("by_desk", "desk")])
        {
            var table = source.Table(name);
            table.Tenancy(t => t.Direct(desk, table.Column(column)));
        }

        var latest = source.Table("latest");
        latest.Tenancy(t => t.Inherited(desk).Through(source.Table("desks")))
            .Access(latest.Column("note"), [trader], Verdict.Full)
            .Access(new AccessRule { Roles = [viewer], Column = latest.Column("note"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: '***'") });
        var compiled = policy.Compile(bare);

        TenancyPrincipal Caller(int user, string on, Role role) => new() { User = user, MaskKey = "k", Grants = [Grant.ForTenancy(desk, on, role)] };
        var ann = Caller(1, "FX", trader);
        var bo = Caller(2, "RATES", viewer);
        await using var engine = await EngineAsync(await SourceWith(compiled));
        foreach (var (sql, annReads, boReads) in ((string, string, string)[])
            [
                ("SELECT id, desk, note FROM latest", "2:FX:why?", "4:RATES:***"),
                ("SELECT COUNT(*) FROM latest", "1", "1"),
                ("SELECT id FROM latest WHERE note = 'why?' OR id = 4", "2", "4"),
                ("SELECT desk, total FROM by_desk", "FX:30", "RATES:70"),
                ("SELECT SUM(total) FROM by_desk", "30", "70"),
                ("SELECT t.id, l.id FROM trades t JOIN latest l ON l.desk = t.desk", "1:2 2:2", "3:4 4:4"),
            ])
        {
            var shared = await engine.WithEntitlements().PrepareAsync(sql, compiled.Bind(ann).Shape(), ct: ct);
            foreach (var (caller, reads) in ((TenancyPrincipal, string)[])[(ann, annReads), (bo, boReads)])
            {
                var own = await engine.WithEntitlements().PrepareAsync(sql, compiled.Bind(caller), ct: ct);
                Assert.True(await AnswerAsync(engine, own.Query) == reads, $"{place}: {sql} did not answer {reads}");
                Assert.Empty(compiled.Reconcile(own.Plan, caller));

                await using var run = await engine.ExecuteAsync(shared.Query, compiled.Bind(caller), ct: ct);
                Assert.True(await RowsAsync(run) == reads, $"{place}: {sql}, by the shared plan, did not answer {reads}");
            }
        }
    }

    /// <summary>
    /// The policies on the tables a query reads don't reach it, so with any policy in the engine, on this
    /// source or another, a native query has its own or says it is public.
    /// </summary>
    [Fact]
    public async Task An_engine_with_a_policy_refuses_a_native_query_without_one()
    {
        Skip("duckdb");
        var closed = new TableEntitlementDescriptor { RowPredicate = "desk = 'FX'" };
        AdoSourceBuilder All(AdoSourceBuilder s, Action<AdoTableBuilder>? configure = null) =>
            s.AddNativeQuery("all_trades", "SELECT * FROM trades", configure);

        var sameSource = await Assert.ThrowsAsync<CatalogValidationException>(() => SourceAsync(
            "duckdb", s => All(s).DiscoverTables().Entitlement("trades", closed)));
        Assert.Equal(ChalkErrorCodes.MissingEntitlement, sameSource.Code);
        Assert.Contains("'all_trades' is a native query with no access policy", sameSource.Message, StringComparison.Ordinal);

        var open = await SourceAsync("duckdb", s => All(s));
        var other = await SourceAsync("duckdb", s => s.DiscoverTables("main").Entitlement("trades", closed), id: "other");
        var otherSource = await Assert.ThrowsAnyAsync<ChalkException>(() => EngineAsync(open, other));
        Assert.Equal(ChalkErrorCodes.MissingEntitlement, otherSource.Code);

        await using var engine = await EngineAsync(await SourceAsync(
            "duckdb", s => All(s, t => t.Public()).DiscoverTables().Entitlement("trades", closed)));
        Assert.Equal("5", await AnswerAsync(engine, await EntitledAsync(engine, "SELECT COUNT(*) FROM all_trades")));
        Assert.Equal("2", await AnswerAsync(engine, await EntitledAsync(engine, "SELECT COUNT(*) FROM trades")));
    }

    /// <summary>What ChalkQL's SQL can't say, on the database that can.</summary>
    [Fact]
    public async Task DuckDb_says_what_ChalkQL_cannot()
    {
        Skip("duckdb");
        await using var engine = await EngineAsync(await SourceAsync("duckdb", s => s
            .AddNativeQuery("first_trades", "FROM trades QUALIFY row_number() OVER (PARTITION BY desk ORDER BY id) = 1")
            .AddNativeQuery("by_desk", "PIVOT (SELECT desk, qty FROM trades WHERE desk IS NOT NULL) ON desk USING sum(qty)::BIGINT")
            .AddNativeQuery("tables", "SHOW TABLES")));
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("1 3 5", await AnswerAsync(engine, await engine.PrepareAsync("SELECT id FROM first_trades", ct: ct)));
        Assert.Equal("70", await AnswerAsync(engine, await engine.PrepareAsync("SELECT RATES FROM by_desk WHERE FX < 50", ct: ct)));
        Assert.Equal("desks", await AnswerAsync(engine, await engine.PrepareAsync("SELECT name FROM tables WHERE name LIKE 'd%'", ct: ct)));
    }

    /// <summary>
    /// A tenancy policy that calls a native query unrestricted gives it no rules, which reads the same as
    /// one nobody thought of. So it is refused until it is marked public as well.
    /// </summary>
    [Fact]
    public async Task One_a_tenancy_policy_leaves_unrestricted_is_marked_public_too()
    {
        Skip("duckdb");
        Task<ISourceRuntime> SourceWith(TenancyEntitlements? policy, bool isPublic) => SourceAsync("duckdb", s =>
        {
            s.DiscoverTables().AddNativeQuery("days", "SELECT DISTINCT day FROM trades", t => _ = isPublic ? t.Public() : t);
            foreach (var table in (string[])["trades", "days"])
            {
                if (policy?.For("main", table) is { } rules)
                {
                    s.Entitlement(table, rules);
                }
            }

            return s;
        });

        var bare = new Chalk.Catalog.CatalogContext { ContextId = "days", Epoch = 1, Schemas = [(await SourceWith(null, false)).DescribeSchema()] };
        var policy = TenancyPolicy.Declare(bare);
        var trades = policy.Source("main").Table("trades");
        trades.Tenancy(t => t.Direct(policy.Tenancy("desk"), trades.Column("desk")));
        policy.Source("main").Table("days").Unrestricted();
        policy.Source("main").Table("desks").Unrestricted();
        var compiled = policy.Compile(bare);

        var refused = await Assert.ThrowsAsync<CatalogValidationException>(() => SourceWith(compiled, isPublic: false));
        Assert.Equal(ChalkErrorCodes.MissingEntitlement, refused.Code);
        Assert.Contains("'days'", refused.Message, StringComparison.Ordinal);
        await using var engine = await EngineAsync(await SourceWith(compiled, isPublic: true));
        Assert.Equal("3", await AnswerAsync(engine, await EntitledAsync(engine, "SELECT COUNT(*) FROM days")));
    }

    private static AdoSourceBuilder WithLatest(AdoSourceBuilder source, string place, long rows = 3)
    {
        Action<AdoTableBuilder> configure = table => table.UniqueKey("id").RowCount(rows).Public();
        source = source.AddTable("trades").AddTable("desks");

        // SQLite gives a decimal no size and a literal no type, so there the host says the columns.
        return place == "sqlite"
            ? source.AddNativeQuery("latest", Latest, LatestColumns, configure)
            : source.AddNativeQuery("latest", Latest, configure);
    }

    private static ColumnDescriptor[] LatestColumns =>
    [
        new() { Name = "id", Type = ChalkType.Int32() },
        new() { Name = "desk", Type = ChalkType.String(nullable: true) },
        new() { Name = "qty", Type = ChalkType.Int32(nullable: true) },
        new() { Name = "price", Type = ChalkType.Decimal(12, 2, nullable: true) },
        new() { Name = "day", Type = ChalkType.Date(nullable: true) },
        new() { Name = "note", Type = ChalkType.String(nullable: true) },
    ];

    private static TableDescriptor Table(ISourceRuntime source, string name) =>
        source.DescribeSchema().Tables.Single(t => t.Name == name);

    private void Skip(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(
            place == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    private static async Task<string> AnswerAsync(ChalkEngine engine, PreparedQuery prepared, params object?[] values)
    {
        await using var run = await engine.ExecuteAsync(
            prepared, (IReadOnlyList<object?>)values, ct: TestContext.Current.CancellationToken);
        return await RowsAsync(run);
    }

    private static async Task<string> RowsAsync(QueryExecution run)
    {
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

    /// <summary>A statement prepared for a caller, whose context holds nothing these policies ask for.</summary>
    private static async Task<PreparedQuery> EntitledAsync(ChalkEngine engine, string sql)
    {
        var caller = new RequestContext
        {
            Lists = new Dictionary<string, ContextRelation>(StringComparer.Ordinal)
            {
                ["unused"] = new() { Columns = ["id"], Rows = [[1]], ColumnTypes = [ChalkType.Int32()] },
            },
        };
        return (await engine.WithEntitlements().PrepareAsync(sql, caller, ct: TestContext.Current.CancellationToken)).Query;
    }

    private static int _databases;
    private Func<System.Data.Common.DbConnection>? _open;

    private async Task ExecuteAsync(string sql)
    {
        await using var db = _open!();
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<ISourceRuntime> SourceAsync(
        string place, Func<AdoSourceBuilder, AdoSourceBuilder> tables, string? also = null, Action? opened = null, string id = "db")
    {
        string connection;
        var profile = place switch
        {
            "postgresql" => DialectProfiles.PostgreSql,
            "sqlite" => DialectProfiles.Sqlite,
            _ => DialectProfiles.DuckDb,
        };
        if (place == "postgresql")
        {
            connection = postgres.Fixture.CreateDatabase(
                "native_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
            _open = () => new NpgsqlConnection(connection);
        }
        else
        {
            var path = Path.Combine(Path.GetTempPath(), $"chalk-native-{Environment.ProcessId}-{Guid.NewGuid():N}.db");
            _files.Add(path);
            connection = "Data Source=" + path;
            _open = place == "sqlite" ? () => new SqliteConnection(connection) : () => new DuckDBConnection(connection);
        }

        await ExecuteAsync(Tables);
        if (also is not null)
        {
            await ExecuteAsync(also);
        }

        var open = _open;
        var builder = place == "duckdb, native"
            ? DuckDbSources.AddDuckDbSource(id, connection, id == "db" ? "main" : id)
            : new AdoSourceBuilder(
                id,
                () =>
                {
                    opened?.Invoke();
                    return open();
                },
                id != "db" ? id : place == "postgresql" ? "public" : "main").Dialect(profile);
        return tables(builder.Capabilities(AdoCapabilities.For(profile))).Build();
    }

    private async Task<ChalkEngine> EngineAsync(params ISourceRuntime[] sources) => await ChalkEngine.CreateAsync(
        new ChalkEngineOptions { ContextId = "native-" + Guid.NewGuid().ToString("N"), Sources = sources, Planner = sidecar.CreatePlanner() },
        TestContext.Current.CancellationToken);
}
