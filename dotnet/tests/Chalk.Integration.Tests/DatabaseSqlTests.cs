using System.Data.Common;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// The SQL ChalkQL writes for a database, run by the database: statements EF Core's Northwind suites write, over
/// the same shape of tables in SQLite through ADO.NET, each of which ChalkQL once sent the database as SQL it
/// refused. A grouping key that is a constant (F316), a semi-join over a sub-query that already has an alias
/// (F317), a semi-join over a join with a column on both sides (F318), and a join nested inside another whose
/// sides share column names (F319). The constant grouping key runs over DuckDB too, which reads an integer in
/// <c>GROUP BY</c> as a column position just as SQLite does, and so do a semi-join over a limited sub-query
/// (F321) and two semi-joins stacked over a table (F322), which DuckDB meets with its sorts pushed.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DatabaseSqlTests(SharedSidecar sidecar) : IDisposable
{
    private const string Schema = """
        CREATE TABLE "Customers" ("CustomerID" VARCHAR NOT NULL PRIMARY KEY, "ContactTitle" VARCHAR, "City" VARCHAR);
        CREATE TABLE "Orders" ("OrderID" INTEGER NOT NULL PRIMARY KEY, "CustomerID" VARCHAR);
        CREATE TABLE "Order Details" ("OrderID" INTEGER NOT NULL, "ProductID" INTEGER NOT NULL,
            "UnitPrice" INTEGER NOT NULL, PRIMARY KEY ("OrderID", "ProductID"));
        CREATE TABLE "Products" ("ProductID" INTEGER NOT NULL PRIMARY KEY, "UnitPrice" INTEGER NOT NULL);
        INSERT INTO "Customers" VALUES ('ALFKI', 'Owner', 'Berlin'), ('ANATR', 'Owner', 'Paris'),
            ('BERGS', 'Buyer', 'Paris'), ('BLAUS', 'Owner', 'Mannheim');
        INSERT INTO "Orders" VALUES (1, 'ALFKI'), (2, 'ALFKI'), (3, 'ANATR'), (4, 'BERGS'), (5, NULL);
        INSERT INTO "Order Details" VALUES (1, 10, 5), (1, 11, 6), (2, 10, 7), (3, 12, 8), (4, 11, 9);
        INSERT INTO "Products" VALUES (10, 50), (11, 60), (12, 70);
        """;

    private readonly List<IDisposable> _open = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Databases => ["sqlite", "duckdb"];

    /// <summary>
    /// A constant grouping key groups every row into one group, and no row into none (F316): it was written as
    /// <c>GROUP BY 2</c>, which both databases read as "the second column", here the <c>SUM</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_constant_grouping_key_groups_every_row_into_one_group(string database)
    {
        await using var engine = await EngineAsync(database);
        const string Grouped = """
            SELECT COALESCE(SUM("o0"."OrderID"), 0) AS "Sum"
            FROM (SELECT "o"."OrderID", 2 AS "Key" FROM "Orders" AS "o" WHERE "o"."OrderID" > {0}) AS "o0"
            GROUP BY "o0"."Key"
            """;

        Assert.Equal(["15"], await RowsAsync(engine, string.Format(Grouped, 0)));
        Assert.Empty(await RowsAsync(engine, string.Format(Grouped, 99)));
    }

    /// <summary>
    /// A semi-join over a sub-query is written with the sub-query's one alias (F317): a second was put on it,
    /// <c>AS "t" AS "t1"</c>, which no database parses, and the outer row's columns read under it.
    /// </summary>
    [Fact]
    public async Task A_semi_join_over_an_aliased_sub_query_is_written_with_one_alias()
    {
        await using var engine = await EngineAsync("sqlite");

        Assert.Equal(
            ["ALFKI|ALFKI"],
            await RowsAsync(engine, """
                SELECT "c"."CustomerID" AS "Id1", "c0"."CustomerID" AS "Id2"
                FROM "Customers" AS "c" CROSS JOIN "Customers" AS "c0"
                WHERE "c"."CustomerID" = 'ALFKI' AND "c0"."CustomerID" = 'ALFKI' AND "c"."CustomerID" = "c0"."CustomerID"
                """));
        Assert.Equal(
            ["ALFKI", "BLAUS"],
            Sorted(await RowsAsync(engine, """
                SELECT "c"."CustomerID" FROM "Customers" AS "c" WHERE "c"."ContactTitle" = 'Owner'
                EXCEPT
                SELECT "c0"."CustomerID" FROM "Customers" AS "c0" WHERE "c0"."City" = 'Paris'
                """)));

        // The outer row's columns read under that one alias, where its select list is a star.
        Assert.Equal(
            ["1", "2"],
            Sorted(await RowsAsync(engine, """
                SELECT "o"."OrderID" FROM "Orders" AS "o"
                LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
                WHERE "c"."CustomerID" = 'ALFKI'
                """)));
        Assert.Equal(
            ["1", "2"],
            Sorted(await RowsAsync(engine, """
                SELECT "o"."OrderID" FROM "Orders" AS "o"
                WHERE "o"."OrderID" > 0 AND "o"."OrderID" IN (
                    SELECT "o0"."OrderID" FROM "Order Details" AS "o0"
                    INNER JOIN "Products" AS "p" ON "o0"."ProductID" = "p"."ProductID"
                    WHERE "p"."UnitPrice" = 50)
                """)));
    }

    /// <summary>
    /// A semi-join over a join reads each column from its own side (F318): the columns were written bare and
    /// under the planner's own names, <c>"CustomerID", "CustomerID0"</c>, which the database calls ambiguous.
    /// </summary>
    [Fact]
    public async Task A_semi_join_over_a_join_reads_each_column_from_its_side()
    {
        await using var engine = await EngineAsync("sqlite");

        Assert.Equal(
            ["ALFKI|ALFKI|1", "ALFKI|ALFKI|2"],
            await RowsAsync(engine, """
                SELECT "c"."CustomerID", "o0"."CustomerID", "o0"."OrderID"
                FROM "Customers" AS "c" LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
                WHERE 'ALFKI' IN (SELECT "o"."CustomerID" FROM "Orders" AS "o" WHERE "o"."CustomerID" = "c"."CustomerID")
                ORDER BY "c"."CustomerID", "o0"."OrderID"
                """));
    }

    /// <summary>
    /// A semi-join over a sub-query with an <c>OFFSET</c> and a <c>FETCH</c> filters what the limit kept (F321):
    /// its <c>WHERE EXISTS</c> went into the select that carried the limit, so it filtered first, and of the
    /// orders 2 to 4 the ones from Paris, 3 and 4, came back as the second Paris order alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task A_semi_join_over_a_limited_sub_query_filters_what_the_limit_kept(string database)
    {
        await using var engine = await EngineAsync(database);

        Assert.Equal(
            ["3", "4"],
            await RowsAsync(engine, """
                SELECT "o1"."OrderID"
                FROM (SELECT "o"."OrderID", "o"."CustomerID" FROM "Orders" AS "o"
                      ORDER BY "o"."OrderID" OFFSET 1 ROWS FETCH NEXT 3 ROWS ONLY) AS "o1"
                WHERE EXISTS (SELECT 1 FROM "Customers" AS "c"
                              WHERE "c"."CustomerID" = "o1"."CustomerID" AND "c"."City" = 'Paris')
                ORDER BY "o1"."OrderID"
                """));
    }

    /// <summary>
    /// Two semi-joins stacked over a table, every column of it read, name each column by something the
    /// statement binds (F322): the inner one qualified by the table's own name, which the outer one then
    /// aliased.
    /// </summary>
    [Theory]
    [MemberData(nameof(Databases))]
    public async Task Stacked_semi_joins_over_a_table_name_each_column_by_what_binds_it(string database)
    {
        await using var engine = await EngineAsync(database);

        Assert.Equal(
            ["1|10|5", "1|11|6", "2|10|7"],
            Sorted(await RowsAsync(engine, """
                SELECT "o"."OrderID", "o"."ProductID", "o"."UnitPrice" FROM "Order Details" AS "o"
                WHERE "o"."ProductID" IN (SELECT "p"."ProductID" FROM "Products" AS "p"
                                          ORDER BY "p"."ProductID" FETCH FIRST 2 ROWS ONLY)
                  AND "o"."OrderID" IN (SELECT "o0"."OrderID" FROM "Orders" AS "o0"
                                        ORDER BY "o0"."OrderID" FETCH FIRST 2 ROWS ONLY)
                """)));
    }

    /// <summary>
    /// A join nested inside another, whose sides share column names, comes back under the names the plan
    /// expects (F319): SQLite named the second <c>ProductID</c> <c>ProductID:1</c>, and the source refused it.
    /// </summary>
    [Fact]
    public async Task A_nested_join_comes_back_under_the_planned_names()
    {
        await using var engine = await EngineAsync("sqlite");

        Assert.Equal(
            ["1|10|1|10|50|5", "1|11|1|11|60|6", "2|10|2|10|50|7", "3|12|3|12|70|8", "4|11|4|11|60|9"],
            Sorted(await RowsAsync(engine, """
                SELECT "o"."OrderID", "o"."ProductID", "o0"."OrderID", "p"."ProductID", "p"."UnitPrice", "o"."UnitPrice"
                FROM "Order Details" AS "o"
                INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
                INNER JOIN "Products" AS "p" ON "o"."ProductID" = "p"."ProductID"
                """)));
    }

    public void Dispose()
    {
        foreach (var open in _open)
        {
            open.Dispose();
        }
    }

    private async Task<ChalkEngine> EngineAsync(string database)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        ISourceRuntime source = database switch
        {
            "sqlite" => Sqlite(),
            "duckdb" => DuckDb(),
            _ => throw new ArgumentOutOfRangeException(nameof(database), database, "no such database"),
        };
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    private AdoSource Sqlite()
    {
        var connectionString = $"Data Source=chalk-database-sql-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        DbConnection Connect() => new SqliteConnection(connectionString);
        Create(Connect());
        return new AdoSourceBuilder("db", Connect)
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables()
            .Build();
    }

    private AdoSource DuckDb()
    {
        var file = DuckDbFile.Create("database-sql");
        _open.Add(file);
        Create(new DuckDBConnection(file.ConnectionString));
        return DuckDbSources.AddDuckDbSource("db", file.ConnectionString)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables()
            .Build();
    }

    /// <summary>Creates the tables on a connection held open for the test, so an in-memory database lives.</summary>
    private void Create(DbConnection keepAlive)
    {
        keepAlive.Open();
        _open.Add(keepAlive);
        foreach (var statement in Schema.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var command = keepAlive.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }
    }

    private static List<string> Sorted(List<string> rows) => [.. rows.Order(StringComparer.Ordinal)];

    /// <summary>Each row as its values joined by <c>|</c>.</summary>
    private static async Task<List<string>> RowsAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows().Select(row => string.Join("|", row.Select(value => Convert.ToString(value)))));
            }
        }

        return rows;
    }
}
