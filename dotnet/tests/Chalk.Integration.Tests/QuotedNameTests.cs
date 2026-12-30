using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A name in double quotes is matched exactly, and one without them in any case. A quoted name spelled otherwise is
/// refused with the spelling that reads it, wherever a statement may have a name.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class QuotedNameTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private sealed record Employee(int Id, string Name, int Dept);

    private static readonly Employee[] Staff = [new(1, "ann", 10), new(2, "bob", 20), new(3, "cy", 10)];

    private const string Table =
        "CREATE TABLE staff(id INTEGER NOT NULL, name VARCHAR(20) NOT NULL, dept INTEGER NOT NULL); "
        + "INSERT INTO staff VALUES (1, 'ann', 10), (2, 'bob', 20), (3, 'cy', 10)";

    private readonly TablePlaces _places = new(sidecar, postgres);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _places.DisposeAsync();

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_name_without_quotes_is_read_in_any_case(string place)
    {
        await using var engine = await _places.EngineAsync(place, "staff", Staff, Table);
        var wrong = new List<string>();
        foreach (var (sql, answer) in Statements(id: "ID", name: "Name", dept: "dEPT", staff: "STAFF", alias: "T", given: "GIVEN"))
        {
            await TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        }

        TablePlaces.AssertNone(wrong);
    }

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_quoted_name_is_read_as_it_is_spelled(string place)
    {
        await using var engine = await _places.EngineAsync(place, "staff", Staff, Table);
        var wrong = new List<string>();
        foreach (var (sql, answer) in Statements("\"id\"", "\"name\"", "\"dept\"", "\"staff\"", "\"t\"", "\"given\""))
        {
            await TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        }

        TablePlaces.AssertNone(wrong);
    }

    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_quoted_name_spelled_otherwise_is_refused_with_its_spelling(string place)
    {
        await using var engine = await _places.EngineAsync(place, "staff", Staff, Table);
        var wrong = new List<string>();
        (string Id, string Name, string Dept, string Staff, string Alias, string Given, string Quoted, string Spelled)[] each =
        [
            ("\"ID\"", "name", "dept", "staff", "t", "given", "ID", "id"),
            ("id", "\"Name\"", "dept", "staff", "t", "given", "Name", "name"),
            ("id", "name", "\"Dept\"", "staff", "t", "given", "Dept", "dept"),
            ("id", "name", "dept", "\"Staff\"", "t", "given", "Staff", "staff"),
            ("id", "name", "dept", "staff", "\"T\"", "given", "T", "t"),
            ("id", "name", "dept", "staff", "t", "\"Given\"", "Given", "given"),
        ];
        foreach (var name in each)
        {
            foreach (var (sql, _) in Statements(name.Id, name.Name, name.Dept, name.Staff, name.Alias, name.Given))
            {
                if (sql.Contains('"', StringComparison.Ordinal))
                {
                    var answer = await TablePlaces.AnswerAsync(engine, sql);
                    if (!answer.Contains($"\"{name.Quoted}\" is spelled \"{name.Spelled}\"", StringComparison.Ordinal))
                    {
                        wrong.Add($"{sql}\n   answered {answer}");
                    }
                }
            }
        }

        TablePlaces.AssertNone(wrong);
    }

    /// <summary>Where two names differ only in case, a quoted one reads its own and never the other.</summary>
    [Theory]
    [MemberData(nameof(TablePlaces.All), MemberType = typeof(TablePlaces))]
    public async Task A_quoted_name_never_reads_another(string place)
    {
        await using var engine = await _places.EngineAsync(place, "staff", Staff, Table);
        var wrong = new List<string>();

        // ORDER BY reads a name given after AS before a column. This one was sorted by the initials, in silence.
        await Refused("SELECT SUBSTRING(name, 1, 1) AS \"NAME\" FROM staff ORDER BY \"name\"", "name", "NAME");
        await Refused("SELECT SUBSTRING(name, 1, 1) AS \"NAME\" FROM staff ORDER BY UPPER(\"name\")", "name", "NAME");
        await Expect("SELECT ID FROM staff ORDER BY \"id\"", "1 2 3");
        await Expect("SELECT id AS ID FROM staff ORDER BY \"id\"", "1 2 3");
        await Expect("SELECT -SUM(dept) AS \"DEPT\" FROM staff GROUP BY dept HAVING MAX(\"dept\") = 20", "-20");
        await Refused("SELECT a.id FROM staff AS a JOIN (SELECT id AS \"ID\" FROM staff) AS b ON a.id = b.\"id\"", "id", "ID");
        await Refused("SELECT a.\"ID\" FROM staff AS a JOIN (SELECT id AS \"ID\" FROM staff) AS b ON a.id = b.\"ID\"", "ID", "id");
        await Refused("SELECT id FROM \"STAFF\" WHERE id IN (SELECT id FROM staff)", "STAFF", "staff");
        await Refused("WITH staff AS (SELECT 9 AS id) SELECT id FROM \"Staff\"", "Staff", "staff");
        await Expect("WITH \"Staff\" AS (SELECT 9 AS id) SELECT id FROM \"staff\" ORDER BY 1", "1 2 3");
        await Expect("WITH \"Staff\" AS (SELECT 9 AS id) SELECT id FROM \"Staff\"", "9");
        await Expect("WITH \"Staff\" AS (SELECT 9 AS id) SELECT id FROM staff", "9");
        await Expect("SELECT SUM(id) OVER \"DEPT\" FROM staff WINDOW \"DEPT\" AS (PARTITION BY dept ORDER BY id) ORDER BY id", "1 2 4");
        await Expect("SELECT COUNT(*) AS \"DEPT\" FROM staff GROUP BY \"dept\" ORDER BY \"DEPT\"", "1 2");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        async Task Refused(string sql, string quoted, string spelled)
        {
            var answer = await TablePlaces.AnswerAsync(engine, sql);
            if (!answer.Contains($"\"{quoted}\" is spelled \"{spelled}\"", StringComparison.Ordinal))
            {
                wrong.Add($"{sql}\n   answered {answer}");
            }
        }
    }

    private sealed record Quote(int Id, double Open);

    private sealed record Shop(int Id, bool OPEN);

    /// <summary>
    /// ChalkQL quotes a reserved word itself where a host has not, in the spelling of whichever table has it first.
    /// That is no choice of the host's, so the word is still read in any case.
    /// </summary>
    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task A_reserved_word_without_quotes_is_read_in_any_case(ExecutionEngine execution)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "quoted-reserved-" + execution,
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.AsIs)
                        .AddTable("quotes", [new Quote(1, 1.5)]).AddTable("shops", [new Shop(1, true)]).Build(),
                ],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = execution },
            },
            TestContext.Current.CancellationToken);
        var wrong = new List<string>();

        await Expect("SELECT open FROM quotes", "1.5");
        await Expect("SELECT open FROM shops WHERE open", "True");
        await Expect("SELECT q.open FROM quotes AS q JOIN shops AS s ON q.id = s.id AND s.open", "1.5");
        await Expect("SELECT -id AS Value FROM quotes ORDER BY value", "-1");
        await Expect("SELECT \"OPEN\" FROM shops", "True");
        Assert.Contains("\"Open\" is spelled \"OPEN\"", await TablePlaces.AnswerAsync(engine, "SELECT \"Open\" FROM shops"));

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
    }

    /// <summary>A policy's names are matched exactly whether they are quoted or not.</summary>
    [Theory]
    [InlineData("\"dept\" = 10", "UPPER(\"name\")", null)]
    [InlineData("\"Dept\" = 10", "'*'", "did you mean 'dept'")]
    [InlineData("dept = 10", "UPPER(\"Name\")", "did you mean 'name'")]
    public async Task A_policy_does_not_read_a_quoted_name_spelled_otherwise(string rows, string mask, string? refusal)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var policy = new TableEntitlementDescriptor
        {
            RowPredicate = rows,
            Columns = [new() { Column = 1, Rules = [new() { When = rows, Then = Disclosure.Masked }], Otherwise = Disclosure.None, Mask = mask }],
        };
        async Task CreateAsync()
        {
            await using var engine = await ChalkEngine.CreateAsync(
                new ChalkEngineOptions
                {
                    ContextId = "quoted-policy-" + Guid.NewGuid().ToString("N"),
                    Sources =
                    [
                        new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                            .AddTable("staff", Staff, t => t.Entitlement(policy)).Build(),
                    ],
                    Planner = sidecar.CreatePlanner(),
                },
                TestContext.Current.CancellationToken);
        }

        if (refusal is null)
        {
            await CreateAsync();
        }
        else
        {
            Assert.Contains(refusal, (await Assert.ThrowsAnyAsync<ChalkException>(CreateAsync)).Message);
        }
    }

    /// <summary>A host's functions are the catalog's names too. ChalkQL's own, such as UPPER, are read in any case.</summary>
    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task A_function_is_held_to_the_same_rule(ExecutionEngine execution)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "quoted-functions-" + execution,
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("staff", Staff)
                        .AddFunction("twice", f => f.Scalar<int, int>("x").Sql("x * 2"))
                        .AddFunction("succ", f => f.Scalar<int, int>("x").Strict().Client())
                        .AddFunction("total", f => f.Aggregate<int, long>("x").Sql("SUM(x)"))
                        .AddFunction("Staff_of", f => f.TableFunction().Parameter<int>("d")
                            .Column<int>("id").Column<string>("name").Column<int>("dept")
                            .Sql("SELECT ID, name, Dept FROM Staff WHERE dept = d"))
                        .Build(),
                ],
                Functions = registry => registry.AddScalar<int, int>("succ", static x => x + 1),
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = execution },
            },
            TestContext.Current.CancellationToken);
        var wrong = new List<string>();

        foreach (var (name, answer) in new[] { ("twice", "2 4 6"), ("succ", "2 3 4") })
        {
            await Expect($"SELECT {name.ToUpperInvariant()}(id) FROM staff ORDER BY id", answer);
            await Expect($"SELECT \"{name}\"(id) FROM staff ORDER BY id", answer);
            await Expect($"SELECT \"main\".\"{name}\"(\"id\") FROM staff ORDER BY id", answer);
            await Refused($"SELECT \"{name.ToUpperInvariant()}\"(id) FROM staff", name.ToUpperInvariant(), name);
            await Refused($"SELECT \"Main\".{name}(id) FROM staff", "Main", "main");
        }

        await Expect("SELECT \"total\"(id) FROM staff", "6");
        await Refused("SELECT \"Total\"(id) FROM staff", "Total", "total");
        await Expect("SELECT id FROM TABLE(STAFF_OF(10)) ORDER BY id", "1 3");
        await Expect("SELECT id FROM TABLE(\"Staff_of\"(10)) ORDER BY id", "1 3");
        await Refused("SELECT id FROM TABLE(\"staff_of\"(10))", "staff_of", "Staff_of");
        await Expect("SELECT \"upper\"(name) FROM staff WHERE id = 1", "ANN");

        TablePlaces.AssertNone(wrong);
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        async Task Refused(string sql, string quoted, string spelled)
        {
            var answer = await TablePlaces.AnswerAsync(engine, sql);
            if (!answer.Contains($"\"{quoted}\" is spelled \"{spelled}\"", StringComparison.Ordinal))
            {
                wrong.Add($"{sql}\n   answered {answer}");
            }
        }
    }

    /// <summary>
    /// A name that starts with a catalog follows the same rule in each of its parts, in a statement over one
    /// catalog and over two, which is cut into a query for each.
    /// </summary>
    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task A_catalog_is_held_to_the_same_rule(ExecutionEngine execution)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "quoted-catalogs-" + execution,
                Catalogs = [new ChalkCatalog("eu", [Desk("paris")]), new ChalkCatalog("us", [Desk("boston")])],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = execution },
            },
            TestContext.Current.CancellationToken);
        var wrong = new List<string>();

        await Expect("SELECT ID FROM EU.PARIS.STAFF ORDER BY ID", "1 2 3");
        await Expect("SELECT \"id\" FROM \"eu\".\"paris\".\"staff\" ORDER BY \"id\"", "1 2 3");
        await Expect("SELECT \"eu\".\"paris\".\"twice\"(id) FROM paris.staff ORDER BY id", "2 4 6");
        await Expect("SELECT EU.PARIS.TWICE(id) FROM paris.staff ORDER BY id", "2 4 6");
        await Refused("SELECT id FROM \"EU\".paris.staff", "EU", "eu");
        await Refused("SELECT id FROM eu.\"Paris\".staff", "Paris", "paris");
        await Refused("SELECT id FROM eu.paris.\"Staff\"", "Staff", "staff");
        await Refused("SELECT \"EU\".paris.twice(id) FROM paris.staff", "EU", "eu");
        await Refused("SELECT eu.\"Paris\".twice(id) FROM paris.staff", "Paris", "paris");

        const string Both = "SELECT a.id FROM {0} AS a JOIN us.boston.staff AS b ON a.id = b.id WHERE {1} > 1 ORDER BY {2}";
        await Expect(string.Format(null, Both, "\"eu\".\"paris\".\"staff\"", "\"b\".\"id\"", "\"a\".\"id\""), "2 3");
        await Expect(string.Format(null, Both, "EU.paris.STAFF", "B.ID", "A.Id"), "2 3");
        await Refused(string.Format(null, Both, "\"Eu\".paris.staff", "b.id", "a.id"), "Eu", "eu");
        await Refused(string.Format(null, Both, "eu.\"PARIS\".staff", "b.id", "a.id"), "PARIS", "paris");
        await Refused(string.Format(null, Both, "eu.paris.staff", "b.\"ID\"", "a.id"), "ID", "id");
        await Refused(string.Format(null, Both, "eu.paris.staff", "\"B\".id", "a.id"), "B", "b");
        await Refused(string.Format(null, Both, "eu.paris.staff", "b.id", "a.\"Id\""), "Id", "id");
        await Refused(string.Format(null, Both, "eu.paris.staff", "\"EU\".paris.twice(a.id)", "a.id"), "EU", "eu");

        TablePlaces.AssertNone(wrong);
        static PocoSource Desk(string name) =>
            new PocoSourceBuilder(name, name).NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("staff", Staff)
                .AddFunction("twice", f => f.Scalar<int, int>("x").Sql("x * 2")).Build();
        Task Expect(string sql, string answer) => TablePlaces.ExpectAsync(engine, wrong, sql, answer);
        async Task Refused(string sql, string quoted, string spelled)
        {
            var answer = await TablePlaces.AnswerAsync(engine, sql);
            if (!answer.Contains($"\"{quoted}\" is spelled \"{spelled}\"", StringComparison.Ordinal))
            {
                wrong.Add($"{sql}\n   answered {answer}");
            }
        }
    }

    /// <summary>
    /// PostgreSQL may have both "Emp" and emp. Discovery made one table of them: refused for a column used twice
    /// where they shared one, and otherwise a table that the database does not have.
    /// </summary>
    [Theory]
    [InlineData("CREATE TABLE \"Emp\"(id INTEGER); CREATE TABLE emp(id INTEGER)")]
    [InlineData("CREATE TABLE \"Emp\"(boss INTEGER); CREATE TABLE emp(clerk INTEGER)")]
    public async Task Two_tables_that_differ_only_in_case_are_refused_by_name(string sql)
    {
        var source = await PostgresAsync(sql);

        var refused = Assert.Throws<CatalogValidationException>(() => source.DiscoverTables("public").Build());

        Assert.Contains("'Emp'", refused.Message);
        Assert.Contains("'emp'", refused.Message);
        Assert.Contains("AddTable(name, remoteName)", refused.Message);
    }

    [Fact]
    public async Task One_of_two_such_tables_given_a_name_leaves_the_other_its_own()
    {
        var source = await PostgresAsync(
            "CREATE TABLE \"Emp\"(\"Boss\" INTEGER); INSERT INTO \"Emp\" VALUES (7);"
            + " CREATE TABLE emp(clerk INTEGER); INSERT INTO emp VALUES (8)");
        await using var engine = await _places.EngineAsync(
            "postgresql", null, source.AddTable("bosses", "Emp").DiscoverTables("public").Build());
        var wrong = new List<string>();

        await TablePlaces.ExpectAsync(engine, wrong, "SELECT boss FROM bosses", "7");
        await TablePlaces.ExpectAsync(engine, wrong, "SELECT \"Boss\" FROM \"bosses\"", "7");
        await TablePlaces.ExpectAsync(engine, wrong, "SELECT clerk FROM emp", "8");
        await TablePlaces.ExpectAsync(engine, wrong, "SELECT \"clerk\" FROM \"emp\"", "8");

        TablePlaces.AssertNone(wrong);
    }

    private async Task<AdoSourceBuilder> PostgresAsync(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var connection = postgres.Fixture.CreateDatabase("quoted_" + Guid.NewGuid().ToString("N")[..12]) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(TestContext.Current.CancellationToken);
        await using var create = new NpgsqlCommand(sql, db);
        await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection, "public")
            .Dialect(DialectProfiles.PostgreSql)
            .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql));
    }

    /// <summary>A statement for each clause that may have a name, with the names as they are given here.</summary>
    private static (string Sql, string Answer)[] Statements(
        string id, string name, string dept, string staff, string alias, string given) =>
    [
        ($"SELECT {id} FROM {staff} ORDER BY {id}", "1 2 3"),
        ($"SELECT {alias}.{id} FROM staff AS t ORDER BY {alias}.{id} DESC", "3 2 1"),
        ($"SELECT {alias}.* FROM staff AS t WHERE {alias}.{id} = 2", "2"),
        ($"SELECT MAX({id}) FROM {staff}", "3"),
        ($"SELECT id FROM staff WHERE {name} = 'bob'", "2"),
        ($"SELECT id FROM staff WHERE UPPER({name}) LIKE 'B%' OR {id} IN (3) ORDER BY 1", "2 3"),
        ($"SELECT COUNT(*) FROM staff GROUP BY {dept} ORDER BY 1", "1 2"),
        ($"SELECT COUNT(*) FROM staff GROUP BY ROLLUP({dept}) ORDER BY 1", "1 2 3"),
        ($"SELECT MIN(id) FROM staff GROUP BY dept HAVING SUM({id}) > 2 ORDER BY 1", "1"),
        ($"SELECT id FROM staff ORDER BY {dept} DESC, {name}", "2 1 3"),
        ($"SELECT SUM({id}) OVER (PARTITION BY {dept} ORDER BY {id}) FROM staff ORDER BY id", "1 2 4"),
        ($"SELECT COUNT(*) FILTER (WHERE {dept} = 10) FROM staff", "2"),
        ($"SELECT CASE WHEN {dept} = 10 THEN {name} ELSE 'x' END FROM staff ORDER BY id", "ann x cy"),
        ($"SELECT a.id FROM staff AS a JOIN {staff} AS b ON a.id = b.{dept} / 10 ORDER BY 1", "1 1 2"),
        ($"SELECT a.name FROM staff AS a JOIN staff AS b USING ({id}) ORDER BY 1", "ann bob cy"),
        ($"SELECT id FROM staff AS t WHERE EXISTS (SELECT 1 FROM staff AS u WHERE u.{dept} = {alias}.{dept} AND u.id <> {alias}.{id}) ORDER BY 1", "1 3"),
        ($"SELECT (SELECT MAX({name}) FROM {staff}) FROM staff WHERE id = 1", "cy"),
        ($"SELECT {given} FROM (SELECT id AS given FROM staff) AS s ORDER BY {given}", "1 2 3"),
        ($"SELECT -id AS given FROM staff ORDER BY {given}", "-3 -2 -1"),
        ($"SELECT {given} FROM (SELECT id FROM staff) AS s(given) ORDER BY 1", "1 2 3"),
        ($"WITH given AS (SELECT id FROM staff) SELECT id FROM {given} ORDER BY 1", "1 2 3"),
        ($"WITH g(given) AS (SELECT id FROM staff) SELECT {given} FROM g ORDER BY 1", "1 2 3"),
        ($"SELECT id FROM staff WHERE id < 2 UNION ALL SELECT {id} FROM {staff} WHERE {id} > 2 ORDER BY {id}", "1 3"),
        ($"SELECT main.{staff}.{id} FROM main.{staff} ORDER BY 1", "1 2 3"),
        ($"SELECT x.m FROM staff AS t CROSS JOIN LATERAL (SELECT {alias}.{id} * 2 AS m) AS x ORDER BY 1", "2 4 6"),
        ($"SELECT COUNT(*) OVER w FROM staff WINDOW w AS (PARTITION BY {dept}) ORDER BY id", "2 1 2"),
        ($"SELECT LISTAGG({name}, ',') WITHIN GROUP (ORDER BY {id}) FROM staff", "ann,bob,cy"),
        ($"SELECT name FROM staff WHERE ({id}, {dept}) IN ((1, 10), (2, 10))", "ann"),
        ($"SELECT a_s FROM (SELECT id, dept FROM staff) PIVOT (SUM({id}) AS s FOR {dept} IN (10 AS a, 20 AS b))", "4"),
        ($"SELECT SUM(v) FROM (SELECT * FROM staff) UNPIVOT (v FOR k IN ({id} AS 'i', {dept} AS 'd'))", "46"),
    ];
}
