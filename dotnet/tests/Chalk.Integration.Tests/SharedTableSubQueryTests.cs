using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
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

namespace Chalk.Integration.Tests;

/// <summary>
/// A statement that reads a table twice, once grouped, beside a correlated subquery. The two reads were one node
/// of the plan, and rewriting the subquery moved the columns of both when it moved the grouped one's: a join
/// <c>ON m.customer = o.customer</c> compared <c>m.customer</c> with <c>o.id</c>, and the rows were wrong or the
/// statement failed.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SharedTableSubQueryTests(SharedSidecar sidecar) : IDisposable
{
    private sealed record Order(int Id, int? Customer, string? Region, int? Amount);

    private sealed record Note(int Id, int? Customer, string? Region, int? Amount);

    // No order's id is a customer, an amount or a count, so a condition that reads the wrong column shows.
    private static readonly Order[] Orders =
    [
        new(101, 1, "north", 10), new(102, 1, "south", 20), new(103, 2, "north", 30), new(104, 3, "west", 40),
        new(105, null, "north", 3), new(106, 2, null, null), new(107, 3, "south", 2), new(108, 0, "west", 1),
    ];

    private static readonly Note[] Notes =
        [new(1, 1, "north", 2), new(2, 2, "south", 0), new(3, null, "east", 3), new(4, 3, null, 1), new(5, 2, "north", null)];

    private const string InTheNotes = "EXISTS (SELECT 1 FROM notes t WHERE t.region = o.region AND t.id < o.id)";

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"chalk-shared-table-{Guid.NewGuid():N}.duckdb");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => File.Delete(_file);

    public static TheoryData<string, string> Statements => new()
    {
        // Orders in a region of the notes: 101, 102, 103, 105 and 107. Customer 1 has two orders, 2 has two and 3 has two.
        { "SELECT o.id, m.n FROM orders o JOIN (SELECT customer, COUNT(*) AS n FROM orders GROUP BY customer) m ON m.customer = o.customer WHERE " + InTheNotes + " ORDER BY 1", "101|2 102|2 103|2 107|2" },
        { "SELECT o.id, m.n FROM orders o LEFT JOIN (SELECT amount, COUNT(*) AS n FROM orders GROUP BY amount) m ON m.amount = o.amount WHERE " + InTheNotes + " ORDER BY 1", "101|1 102|1 103|1 105|1 107|1" },
        { "SELECT o.id FROM orders o WHERE o.amount IN (SELECT MAX(amount) FROM orders GROUP BY customer) AND " + InTheNotes + " ORDER BY 1", "102 103 105" },
        { "SELECT o.id, d.amount FROM orders o JOIN (SELECT DISTINCT region, amount FROM orders WHERE amount > 9) d ON d.region = o.region WHERE " + InTheNotes + " ORDER BY 1, 2", "101|10 101|30 102|20 103|10 103|30 105|10 105|30 107|20" },
        { "SELECT o.id FROM orders o JOIN (SELECT region, MIN(id) AS first FROM orders GROUP BY region) f ON f.first = o.id WHERE NOT " + InTheNotes + " ORDER BY 1", "104 106" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_table_read_twice_beside_a_subquery_gives_the_rows_counted_by_hand(string sql, string answer)
    {
        foreach (var place in new[] { "vectorised", "reference", "duckdb", "apart" })
        {
            await using var engine = await EngineAsync(place);
            sql = place == "apart" ? Apart(sql) : sql;
            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct)))}");

            await using var connections = engine.AsDataSource();
            await using var command = connections.CreateCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await ReadAsync(reader))}");
        }
    }

    /// <summary>
    /// A <c>NOT IN</c> reads its rows twice, to count them and to look among them: of another catalog, or of
    /// the same one.
    /// </summary>
    [Theory]
    [InlineData("SELECT o.id FROM orders o WHERE o.id NOT IN (SELECT t.id + 100 FROM notes t WHERE t.amount > 1) AND " + InTheNotes + " ORDER BY 1", "102 105 107")]
    [InlineData("SELECT o.id FROM orders o WHERE o.amount NOT IN (SELECT MAX(p.amount) FROM orders p WHERE p.customer > 0 GROUP BY p.customer) AND " + InTheNotes + " ORDER BY 1", "101 105 107")]
    [InlineData("SELECT o.id FROM orders o WHERE o.amount NOT IN (SELECT MAX(t.amount) FROM notes t WHERE t.id < 4 GROUP BY t.region) AND " + InTheNotes + " ORDER BY 1", "101 102 103")]
    public async Task Rows_read_twice_beside_a_subquery_are_told_apart_across_catalogs(string sql, string answer)
    {
        foreach (var place in new[] { "vectorised", "apart" })
        {
            await using var engine = await EngineAsync(place);
            var prepared = await engine.PrepareAsync(place == "apart" ? Apart(sql) : sql, ct: Ct);
            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await RowsAsync(engine, prepared))}");
        }
    }

    /// <summary>The caller may read customers 1 and 2, and the notes have no policy.</summary>
    [Theory]
    [InlineData("SELECT o.id, m.n FROM orders o JOIN (SELECT customer, COUNT(*) AS n FROM orders GROUP BY customer) m ON m.customer = o.customer WHERE " + InTheNotes + " ORDER BY 1", "101|2 102|2 103|2")]
    [InlineData("SELECT n.id, m.n FROM notes n JOIN (SELECT customer, COUNT(*) AS n FROM notes GROUP BY customer) m ON m.customer = n.customer WHERE EXISTS (SELECT 1 FROM orders o WHERE o.region = n.region AND o.id > n.id) ORDER BY 1", "1|1 2|2 5|2")]
    public async Task Under_a_policy_the_same(string sql, string answer)
    {
        foreach (var place in new[] { "vectorised", "reference", "duckdb" })
        {
            await using var engine = await EngineAsync(place, new TableEntitlementDescriptor { RowPredicate = "customer > @ctx.low AND customer < @ctx.high" });
            var context = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["low"] = 0, ["high"] = 3 } };
            var prepared = await engine.WithEntitlements().PrepareAsync(sql, context, ct: Ct);
            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await RowsAsync(engine, prepared))}");
        }
    }

    /// <summary>
    /// Statements of this kind at random, held against the rows DuckDB itself gives for the same text. More
    /// than one in ten was wrong or failed.
    /// </summary>
    [Theory]
    [InlineData("vectorised", 0)]
    [InlineData("vectorised", 1)]
    [InlineData("duckdb", 2)]
    [InlineData("apart", 3)]
    public async Task Statements_at_random_give_the_rows_the_database_gives(string place, int part)
    {
        await using var engine = await EngineAsync(place);
        await using var database = new DuckDBConnection("DataSource=" + await FileAsync());
        await database.OpenAsync(Ct);
        var different = new List<string>();
        for (var seed = part * 100; seed < (part * 100) + 100; seed++)
        {
            var sql = new Statement(seed).Text();
            await using var command = database.CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var expected = await ReadAsync(reader);
            try
            {
                var actual = await RowsAsync(engine, await engine.PrepareAsync(place == "apart" ? Apart(sql) : sql, ct: Ct));
                if (!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)))
                {
                    different.Add($"{seed}: {expected.Count} rows, gave {actual.Count}: {sql}");
                }
            }
            catch (Exception e) when (e is PlanningException or ExecutionException or Chalk.Ir.InvalidPlanException)
            {
                different.Add($"{seed}: {e.Message}: {sql}");
            }
        }

        Assert.Empty(different);
    }

    private async Task<ChalkEngine> EngineAsync(string place, TableEntitlementDescriptor? policy = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        ISourceRuntime source;
        if (place == "apart")
        {
            return await ChalkEngine.CreateAsync(
                new ChalkEngineOptions
                {
                    Catalogs =
                    [
                        new("east", [new PocoSourceBuilder("db", "db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("orders", Orders).Build()]),
                        new("west", [new PocoSourceBuilder("other", "other").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("notes", Notes).Build()]),
                    ],
                    Planner = sidecar.CreatePlanner(),
                },
                Ct);
        }

        if (place == "duckdb")
        {
            var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + await FileAsync()).Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb)).DiscoverTables();
            source = (policy is null ? builder : builder.Entitlement("orders", policy)).Build();
        }
        else
        {
            source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("notes", Notes)
                .AddTable("orders", Orders, t => { if (policy is not null) { t.Entitlement(policy); } }).Build();
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "shared-table-" + place + (policy is null ? string.Empty : "-policy"),
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised },
            },
            Ct);
    }

    /// <summary>The statement with the orders in one catalog and the notes in another.</summary>
    private static string Apart(string sql) => Regex.Replace(
        sql, "(FROM|JOIN) (orders|notes)", m => $"{m.Groups[1].Value} {(m.Groups[2].Value == "orders" ? "db" : "other")}.{m.Groups[2].Value}");

    /// <summary>The same rows in a DuckDB file.</summary>
    private async Task<string> FileAsync()
    {
        if (!File.Exists(_file))
        {
            await using var connection = new DuckDBConnection("DataSource=" + _file);
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = string.Concat(new[] { "orders", "notes" }.Select(t => $"CREATE TABLE {t}(id INTEGER NOT NULL, customer INTEGER, region VARCHAR, amount INTEGER);"))
                + "INSERT INTO orders VALUES " + string.Join(", ", Orders.Select(o => Values(o.Id, o.Customer, o.Region, o.Amount)))
                + "; INSERT INTO notes VALUES " + string.Join(", ", Notes.Select(n => Values(n.Id, n.Customer, n.Region, n.Amount)));
            await command.ExecuteNonQueryAsync(Ct);
        }

        return _file;

        static string Values(int id, int? customer, string? region, int? amount) =>
            string.Create(CultureInfo.InvariantCulture, $"({id}, {customer?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}, {(region is null ? "NULL" : $"'{region}'")}, {amount?.ToString(CultureInfo.InvariantCulture) ?? "NULL"})");
    }

    private static async Task<List<string>> RowsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var execution = await engine.ExecuteAsync(prepared, ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in execution.Batches)
        {
            using (batch)
            {
                rows.AddRange(ResultComparer.Rows([batch]).Select(Line));
            }
        }

        return rows;
    }

    private static async Task<List<string>> ReadAsync(DbDataReader reader)
    {
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(Line(row));
        }

        return rows;
    }

    private static string Line(IEnumerable<object?> row) =>
        string.Join('|', row.Select(v => v is null or DBNull ? "null" : Convert.ToString(v, CultureInfo.InvariantCulture)));

    /// <summary>One statement: two or three reads joined, some of them grouped, and one or two correlated subqueries.</summary>
    private sealed class Statement(int seed)
    {
        private readonly Random _random = new(seed);
        private int _aliases;

        public string Text()
        {
            var reads = new List<(string Sql, string Alias)> { Read(_random.Next(3) == 0) };
            var from = reads[0].Sql;
            for (var more = _random.Next(1, 3); more > 0; more--)
            {
                var next = Read(_random.Next(2) == 0);
                from += $" {One("JOIN", "JOIN", "LEFT JOIN")} {next.Sql} ON {Equal(next.Alias, Any(reads))}";
                reads.Add(next);
            }

            var where = Condition(Any(reads), 1) + (_random.Next(2) == 0 ? " AND " + Condition(Any(reads), 1) : string.Empty);
            return $"SELECT {string.Join(", ", reads.Select((r, i) => $"{r.Alias}.{One("id", "customer", "amount", "region")} AS c{i}"))} FROM {from} WHERE {where}";
        }

        private (string Sql, string Alias) Read(bool grouped)
        {
            var alias = "x" + _aliases++;
            var table = One("orders", "orders", "orders", "notes");
            var rows = !grouped ? table : One(
                $"(SELECT customer, COUNT(*) AS id, MAX(amount) AS amount, MIN(region) AS region FROM {table} GROUP BY customer)",
                $"(SELECT region, SUM(amount) AS amount, MIN(id) AS id, MAX(customer) AS customer FROM {table} GROUP BY region)",
                $"(SELECT DISTINCT amount, region, customer, customer AS id FROM {table})",
                $"(SELECT amount, customer, COUNT(id) AS id, MAX(region) AS region FROM {table} GROUP BY amount, customer)");
            return ($"{rows} {alias}", alias);
        }

        private string Condition(string outer, int depth)
        {
            var (sql, alias) = Read(_random.Next(4) == 0);
            var nested = depth > 0 && _random.Next(2) == 0 ? " AND " + Condition(alias, depth - 1) : string.Empty;
            var other = _random.Next(2) == 0 ? $" AND {alias}.{Number()} {One("<", ">", "<>")} {outer}.{One("customer", "amount", "id")}" : string.Empty;
            var matching = $"FROM {sql} WHERE {Equal(alias, outer)}";
            return _random.Next(7) switch
            {
                0 or 1 => $"EXISTS (SELECT 1 {matching}{other}{nested})",
                2 => $"NOT EXISTS (SELECT 1 {matching}{other}{nested})",
                3 => $"{outer}.customer IN (SELECT {alias}.customer {matching}{other}{nested})",
                4 => $"{outer}.customer IN (SELECT {alias}.amount FROM {sql} WHERE {alias}.amount IS NOT NULL{nested})",
                5 => $"(CASE WHEN EXISTS (SELECT 1 {matching}{nested}) THEN 1 ELSE 0 END) = {_random.Next(2)}",
                _ => $"{outer}.amount >= (SELECT MIN({alias}.amount) {matching}{nested})",
            };
        }

        private string Equal(string one, string other) =>
            _random.Next(4) == 0 ? $"{one}.region = {other}.region" : $"{one}.{Number()} = {other}.{Number()}";

        private string Number() => One("customer", "amount", "customer");

        private string Any(List<(string Sql, string Alias)> reads) => reads[_random.Next(reads.Count)].Alias;

        private string One(params string[] choices) => choices[_random.Next(choices.Length)];
    }
}
