using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// A subquery that stands for one value, as <c>(SELECT name FROM customers c WHERE c.id = o.customer)</c>: its
/// value where it has a row, NULL where it has none, and an error where it has more. The subquery is planned as a
/// join with the whole table, and a second row there for a row the statement never asks about is no error.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OneValueSubqueryTests(SharedSidecar sidecar, SharedPostgres postgres) : DealTables(sidecar, postgres, Deals)
{
    private readonly SharedSidecar _sidecar = sidecar;

    // Two deals are a month long, one has no date, and 5 is missing.
    private static readonly Deal[] Deals =
    [
        Deal.Of(1, new DateTime(2026, 1, 31), 1), Deal.Of(2, new DateTime(2024, 2, 29), 12), Deal.Of(3, new DateTime(2025, 12, 15), 1),
        Deal.Of(4, new DateTime(1969, 12, 31), -10), new(6, null, null, null, 3),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ByMonths = "(SELECT b.id FROM deals b WHERE b.months = a.months)";

    public static TheoryData<string, string> Statements => new()
    {
        // In a select list: about this row, about the next, and about none of them.
        { "SELECT id, (SELECT b.day FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|2026-01-31 2|2024-02-29 3|2025-12-15 4|1969-12-31 6|null" },
        { "SELECT id, (SELECT b.id FROM deals b WHERE b.id = a.id + 1) FROM deals a ORDER BY id", "1|2 2|3 3|4 4|null 6|null" },
        { "SELECT id, (SELECT months FROM deals WHERE id = 2) FROM deals ORDER BY id", "1|12 2|12 3|12 4|12 6|12" },
        { "SELECT (SELECT id FROM deals WHERE id = 99), (SELECT id FROM deals WHERE id = 3)", "null|3" },
        { "SELECT id, COALESCE((SELECT b.id FROM deals b WHERE b.id = a.id + 1), -1) FROM deals a ORDER BY id", "1|2 2|3 3|4 4|-1 6|-1" },
        { "SELECT id, (SELECT b.id FROM deals b WHERE b.id = a.id) + (SELECT c.months FROM deals c WHERE c.id = a.id) FROM deals a ORDER BY id", "1|2 2|14 3|4 4|-6 6|9" },
        { "SELECT id, (SELECT b.id FROM deals b WHERE b.id > a.id AND b.id < a.id + 2) FROM deals a ORDER BY id", "1|2 2|3 3|4 4|null 6|null" },
        { "SELECT months, SUM((SELECT b.id FROM deals b WHERE b.id = a.id)) FROM deals a GROUP BY months ORDER BY 1", "-10|4 1|4 3|6 12|2" },
        // One inside another, and over a union, a DISTINCT and a GROUP BY.
        { "SELECT id, (SELECT (SELECT c.id FROM deals c WHERE c.id = b.id - 1) FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|null 2|1 3|2 4|3 6|null" },
        { "SELECT id, (SELECT b.id FROM deals b WHERE b.id = a.id UNION SELECT b.id FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|1 2|2 3|3 4|4 6|6" },
        { "SELECT id, (SELECT DISTINCT b.months FROM deals b WHERE b.months = a.months) FROM deals a ORDER BY id", "1|1 2|12 3|1 4|-10 6|3" },
        { "SELECT id, (SELECT b.months FROM deals b WHERE b.months = a.months GROUP BY b.months) FROM deals a ORDER BY id", "1|1 2|12 3|1 4|-10 6|3" },
        // Held to one row by LIMIT 1, as the error says to.
        { "SELECT id, (SELECT b.id FROM deals b WHERE b.months = a.months ORDER BY b.id DESC LIMIT 1) FROM deals a ORDER BY id", "1|3 2|2 3|3 4|4 6|6" },
        { "SELECT id, (SELECT b.months FROM deals b WHERE b.months = a.months LIMIT 1) FROM deals a ORDER BY id", "1|1 2|12 3|1 4|-10 6|3" },
        // In a condition, a join's too, and in an order.
        { "SELECT id FROM deals WHERE months = (SELECT months FROM deals WHERE id = 1) ORDER BY id", "1 3" },
        { "SELECT a.id FROM deals a WHERE (SELECT b.months FROM deals b WHERE b.id = a.id) > 1 ORDER BY id", "2 6" },
        { "SELECT a.id FROM deals a WHERE a.id < 4 AND EXISTS (SELECT 1 FROM deals c WHERE c.id = (SELECT b.id FROM deals b WHERE b.id = a.id + 1)) ORDER BY id", "1 2 3" },
        { "SELECT a.id, b.id FROM deals a JOIN deals b ON b.id = (SELECT c.id FROM deals c WHERE c.id = a.id) ORDER BY 1", "1|1 2|2 3|3 4|4 6|6" },
        { "SELECT a.id, b.id FROM deals a LEFT JOIN deals b ON b.id = (SELECT c.id FROM deals c WHERE c.id = a.id + 1) ORDER BY 1", "1|2 2|3 3|4 4|null 6|null" },
        { "SELECT id FROM deals ORDER BY (SELECT b.months FROM deals b WHERE b.id = deals.id), id", "4 1 3 6 2" },
        // Every kind of value.
        { "SELECT id, (SELECT b.id > 2 FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|False 2|False 3|True 4|True 6|True" },
        { "SELECT id, (SELECT CAST(b.months AS DECIMAL(9, 2)) FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|1.00 2|12.00 3|1.00 4|-10.00 6|3.00" },
        { "SELECT id, (SELECT CAST(b.months AS DOUBLE) / 4 FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|0.25 2|3 3|0.25 4|-2.5 6|0.75" },
        { "SELECT id, (SELECT 'no ' || CAST(b.id AS VARCHAR(9)) FROM deals b WHERE b.id = a.id) FROM deals a ORDER BY id", "1|no 1 2|no 2 3|no 3 4|no 4 6|no 6" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task A_subquery_gives_its_one_value_everywhere(string sql, string answer)
    {
        foreach (var row in Places)
        {
            var place = row.Data;
            await using var engine = await EngineAsync(place);
            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await RowsAsync(engine, sql))}");
        }
    }

    /// <summary>The value may be one a run is given.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_parameter_says_which_row(string place)
    {
        await using var engine = await EngineAsync(place);
        const string sql = "SELECT id, (SELECT b.months FROM deals b WHERE b.id = ?) FROM deals WHERE id < 3 ORDER BY id";
        Assert.Equal(["1|12", "2|12"], await RowsAsync(engine, sql, 2));
        Assert.Equal(["1|null", "2|null"], await RowsAsync(engine, sql, 5));
    }

    /// <summary>
    /// A second row is an error, and not the first row's value: SQLite gives that, and SQL and the other databases do
    /// not. It is one where the values are the same, and where they are NULL.
    /// </summary>
    [Theory]
    [InlineData("SELECT id, " + ByMonths + " FROM deals a ORDER BY id")]
    [InlineData("SELECT id FROM deals a WHERE " + ByMonths + " = 2")]
    [InlineData("SELECT (SELECT months FROM deals WHERE id IN (1, 3))")]
    [InlineData("SELECT (SELECT CAST(NULL AS INTEGER) FROM deals WHERE id IN (1, 3))")]
    [InlineData("SELECT (SELECT id FROM deals)")]
    public async Task A_second_row_is_an_error_everywhere(string sql)
    {
        foreach (var row in Places)
        {
            await using var engine = await EngineAsync(row.Data);
            var failed = await Assert.ThrowsAsync<ExecutionException>(() => RowsAsync(engine, sql));
            Assert.Contains("A subquery that stands for one value gave more than one row.", failed.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Deals 1 and 3 share their months, and these statements never ask either for the deal that has them: so they
    /// have an answer, whatever the subquery would give for the others.
    /// </summary>
    /// <remarks>
    /// A subquery inside another is read for each row of the one around it, before that is joined to the outer row,
    /// so its second row may be an error a database that runs subqueries one row at a time does not raise.
    /// </remarks>
    [Theory]
    [InlineData("SELECT id, " + ByMonths + " FROM deals a WHERE a.id = 2", "2|2")]
    [InlineData("SELECT x.id, x.v FROM (SELECT id, months, " + ByMonths + " AS v FROM deals a) x WHERE x.months <> 1 ORDER BY 1", "2|2 4|4 6|6")]
    [InlineData("SELECT id, CASE WHEN months <> 1 THEN " + ByMonths + " ELSE -1 END FROM deals a ORDER BY id", "1|-1 2|2 3|-1 4|4 6|6")]
    [InlineData("SELECT id, CASE WHEN months > 99 THEN (SELECT b.id FROM deals b) ELSE 0 END FROM deals a ORDER BY id", "1|0 2|0 3|0 4|0 6|0")]
    [InlineData("SELECT id FROM deals a WHERE months <> 1 AND " + ByMonths + " >= 0 ORDER BY id", "2 4 6")]
    [InlineData("SELECT id FROM deals a WHERE " + ByMonths + " = 2 AND id = 2", "2")]
    [InlineData("SELECT SUM(CASE WHEN months <> 1 THEN " + ByMonths + " END) FROM deals a", "12")]
    [InlineData("SELECT SUM(" + ByMonths + ") FILTER (WHERE months <> 1) FROM deals a", "12")]
    [InlineData("SELECT a.id, c.id FROM deals a JOIN deals c ON c.id = a.id WHERE a.id > 3 AND " + ByMonths + " = c.id ORDER BY 1", "4|4 6|6")]
    public async Task A_row_the_statement_does_not_ask_about_does_not_fail_it(string sql, string answer)
    {
        foreach (var row in Places)
        {
            var place = row.Data;
            await using var engine = await EngineAsync(place);
            Assert.Equal($"{place}: {answer}", $"{place}: {string.Join(' ', await RowsAsync(engine, sql))}");
        }
    }

    private sealed record Ticket(int Id, Guid Ref, byte[] Mark);

    /// <summary>
    /// An id is a value as any other, though PostgreSQL has no <c>MIN</c> of one, and neither does the statement that
    /// asks for that: ChalkQL takes the least there itself, in the order it gives them everywhere.
    /// </summary>
    [Theory]
    [InlineData("vectorised")]
    [InlineData("reference")]
    [InlineData("duckdb")]
    [InlineData("postgresql")]
    public async Task An_id_is_one_value_too(string place)
    {
        Assert.SkipWhen(!_sidecar.Sidecar.IsAvailable, _sidecar.SkipReason ?? string.Empty);
        const string table = "CREATE TABLE tickets(id INTEGER NOT NULL, ref UUID NOT NULL, mark {0} NOT NULL); INSERT INTO tickets VALUES "
            + "(1, '80000000-0000-0000-0000-000000000000', '{1}01'), (2, 'ff000000-0000-0000-0000-000000000001', '{1}02'), "
            + "(3, '7f000000-0000-0000-0000-0000000000ff', '{1}ff')";
        ISourceRuntime source;
        if (place == "postgresql")
        {
            var connection = await PostgresDatabaseAsync();
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync(Ct);
            await using var create = new NpgsqlCommand(string.Format(CultureInfo.InvariantCulture, table, "BYTEA", "\\x"), db);
            await create.ExecuteNonQueryAsync(Ct);
            source = new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
                .Dialect(DialectProfiles.PostgreSql).Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql)).DiscoverTables("public").Build();
        }
        else if (place == "duckdb")
        {
            var connection = "DataSource=" + await DuckFileAsync();
            await using (var db = new DuckDBConnection(connection))
            {
                await db.OpenAsync(Ct);
                await using var create = db.CreateCommand();
                create.CommandText = string.Format(CultureInfo.InvariantCulture, table, "BLOB", "\\x");
                await create.ExecuteNonQueryAsync(Ct);
            }

            source = DuckDbSources.AddDuckDbSource("db", connection).Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb)).DiscoverTables().Build();
        }
        else
        {
            source = new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("tickets", new Ticket[]
            {
                new(1, new Guid("80000000-0000-0000-0000-000000000000"), [1]), new(2, new Guid("ff000000-0000-0000-0000-000000000001"), [2]),
                new(3, new Guid("7f000000-0000-0000-0000-0000000000ff"), [255]),
            }).Build();
        }

        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "one-value-ids-" + place,
                Sources = [source],
                Planner = _sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised },
            },
            Ct);

        Assert.Equal(
            ["1|ff000000-0000-0000-0000-000000000001", "2|7f000000-0000-0000-0000-0000000000ff", "3|null"],
            await RowsAsync(engine, "SELECT id, (SELECT b.ref FROM tickets b WHERE b.id = a.id + 1) FROM tickets a ORDER BY id"));
        Assert.Equal(["3"], await RowsAsync(engine, "SELECT id FROM tickets a WHERE ref = (SELECT b.ref FROM tickets b WHERE b.id = 3)"));
        Assert.Equal(["2"], await RowsAsync(engine, "SELECT id FROM tickets a WHERE mark = (SELECT b.mark FROM tickets b WHERE b.id = 2)"));
        Assert.Equal(
            ["7f000000-0000-0000-0000-0000000000ff|ff000000-0000-0000-0000-000000000001"],
            await RowsAsync(engine, "SELECT MIN(ref), MAX(ref) FROM tickets"));
    }

    private sealed record Trade(int Id, int Desk, int Qty);

    private sealed record Desk(int Id, string Name, int Head);

    private static readonly Trade[] Trades = [new(1, 1, 5), new(2, 2, 7), new(3, 1, 9), new(4, 9, 1), new(5, 0, 3)];

    private static readonly Desk[] Desks = [new(1, "FX", 11), new(2, "EQ", 12), new(3, "RV", 12)];

    private async Task<ChalkEngine> DesksAsync(ExecutionEngine executor, TableEntitlementDescriptor? policy = null)
    {
        Assert.SkipWhen(!_sidecar.Sidecar.IsAvailable, _sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "one-value-" + executor + (policy is null ? string.Empty : "-policy-" + Guid.NewGuid().ToString("N")),
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("trades", Trades, t => t.UniqueKey(x => x.Id))
                        .AddTable("desks", Desks, t =>
                        {
                            t.UniqueKey(x => x.Id);
                            if (policy is not null)
                            {
                                t.Entitlement(policy);
                            }
                        }).Build(),
                ],
                Planner = _sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = executor },
            },
            Ct);
    }

    /// <summary>A key that pins the subquery to a row leaves nothing to count: it is a join with that row.</summary>
    [Theory]
    [InlineData("SELECT id, (SELECT d.name FROM desks d WHERE d.id = t.desk) FROM trades t ORDER BY id", false, "1|FX 2|EQ 3|FX 4|null 5|null")]
    [InlineData("SELECT id, (SELECT d.name FROM desks d WHERE t.desk = d.id AND d.head > 11) FROM trades t ORDER BY id", false, "1|null 2|EQ 3|null 4|null 5|null")]
    [InlineData("SELECT id, (SELECT d.name FROM desks d WHERE d.id = 2) FROM trades t ORDER BY id", false, "1|EQ 2|EQ 3|EQ 4|EQ 5|EQ")]
    [InlineData("SELECT id, (SELECT d.name FROM desks d WHERE d.head = t.desk + 10) FROM trades t WHERE t.desk <> 2 ORDER BY id", true, "1|FX 3|FX 4|null 5|null")]
    public async Task A_key_leaves_nothing_to_count(string sql, bool counts, string answer)
    {
        foreach (var executor in (ExecutionEngine[])[ExecutionEngine.Vectorised, ExecutionEngine.Reference])
        {
            await using var engine = await DesksAsync(executor);
            var prepared = await engine.PrepareAsync(sql, ct: Ct);
            Assert.Equal(
                counts,
                PlanWalker.AllExprs(prepared.Plan).Any(e => e.KindCase == Expr.KindOneofCase.Call && e.Call.Function == FunctionId.OneRow));
            Assert.Equal(answer, string.Join(' ', await RowsAsync(engine, sql)));
        }
    }

    /// <summary>
    /// A key is held to one row by one value. A volatile function is asked again for each row, so it holds nothing:
    /// here it gives each desk's own id, and all of them are the subquery's rows.
    /// </summary>
    [Theory]
    [InlineData(ExecutionEngine.Vectorised)]
    [InlineData(ExecutionEngine.Reference)]
    public async Task A_volatile_function_does_not_hold_a_key_to_one_row(ExecutionEngine executor)
    {
        Assert.SkipWhen(!_sidecar.Sidecar.IsAvailable, _sidecar.SkipReason ?? string.Empty);
        var calls = 0;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "one-value-volatile-" + executor,
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("desks", Desks, t => t.UniqueKey(x => x.Id))
                        .AddFunction("next_id", f => f.Scalar<int, int>("after").Strict().Volatile().Client()).Build(),
                ],
                Planner = _sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = executor },
                Functions = registry => registry.AddScalar<int, int>("next_id", after => after + Interlocked.Increment(ref calls)),
            },
            Ct);

        var failed = await Assert.ThrowsAsync<ExecutionException>(
            () => RowsAsync(engine, "SELECT x.n, (SELECT d.name FROM desks d WHERE d.id = next_id(0)) FROM (VALUES (1), (2)) AS x(n)"));

        Assert.Contains("gave more than one row", failed.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The rows a caller may not see are not the subquery's, and a column they may only see masked is compared as its
    /// mask. A mask gives many rows one key, so the key holds nothing to a row there: a trade of desk 0 has them all,
    /// which is an error and not a trade given three times.
    /// </summary>
    [Fact]
    public async Task A_policy_is_applied_before_the_rows_are_counted()
    {
        var context = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["user"] = "clerk" } };
        const string sql = "SELECT id, (SELECT d.name FROM desks d WHERE d.id = t.desk) FROM trades t WHERE t.id <= ? ORDER BY id";
        foreach (var executor in (ExecutionEngine[])[ExecutionEngine.Vectorised, ExecutionEngine.Reference])
        {
            await using (var rows = await DesksAsync(executor, new TableEntitlementDescriptor { RowPredicate = "id <> 1" }))
            {
                Assert.Equal("1|null 2|EQ 3|null 4|null 5|null", await EntitledAsync(rows, sql, context, 5));

                // Two desks have head 12, and both may be seen; head 11's may not.
                const string byHead = "SELECT id, (SELECT d.name FROM desks d WHERE d.head = 10 + t.desk) FROM trades t WHERE t.id <> 2 AND t.id <= ? ORDER BY id";
                Assert.Equal("1|null 3|null 4|null 5|null", await EntitledAsync(rows, byHead, context, 5));
            }

            await using var masked = await DesksAsync(executor, new TableEntitlementDescriptor
            {
                Columns = [new ColumnEntitlementDescriptor { Column = 0, Mask = "0", Otherwise = Chalk.Entitlements.Disclosure.Masked }],
            });
            Assert.Equal("1|null 2|null 3|null 4|null", await EntitledAsync(masked, sql, context, 4));
            var failed = await Assert.ThrowsAsync<ExecutionException>(() => EntitledAsync(masked, sql, context, 5));
            Assert.Contains("gave more than one row", failed.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A masked value is given masked and called masked, whether a key holds it to one row or the rows are counted.</summary>
    [Theory]
    [InlineData("SELECT t.id, (SELECT d.name FROM desks d WHERE d.id = t.desk) AS v FROM trades t ORDER BY t.id", "1|F 2|E 3|F 4|null 5|null")]
    [InlineData("SELECT t.id, (SELECT d.name FROM desks d WHERE d.id + 0 = t.desk) AS v FROM trades t ORDER BY t.id", "1|F 2|E 3|F 4|null 5|null")]
    [InlineData("SELECT t.id, LOWER((SELECT d.name || '!' FROM desks d WHERE d.id = t.desk)) AS v FROM trades t ORDER BY t.id", "1|f! 2|e! 3|f! 4|null 5|null")]
    [InlineData("SELECT t.id, (SELECT CHAR_LENGTH(d.name) FROM desks d WHERE d.id = t.desk) AS v FROM trades t ORDER BY t.id", "1|1 2|1 3|1 4|null 5|null")]
    [InlineData("SELECT t.id, (SELECT d.name FROM desks d WHERE d.id = t.desk) = 'FX' AS v FROM trades t WHERE t.id < 3 ORDER BY t.id", "1|False 2|False")]
    public async Task A_masked_value_is_given_and_called_masked(string sql, string answer)
    {
        var context = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["user"] = "clerk" } };
        foreach (var executor in (ExecutionEngine[])[ExecutionEngine.Vectorised, ExecutionEngine.Reference])
        {
            await using var engine = await DesksAsync(executor, new TableEntitlementDescriptor
            {
                Columns = [new ColumnEntitlementDescriptor { Column = 1, Mask = "SUBSTRING(name, 1, 1)", Otherwise = Chalk.Entitlements.Disclosure.Masked }],
            });
            var prepared = await engine.WithEntitlements().PrepareAsync(sql, context, ct: Ct);
            Assert.Equal([ReportedDisclosure.Full, ReportedDisclosure.Masked], prepared.Columns.Select(c => c.Disclosure));
            Assert.Equal(answer, await EntitledAsync(engine, sql, context));
        }
    }

    /// <summary>One value is one row's, so a column a caller may only aggregate is refused as it, key or none.</summary>
    [Theory]
    [InlineData("SELECT id, (SELECT d.head FROM desks d WHERE d.id = t.desk) FROM trades t")]
    [InlineData("SELECT id, (SELECT d.head FROM desks d WHERE d.name = 'FX') FROM trades t")]
    public async Task An_aggregate_only_column_is_refused(string sql)
    {
        await using var engine = await DesksAsync(ExecutionEngine.Vectorised, new TableEntitlementDescriptor
        {
            Columns = [new ColumnEntitlementDescriptor { Column = 2, AggregateOnlyFunctions = ["SUM"], MinGroupSize = 1, Otherwise = Chalk.Entitlements.Disclosure.AggregateOnly }],
        });
        var context = new RequestContext { Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["user"] = "auditor" } };

        var refused = await Assert.ThrowsAsync<EntitlementException>(() => EntitledAsync(engine, sql, context));

        Assert.Equal(RefusalReason.PopulationOnly, refused.Refusal!.Reason);
        Assert.Equal("head", refused.Refusal.Column);
    }

    private static async Task<string> EntitledAsync(ChalkEngine engine, string sql, RequestContext context, params object?[] values)
    {
        var entitled = engine.WithEntitlements();
        var prepared = await entitled.PrepareAsync(sql, context, ct: Ct);
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)values, ct: Ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(batch.ToRows().Select(row => string.Join("|", row.Select(Text))));
            }
        }

        return string.Join(' ', rows);
    }

    /// <summary>A list has no least value to hold the subquery to one row by, so it is refused, saying what to write.</summary>
    [Fact]
    public async Task A_list_is_refused_by_name()
    {
        await using var engine = await DesksAsync(ExecutionEngine.Vectorised);
        const string lists = "(SELECT head, ARRAY_AGG(id) AS ids FROM desks GROUP BY head)";
        var options = new PrepareOptions { Libraries = [SqlLibrary.Postgresql] };

        var refused = await Assert.ThrowsAsync<PlanningException>(
            async () => await engine.PrepareAsync($"SELECT id, (SELECT ids FROM {lists} l WHERE l.head + 0 = t.qty) FROM trades t", options, Ct));
        Assert.Contains("a subquery that stands for one value of type", refused.Message, StringComparison.Ordinal);

        var limited = await engine.PrepareAsync($"SELECT id, (SELECT CARDINALITY(ids) FROM {lists} l WHERE l.head = t.desk + 10 LIMIT 1) FROM trades t ORDER BY id", options, Ct);
        Assert.DoesNotContain(PlanWalker.AllExprs(limited.Plan), e => e.KindCase == Expr.KindOneofCase.Call && e.Call.Function == FunctionId.OneRow);
        await engine.PrepareAsync($"SELECT id, (SELECT ids FROM {lists} l WHERE l.head = t.desk + 10 LIMIT 1) FROM trades t", options, Ct);

        // A group's key holds it to one group, so there is nothing to count.
        var grouped = await engine.PrepareAsync($"SELECT id, (SELECT ids FROM {lists} l WHERE l.head = t.desk + 10) FROM trades t WHERE id = 2", options, Ct);
        await using var run = await engine.ExecuteAsync(grouped, ct: Ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                Assert.Equal([2, 3], Assert.IsAssignableFrom<System.Collections.IEnumerable>(Assert.Single(batch.ToRows())[1]).Cast<object>().Select(Convert.ToInt32));
            }
        }
    }
}
