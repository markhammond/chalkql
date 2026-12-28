using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Execution;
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
/// F519: a join of two sources is often answered by asking the second for the keys the first has. The
/// second is asked for plain columns, and what the statement or a policy makes of them is computed
/// above the join. That step was left out, so <c>-m.price</c> was the price and a masked column was
/// read raw. Each statement is asked under every strategy, of every kind of database.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class LookedUpColumnTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private const string Join = "FROM own.orders o JOIN db.members m ON o.member = m.id";
    private const string AsOf = "FROM own.orders o ASOF JOIN db.members m MATCH_CONDITION o.member >= m.id ON m.company = 'acme'";
    private const string Left = "FROM own.orders o LEFT JOIN db.members m ON o.member = m.id";

    // Many members no order has, so that asking by key is worth it.
    private const string Script = """
        CREATE TABLE members(id INTEGER NOT NULL PRIMARY KEY, company VARCHAR(10) NOT NULL, name VARCHAR(20) NOT NULL, note VARCHAR(20), price DECIMAL(10,2) NOT NULL, qty INTEGER);
        INSERT INTO members VALUES (1, 'acme', 'Alice secret', 'Secret one', 1.25, 5), (2, 'acme', 'Bob secret', 'Other secret', 2.50, NULL), (3, 'acme', 'Cat secret', NULL, 4.00, 7), (4, 'rival', 'Dan secret', 'Rival secret', 8.00, 9);
        INSERT INTO members WITH RECURSIVE n(i) AS (SELECT 100 UNION ALL SELECT i + 1 FROM n WHERE i < 4000) SELECT i, 'rival', 'Eve secret', 'Rival secret', 16.00, 11 FROM n;
        """;

    private sealed record Order(int Id, int? Member, [property: ChalkColumn(Precision = 10, Scale = 2)] decimal Price);

    private static readonly Order[] Orders = [new(10, 1, 1m), new(20, 2, 2m), new(30, 9, 3m), new(40, null, 4m), new(50, 3, 5m)];

    private readonly List<IAsyncDisposable> _held = [];
    private readonly List<string> _files = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>How the join is answered. An adaptive join plans both ways and picks one when it runs.</summary>
    public enum Way
    {
        ByCost,
        Local,
        Lookup,
        Broadcast,
        AdaptiveByKey,
        AdaptiveWhole,

        /// <summary>The reference executor, which is sent nothing pushed down.</summary>
        Reference,
    }

    public static MatrixTheoryData<string, Way> Ways => new(["sqlite", "duckdb", "postgres"], Enum.GetValues<Way>());

    public static TheoryData<string, Way, string> Used()
    {
        var used = new TheoryData<string, Way, string>();
        foreach (var place in (string[])["sqlite", "duckdb", "postgres"])
        {
            used.Add(place, Way.Local, "HashJoin");
            used.Add(place, Way.Lookup, "LookupJoin");
            used.Add(place, Way.AdaptiveByKey, "AdaptiveJoin Lookup");
            used.Add(place, Way.AdaptiveWhole, "AdaptiveJoin Local");
        }

        used.Add("duckdb", Way.Broadcast, "LookupJoin");
        return used;
    }

    /// <summary>What a statement makes of the looked-up columns, in each clause.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task What_a_statement_makes_of_a_looked_up_column_is_computed(string place, Way way)
    {
        await using var engine = await EngineAsync(way, await SourceAsync(place, way, null));
        (string Sql, string Rows)[] asked =
        [
            ($"SELECT o.id, -m.price {Join}", "10,-1.25 20,-2.5 50,-4"),
            ($"SELECT o.id, m.price * 2, m.price {Join}", "10,2.5,1.25 20,5,2.5 50,8,4"),
            ($"SELECT o.id, m.id + 1 {Join}", "10,2 20,3 50,4"),
            ($"SELECT o.id, m.qty * 2 {Join}", "10,10 20,NULL 50,14"),
            ($"SELECT o.id, ABS(m.price - 2), m.id {Join}", "10,0.75,1 20,0.5,2 50,2,3"),
            ($"SELECT o.id, COALESCE(m.qty, 0) {Join}", "10,5 20,0 50,7"),
            ($"SELECT o.id, COALESCE(m.qty, o.id) {Join}", "10,5 20,20 50,7"),
            ($"SELECT o.id, UPPER(m.note), m.note {Join}", "10,SECRET ONE,Secret one 20,OTHER SECRET,Other secret 50,NULL,NULL"),
            ($"SELECT o.id, CASE WHEN m.id = 1 THEN m.price ELSE o.price END {Join}", "10,1.25 20,2 50,5"),
            ($"SELECT o.id, o.price * 2 + m.price * 3 {Join}", "10,5.75 20,11.5 50,22"),
            ($"SELECT o.id, m.price > 2 {Join}", "10,False 20,True 50,True"),
            ($"SELECT o.id, m.id = 2, 'x' {Join}", "10,False,x 20,True,x 50,False,x"),

            // The database's table first, and a table made of one.
            ("SELECT o.id, -m.price FROM db.members m JOIN own.orders o ON o.member = m.id", "10,-1.25 20,-2.5 50,-4"),
            ("SELECT o.id, m.twice, m.tag FROM own.orders o JOIN (SELECT id, price * 2 AS twice, 'seen' AS tag FROM db.members WHERE id < 3) m ON o.member = m.id", "10,2.5,seen 20,5,seen"),

            // An order that met no member has NULL for it, whatever is made of the member's columns.
            ($"SELECT o.id, -m.price {Left}", "10,-1.25 20,-2.5 30,NULL 40,NULL 50,-4"),
            ($"SELECT o.id, COALESCE(m.qty, 0) {Left}", "10,5 20,0 30,0 40,0 50,7"),
            ("SELECT o.id, m.q, m.tag, m.id FROM own.orders o LEFT JOIN (SELECT id, COALESCE(qty, 0) AS q, 'seen' AS tag FROM db.members) m ON o.member = m.id", "10,5,seen,1 20,0,seen,2 30,NULL,NULL,NULL 40,NULL,NULL,NULL 50,7,seen,3"),
            ("SELECT o.id, m.missing FROM own.orders o LEFT JOIN (SELECT id, qty IS NULL AS missing FROM db.members) m ON o.member = m.id", "10,False 20,True 30,NULL 40,NULL 50,False"),
            ("SELECT o.id, m.part FROM own.orders o LEFT JOIN (SELECT id, 6 / id AS part FROM db.members) m ON o.member = m.id", "10,6 20,3 30,NULL 40,NULL 50,2"),
            ("SELECT o.id, m.part FROM (SELECT id, 6 / id AS part FROM db.members) m RIGHT JOIN own.orders o ON o.member = m.id", "10,6 20,3 30,NULL 40,NULL 50,2"),

            // The last member at or before the order's.
            ($"SELECT o.id, -m.price, COALESCE(m.qty, 0) {AsOf}", "10,-1.25,5 20,-2.5,0 30,-4,7 50,-4,7"),

            // In the other clauses.
            ($"SELECT SUM(-m.price), MAX(m.id * 10), COUNT(DISTINCT UPPER(m.note)) {Join}", "-7.75,30,2"),
            ($"SELECT m.id * 10, COUNT(*) {Join} GROUP BY m.id * 10", "10,1 20,1 30,1"),
            ($"SELECT o.id {Join} WHERE m.price * 2 > 4", "20 50"),
            ($"SELECT o.id {Join} WHERE m.price * o.price > 4", "20 50"),
            ($"SELECT o.id {Join} ORDER BY -m.price LIMIT 1", "50"),
            ($"SELECT o.id, SUM(-m.price) OVER (ORDER BY o.id) {Join}", "10,-1.25 20,-3.75 50,-7.75"),
            ("SELECT o.id FROM own.orders o WHERE EXISTS (SELECT 1 FROM db.members m WHERE m.id = o.member AND m.price * 2 > 4)", "20 50"),
            ("SELECT o.id FROM own.orders o WHERE NOT EXISTS (SELECT 1 FROM db.members m WHERE m.id = o.member AND m.price * 2 > 4)", "10 30 40"),
            ("SELECT o.id FROM own.orders o WHERE o.member IN (SELECT m.id + 1 FROM db.members m)", "20 50"),
        ];

        await AssertAsync(engine, asked, async sql => await engine.PrepareAsync(Asked(sql, way), Options(way), ct: Ct));
    }

    /// <summary>What a reader is shown of the masked columns, whatever a statement makes of them.</summary>
    private static readonly (string Sql, string Rows)[] Masked =
    [
        ($"SELECT o.id, m.note {Join}", "10,S 20,O 50,NULL"),
        ($"SELECT o.id, m.name {Join}", "10,hidden 20,hidden 50,hidden"),
        ($"SELECT o.id, m.note, m.name, m.qty, m.price, m.id {Join}", "10,S,hidden,0,NULL,1 20,O,hidden,0,NULL,2 50,NULL,hidden,0,NULL,3"),
        ($"SELECT MAX(m.note), MIN(m.name), SUM(m.qty) {Join}", "S,hidden,0"),
        ($"SELECT COUNT(DISTINCT m.name), COUNT(m.note) {Join}", "1,2"),
        ($"SELECT o.id, UPPER(m.note) || '!' {Join}", "10,S! 20,O! 50,NULL"),
        ($"SELECT o.id, CAST(o.id AS VARCHAR) || m.note {Join}", "10,10S 20,20O 50,NULL"),
        ($"SELECT o.id, CHAR_LENGTH(m.note), CHAR_LENGTH(m.name) {Join}", "10,1,6 20,1,6 50,NULL,6"),
        ($"SELECT o.id, COALESCE(m.note, 'none') {Join}", "10,S 20,O 50,none"),
        ($"SELECT o.id, LOWER(m.note), m.name, m.qty {Left}", "10,s,hidden,0 20,o,hidden,0 30,NULL,NULL,NULL 40,NULL,NULL,NULL 50,NULL,hidden,0"),
        ($"SELECT o.id, m.price, UPPER(m.note) {AsOf}", "10,NULL,S 20,NULL,O 30,NULL,NULL 50,NULL,NULL"),
        ($"SELECT m.note, COUNT(*) {Join} GROUP BY m.note", "NULL,1 O,1 S,1"),
        ($"SELECT o.id {Join} WHERE m.note = 'S'", "10"),
        ($"SELECT o.id {Join} WHERE m.note = 'Secret one'", ""),
        ($"SELECT o.id {Join} WHERE m.name LIKE '%secret%'", ""),
        ($"SELECT o.id {Join} WHERE m.qty > 4", ""),
        ($"SELECT o.id {Join} ORDER BY m.note DESC NULLS LAST LIMIT 1", "10"),
        ("SELECT x.v FROM (SELECT m.note AS v, o.id FROM db.members m JOIN own.orders o ON o.member = m.id) x WHERE x.id = 10", "S"),
        ("SELECT o.id FROM own.orders o WHERE EXISTS (SELECT 1 FROM db.members m WHERE m.id = o.member AND CHAR_LENGTH(m.note) > 1)", ""),
    ];

    /// <summary>A masked column is masked, whatever the statement makes of it and however it is fetched.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_masked_column_is_masked_when_it_is_looked_up(string place, Way way)
    {
        var (table, context) = await ReaderAsync(place, way);
        await using var engine = await EngineAsync(way, await SourceAsync(place, way, table));
        await AssertAsync(engine, Masked, async sql => (await engine.WithEntitlements().PrepareAsync(Asked(sql, way), context, Options(way), ct: Ct)).Query);
    }

    /// <summary>
    /// F522: a table enforced here answers the same, and its database is sent no condition: neither the
    /// policy's, which names the tenant, nor the keys a look-up asks for.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_table_enforced_here_is_sent_no_condition(string place, Way way)
    {
        var (table, context) = await ReaderAsync(place, way);
        await using var engine = await EngineAsync(way, await SourceAsync(place, way, EnforcedHere(table)));
        var sent = new List<string>();
        await AssertAsync(engine, Masked, async sql =>
        {
            var statement = (await engine.WithEntitlements().PrepareAsync(Asked(sql, way), context, Options(way), ct: Ct)).Query;
            sent.AddRange(PeopleSources.Sent(statement));
            return statement;
        });

        // The reference executor scans the table and sends no SQL of the planner's.
        Assert.Equal(way != Way.Reference, sent.Count > 0);
        Assert.All(sent, sql => Assert.False(sql.Contains("WHERE", StringComparison.Ordinal) || sql.Contains("acme", StringComparison.Ordinal), sql));
    }

    private static TableEntitlementDescriptor EnforcedHere(TableEntitlementDescriptor table) => new()
    {
        RowPredicate = table.RowPredicate,
        Columns = table.Columns,
        DefaultDisclosure = table.DefaultDisclosure,
        PushMasks = table.PushMasks,
        Through = table.Through,
        Inherited = table.Inherited,
        Enforcement = Enforcement.Local,
    };

    /// <summary>A reader at acme, who is shown a mask of three columns and nothing of a fourth.</summary>
    private async Task<(TableEntitlementDescriptor Table, RequestContext Context)> ReaderAsync(string place, Way way)
    {
        var bare = await SourceAsync(place, way, null);
        var catalog = new CatalogContext { ContextId = "looked-up", Schemas = [bare.DescribeSchema()] };
        var policy = TenancyPolicy.Declare(catalog);
        var tenancy = policy.Tenancy("company");
        var reader = policy.Role("reader");
        var table = policy.Source("db").Table("members");
        table.Tenancy(t => t.Direct(tenancy, table.Column("company")));
        table.Access(new AccessRule { Roles = [reader], Column = table.Column("note"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: SUBSTRING(v, 1, 1)") });
        table.Access(new AccessRule { Roles = [reader], Column = table.Column("name"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: 'hidden'") });
        table.Access(new AccessRule { Roles = [reader], Column = table.Column("qty"), Grants = Verdict.Mask, Mask = Sql.Of("lambda v: 0") });
        table.Access(new AccessRule { Roles = [reader], Column = table.Column("price"), Grants = Verdict.None });
        var entitlements = policy.Compile(catalog);

        return (
            entitlements.For("db", "members")!,
            entitlements.Bind(new TenancyPrincipal { User = "u", Grants = [Grant.ForTenancy(tenancy, "acme", reader)] }));
    }

    /// <summary>Each way above is the one used, or the tests would ask one way over and over.</summary>
    [Theory]
    [MemberData(nameof(Used))]
    public async Task Each_way_is_the_one_used(string place, Way way, string used)
    {
        await using var engine = await EngineAsync(way, await SourceAsync(place, way, null));
        var statement = await engine.PrepareAsync(Asked($"SELECT o.id, m.qty * 2, COALESCE(m.note, 'none') {Join}", way), ct: Ct);
        await using var result = await engine.ExecuteAsync(statement, ct: Ct);
        await foreach (var batch in result.Batches)
        {
            batch.Dispose();
        }

        var join = Chalk.Ir.PlanWalker.Rels(statement.Plan.Root).Select(r => r.KindCase.ToString()).First(k => k.EndsWith("Join", StringComparison.Ordinal));
        Assert.Equal(used, string.Join(' ', [join, .. result.Stats.AdaptiveDecisions.Select(d => d.Branch.ToString())]));
    }

    /// <summary>An adaptive join is planned only where the driving side's size is a guess, as a filter makes it, and small.</summary>
    private static string Asked(string sql, Way way) => way is Way.AdaptiveByKey or Way.AdaptiveWhole
        ? sql.Replace("own.orders o", "(SELECT id, member, price FROM own.orders WHERE price > 0 AND price < 100 AND id > 0 AND id < 100) o", StringComparison.Ordinal)
        : sql;

    private static PrepareOptions? Options(Way way) => way == Way.Reference ? new PrepareOptions { Pushdown = PushdownLevel.None } : null;

    private static async Task AssertAsync(ChalkEngine engine, (string Sql, string Rows)[] asked, Func<string, Task<PreparedQuery>> prepare)
    {
        var wrong = new List<string>();
        foreach (var (sql, rows) in asked)
        {
            string answer;
            try
            {
                answer = Shown(await PeopleSources.RowsAsync(engine, await prepare(sql)));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                answer = "ERROR " + e.Message.Split('\n')[0];
            }

            if (answer != rows)
            {
                wrong.Add($"{sql}\n    expected {rows}\n    was      {answer}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>The rows in order, since a join gives them in none.</summary>
    private static string Shown(IEnumerable<object?[]> rows) => string.Join(
        ' ',
        rows.Select(r => string.Join(',', r.Select(v => v switch
        {
            null => "NULL",
            decimal d => d.ToString("0.####", CultureInfo.InvariantCulture),
            _ => Convert.ToString(v, CultureInfo.InvariantCulture),
        }))).Order(StringComparer.Ordinal));

    private sealed class Preferring(Way way) : ICrossSourceJoinPolicy
    {
        public CrossSourceJoinPolicy Build(CatalogContext catalog) => new()
        {
            // With one key a call as well, more than one key is too many to look up.
            LookupMaxCalls = way == Way.AdaptiveWhole ? 1 : 0,
            Pairs =
            [
                way switch
                {
                    Way.Local => new SourcePairRule { Allowed = [JoinStrategy.Local] },
                    Way.Lookup => new SourcePairRule { Preferred = JoinStrategy.Lookup },
                    Way.Broadcast => new SourcePairRule { Preferred = JoinStrategy.Broadcast },
                    Way.AdaptiveByKey or Way.AdaptiveWhole => new SourcePairRule { Preferred = JoinStrategy.Adaptive },
                    _ => new SourcePairRule(),
                },
            ],
        };
    }

    private async Task<ChalkEngine> EngineAsync(Way way, ISourceRuntime members) => await ChalkEngine.CreateAsync(
        new ChalkEngineOptions
        {
            ContextId = "looked-up",
            Sources = [new PocoSourceBuilder("own", "own").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("orders", Orders, t => t.UniqueKey(o => o.Id)).Build(), members],
            JoinPolicy = way == Way.ByCost ? null : new Preferring(way),
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = way == Way.Reference ? ExecutionEngine.Reference : ExecutionEngine.Vectorised },
        },
        Ct);

    private async Task<ISourceRuntime> SourceAsync(string place, Way way, TableEntitlementDescriptor? entitlement)
    {
        var keys = way == Way.AdaptiveWhole ? 1 : 200;
        AdoSourceBuilder source;
        switch (place)
        {
            case "sqlite":
                var name = $"Data Source=chalk-looked-up-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
                var keep = new SqliteConnection(name);
                _held.Add(keep);
                await keep.OpenAsync(Ct);
                await using (var create = keep.CreateCommand())
                {
                    create.CommandText = Script;
                    await create.ExecuteNonQueryAsync(Ct);
                }

                source = new AdoSourceBuilder("db", () => new SqliteConnection(name), "db")
                    .Dialect(DialectProfiles.Sqlite).Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite, maxInList: keys)).DiscoverTables();
                break;

            case "duckdb":
                var file = Path.Combine(Path.GetTempPath(), $"chalk-looked-up-{Guid.NewGuid():N}.duckdb");
                _files.Add(file);
                await using (var connection = new DuckDBConnection("DataSource=" + file))
                {
                    await connection.OpenAsync(Ct);
                    await using var create = connection.CreateCommand();
                    create.CommandText = Script;
                    await create.ExecuteNonQueryAsync(Ct);
                }

                source = DuckDbSources.AddDuckDbSource("db", "DataSource=" + file, "db")
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb, maxInList: keys)).DiscoverTables();
                break;

            default:
                Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
                var server = postgres.Fixture.CreateDatabase("looked_up_" + Guid.NewGuid().ToString("N")[..8]) + ";Pooling=false";
                await using (var connection = new NpgsqlConnection(server))
                {
                    await connection.OpenAsync(Ct);
                    await using var create = new NpgsqlCommand(Script, connection);
                    await create.ExecuteNonQueryAsync(Ct);
                    await using var analyze = new NpgsqlCommand("ANALYZE members", connection);
                    await analyze.ExecuteNonQueryAsync(Ct);
                }

                source = new AdoSourceBuilder("db", NpgsqlFactory.Instance, server, "db")
                    .Dialect(DialectProfiles.PostgreSql).Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql, maxInList: keys)).DiscoverTables("public");
                break;
        }

        return (entitlement is null ? source : source.Entitlement("members", entitlement)).Build();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var held in _held)
        {
            await held.DisposeAsync();
        }

        _files.ForEach(File.Delete);
    }
}
