using System.Data;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;
using Disclosure = Chalk.Entitlements.Disclosure;

namespace Chalk.Tds.Tests;

/// <summary>
/// An entitled engine behind the endpoint: every statement runs under the access policy, with the request
/// context the host gave the login. A caller sees through this endpoint exactly what they see through the
/// ADO.NET provider, and nothing more.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PolicyTests(SharedSidecar sidecar)
{
    private const string Members = "SELECT id FROM members ORDER BY id";

    /// <summary>A caller the host accepts and gives no context.</summary>
    private const string Bare = "bare";

    [Theory]
    [InlineData("u1")]
    [InlineData("u2")]
    [InlineData("u5")]
    public async Task A_caller_sees_what_the_policy_gives_them(string user)
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);

        await using var connection = await host.OpenAsync(user);
        var rows = await TdsHost.QueryAsync(connection, Members);

        Assert.Equal(await DirectAsync(entitled, ContextOf(user), Members), rows.Select(r => r[0]));
    }

    /// <summary>
    /// A policy withholds a column that is never NULL from some rows and not from others. What it withholds is NULL
    /// like any other to the caller, so SQL Server's order has it lowest: a column's own type is not what they see.
    /// </summary>
    [Theory]
    [InlineData(PlansFor.Everyone)]
    [InlineData(PlansFor.EachContext)]
    public async Task What_a_policy_withholds_sorts_as_null_does(PlansFor plans)
    {
        const string Sql = "SELECT org_id, id FROM orders ORDER BY org_id{0}, id";
        await using var engine = await EngineAsync();
        Assert.False(engine.Catalog.Schemas[0].FindTable("orders")!.Columns.Single(c => c.Name == "org_id").Type.Nullable);
        await using var host = await TdsHost.StartAsync(engine.WithEntitlements(), PolicyCorpus.Login, PolicyCorpus.Planning(plans));
        await using var connection = await host.OpenAsync("u15-a-vendor-and-an-org");

        var up = await TdsHost.QueryAsync(connection, string.Format(System.Globalization.CultureInfo.InvariantCulture, Sql, string.Empty));
        var down = await TdsHost.QueryAsync(connection, string.Format(System.Globalization.CultureInfo.InvariantCulture, Sql, " DESC"));

        Assert.Contains(up, r => r[0] is null);
        Assert.Contains(up, r => r[0] is not null);
        Assert.Equal(up.OrderBy(r => (int?)r[0]).ThenBy(r => (int)r[1]!), up);
        Assert.Equal(up.OrderByDescending(r => (int?)r[0]).ThenBy(r => (int)r[1]!).Select(r => r[1]), down.Select(r => r[1]));

        // In a list as well, where the rows it withholds the column from are at the end NULL is at.
        var withheld = up.Where(r => r[0] is null).Select(r => (int)r[1]!).Order().ToList();
        Assert.Equal(withheld, (await ListedAsync(" ASC")).Take(withheld.Count).Order());
        Assert.Equal(withheld, (await ListedAsync(" DESC")).TakeLast(withheld.Count).Order());

        async Task<IEnumerable<int>> ListedAsync(string direction) => ((string)Assert.Single(await TdsHost.QueryAsync(
                connection, "SELECT STRING_AGG(CAST(id AS varchar(10)), ',') WITHIN GROUP (ORDER BY org_id" + direction + ") FROM orders"))[0]!)
            .Split(',').Select(id => int.Parse(id, CultureInfo.InvariantCulture)).ToList();
    }

    [Fact]
    public async Task Two_callers_see_different_rows()
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);

        await using var first = await host.OpenAsync("u1");
        await using var second = await host.OpenAsync("u5");

        Assert.NotEqual(
            (await TdsHost.QueryAsync(first, Members)).Select(r => r[0]),
            (await TdsHost.QueryAsync(second, Members)).Select(r => r[0]));
    }

    /// <summary>
    /// A caller's grants change, and then go, while their connection is open: a statement it has prepared and the
    /// tables it lists follow at the next request, however the host shares plans, and the host tells the endpoint
    /// nothing but the context it gives when asked.
    /// </summary>
    [Theory]
    [InlineData(PlansFor.Everyone)]
    [InlineData(PlansFor.EachContext)]
    [InlineData(PlansFor.EachSetOfEntitlements)]
    public async Task A_change_of_grants_takes_effect_on_an_open_connection(PlansFor plans)
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        RequestContext? now = ContextOf("u1");
        await using var host = await TdsHost.StartAsync(entitled, PolicyCorpus.Login, PolicyCorpus.Planning(plans), contextNow: () => now);
        await using var connection = await host.OpenAsync("u1");
        await using var command = new SqlCommand("SELECT id FROM members WHERE id > @least ORDER BY id", connection);
        command.Parameters.Add("@least", System.Data.SqlDbType.Int).Value = 0;
        await command.PrepareAsync(Ct);
        var answers = new HashSet<string>(StringComparer.Ordinal);

        foreach (var grants in new[] { "u1", "u2", "u4", "u5", "u1" })
        {
            now = ContextOf(grants);
            var rows = new List<object?>();
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                while (await reader.ReadAsync(Ct))
                {
                    rows.Add(reader.GetValue(0));
                }
            }

            Assert.Equal(await DirectAsync(entitled, now, "SELECT id FROM members WHERE id > 0 ORDER BY id"), rows);
            answers.Add(string.Join(',', rows));
            await using var fresh = await host.OpenAsync("u1");
            Assert.Equal(await TdsHost.QueryAsync(fresh, ExcelConnector.Columns), await TdsHost.QueryAsync(connection, ExcelConnector.Columns));
        }

        Assert.True(answers.Count > 1, "the grants tried all give the same rows, so nothing was seen to change");
        now = null;
        await Assert.ThrowsAsync<SqlException>(() => command.ExecuteReaderAsync(Ct));
    }

    /// <summary>
    /// The policy over a table changes while a caller is connected, with a statement prepared: the next request on
    /// the connection runs under the new one, and the listing shows what it gives.
    /// </summary>
    [Theory]
    [InlineData(PlansFor.Everyone)]
    [InlineData(PlansFor.EachContext)]
    [InlineData(PlansFor.EachSetOfEntitlements)]
    public async Task A_change_of_policy_takes_effect_on_an_open_connection(PlansFor plans)
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await TdsHost.StartAsync(entitled, PolicyCorpus.Login, PolicyCorpus.Planning(plans), contextNow: () => ContextOf("u1"));
        await using var connection = await host.OpenAsync("u1");
        await using var command = new SqlCommand("SELECT id FROM members WHERE id > @least ORDER BY id", connection);
        command.Parameters.Add("@least", System.Data.SqlDbType.Int).Value = 0;
        await command.PrepareAsync(Ct);
        var members = RefreshTarget.Table(engine.Catalog.Schemas[0].Name, "members");
        var before = engine.Catalog.Schemas[0].FindTable("members")!.Entitlement!;
        var given = await RowsAsync();
        var listed = await ListedAsync();
        Assert.True(given.Count > 1 && listed.Contains("last_name"));

        await engine.RefreshAsync(r => r.Entitle(members, new() { RowPredicate = "id = 1" }), Ct);
        Assert.Equal([1], await RowsAsync());

        var hidden = engine.Catalog.Schemas[0].FindTable("members")!.Columns.ToList().FindIndex(c => c.Name == "last_name");
        await engine.RefreshAsync(
            r => r.Entitle(members, new() { Columns = [new ColumnEntitlementDescriptor { Column = hidden, Otherwise = Disclosure.None }] }), Ct);
        Assert.True((await RowsAsync()).Count > given.Count);
        Assert.DoesNotContain("last_name", await ListedAsync());

        await engine.RefreshAsync(r => r.Entitle(members, before), Ct);
        Assert.Equal(given, await RowsAsync());
        Assert.Equal(listed, await ListedAsync());

        async Task<List<object>> RowsAsync()
        {
            var rows = new List<object>();
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(reader.GetValue(0));
            }

            return rows;
        }

        async Task<List<string>> ListedAsync() =>
            [.. (await TdsHost.QueryAsync(connection, ExcelConnector.Columns)).Where(r => r.Contains("members")).SelectMany(r => r.OfType<string>())];
    }

    /// <summary>A parameter is typed through the policy, under the caller's context, as a literal would be.</summary>
    [Fact]
    public async Task A_statement_with_parameters_runs_under_the_policy()
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);

        await using var connection = await host.OpenAsync("u2");
        var rows = await TdsHost.QueryAsync(connection, "SELECT id FROM members WHERE id > @least ORDER BY id", ("@least", 0));

        Assert.Equal(await DirectAsync(entitled, ContextOf("u2"), "SELECT id FROM members WHERE id > 0 ORDER BY id"), rows.Select(r => r[0]));
    }

    /// <summary>The host accepts them and gives them no context: they are refused at the login, with a number that asks for no other password.</summary>
    [Fact]
    public async Task A_caller_the_host_gives_no_context_is_refused_at_the_login()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        var failure = await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(Bare));

        Assert.Equal(50_000, failure.Number);
        Assert.Contains("gives this caller no request context", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The property the navigator needs, for every principal of the fixture: each table listed opens with
    /// every column listed for it as a value, as the connector opens one; a column described as for aggregates
    /// only answers the aggregates named, grouped as the connector groups, and opening it is refused by name;
    /// and each column left out is refused as a value or comes back disclosing nothing.
    /// </summary>
    [Fact]
    public async Task What_is_listed_opens_and_what_is_not_is_refused_for_every_principal()
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);
        var (opened, aggregated) = (0, 0);

        foreach (var (name, context) in TenancyFixture.Principals)
        {
            await using var connection = await host.OpenAsync(name);
            var tables = (await TdsHost.QueryAsync(connection, ExcelConnector.Tables)).Select(r => ((string)r[1]!, (string)r[2]!)).ToList();
            var columns = (await TdsHost.QueryAsync(connection, ExcelConnector.Columns)).ToLookup(r => ((string)r[0]!, (string)r[1]!));
            Assert.Equal(tables, columns.Select(c => c.Key));

            foreach (var (schema, table) in tables)
            {
                var listed = columns[(schema, table)].Select(r => (Name: (string)r[2]!, Description: (string?)r[11])).ToList();
                Assert.Equal(Enumerable.Range(1, listed.Count).Select(i => (long)i), columns[(schema, table)].Select(r => (long)r[3]!));
                var values = listed.Where(c => c.Description is null).Select(c => c.Name).ToList();
                if (values.Count > 0)
                {
                    await TdsHost.QueryAsync(connection, Opening(schema, table, values));
                    opened++;
                }

                foreach (var (column, description) in listed.Where(c => c.Description is not null))
                {
                    Assert.StartsWith("Aggregates only: ", description, StringComparison.Ordinal);
                    foreach (var function in description!["Aggregates only: ".Length..].TrimEnd('.').Split(", "))
                    {
                        await TdsHost.QueryAsync(connection, $"select {function}({Quote(column)}) as [C1] from {Quote(schema)}.{Quote(table)} as [_]");
                    }

                    var refused = await Assert.ThrowsAsync<SqlException>(
                        () => TdsHost.QueryAsync(connection, Opening(schema, table, [.. values, column])));
                    Assert.Contains(column, refused.Message, StringComparison.Ordinal);
                    aggregated++;
                }
            }

            foreach (var schema in engine.Catalog.Schemas)
            {
                foreach (var table in schema.Tables)
                {
                    foreach (var column in table.Columns.Where(c => !columns[(schema.Name, table.Name)].Any(r => (string)r[2]! == c.Name)))
                    {
                        Assert.True(
                            await RefusedOrRedactedAsync(entitled, context, $"SELECT \"{column.Name}\" FROM \"{schema.Name}\".\"{table.Name}\""),
                            $"{name}: {schema.Name}.{table.Name}.{column.Name} is not listed, and selecting it is neither refused nor redacted");
                    }
                }
            }
        }

        Assert.True(
            opened > 20 && aggregated > 0,
            $"{opened} tables were opened and {aggregated} columns were aggregated");
    }

    private sealed record Payment(int Id, string Desk, decimal Amount, string Card);

    /// <summary>
    /// A column the policy lets the caller only aggregate is listed, and its description names the aggregates.
    /// One that discloses nothing is not listed at all.
    /// </summary>
    [Fact]
    public async Task A_column_for_aggregates_only_is_listed_and_says_so()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "tds-payments",
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable(
                        "payments",
                        [new Payment(1, "fx", 10m, "4111"), new Payment(2, "fx", 32m, "4222"), new Payment(3, "eq", 5m, "4333")],
                        t => t.Entitlement(new TableEntitlementDescriptor
                        {
                            Columns =
                            [
                                new ColumnEntitlementDescriptor
                                {
                                    Column = 2,
                                    AggregateOnlyFunctions = ["COUNT", "SUM", "SUM0"],
                                    MinGroupSize = 1,
                                    Otherwise = Disclosure.AggregateOnly,
                                },
                                new ColumnEntitlementDescriptor { Column = 3, Otherwise = Disclosure.None },
                            ],
                        })).Build(),
                ],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
        await using var host = await HostAsync(engine.WithEntitlements());
        await using var connection = await host.OpenAsync("u1");

        var listed = (await TdsHost.QueryAsync(connection, ExcelConnector.Columns)).Select(r => $"{r[2]}: {r[11] ?? "as a value"}");
        Assert.Equal(["id: as a value", "desk: as a value", "amount: Aggregates only: COUNT, SUM."], listed);

        // As the connector groups it, and as it opens the table with every column listed.
        var totals = await TdsHost.QueryAsync(
            connection, "select [rows].[desk] as [desk], sum([rows].[amount]) as [total] from [main].[payments] as [rows] group by [desk]");
        Assert.Equal(["eq 5", "fx 42"], totals.Select(r => $"{r[0]} {(decimal)r[1]!:0}").Order());
        var refused = await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(connection, Opening("main", "payments", ["id", "desk", "amount"])));
        Assert.Contains("main.payments.amount", refused.Message, StringComparison.Ordinal);
        Assert.Contains("SUM", refused.Message, StringComparison.Ordinal);
        await TdsHost.QueryAsync(connection, Opening("main", "payments", ["id", "desk"]));
    }

    /// <summary>The statement the connector opens a table with.</summary>
    private static string Opening(string schema, string table, IReadOnlyList<string> columns) =>
        $"select top 4096 {string.Join(", ", columns.Select(c => "[_]." + Quote(c)))} from {Quote(schema)}.{Quote(table)} as [_]";

    /// <summary>
    /// SQL Server's functions become ChalkQL's before the policy is applied, so a column inside one is guarded
    /// as it is in ChalkQL's own SQL: for each principal and each text column, the same rows or a refusal.
    /// </summary>
    [Fact]
    public async Task A_column_inside_a_function_is_guarded_as_in_chalkqls_own_sql()
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);
        var (answered, refused) = (0, 0);

        foreach (var (name, context) in TenancyFixture.Principals)
        {
            await using var connection = await host.OpenAsync(name);
            foreach (var (schema, table) in engine.Catalog.Schemas.SelectMany(s => s.Tables.Select(t => (s, t))))
            {
                foreach (var column in table.Columns.Where(c => c.Type.Kind == TypeKind.String))
                {
                    var from = $"{Quote(schema.Name)}.{Quote(table.Name)}";
                    var sent = $"select left({Quote(column.Name)}, 2) + right({Quote(column.Name)}, 1) from {from}";
                    var own = $"SELECT SUBSTRING(\"{column.Name}\", 1, 2) || SUBSTRING(\"{column.Name}\", GREATEST(CHAR_LENGTH(\"{column.Name}\"), 1), 1)"
                        + $" FROM \"{schema.Name}\".\"{table.Name}\"";
                    List<object?> wanted;
                    try
                    {
                        wanted = [.. await DirectAsync(entitled, context, own)];
                    }
                    catch (Exception e) when (e is PlanningException or ExecutionException or EntitlementException)
                    {
                        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, sent));
                        refused++;
                        continue;
                    }

                    var rows = (await TdsHost.QueryAsync(connection, sent)).Select(r => r[0]);
                    Assert.Equal(wanted.Order(), rows.Order());
                    answered++;
                }
            }
        }

        Assert.True(answered > 20 && refused > 0, $"{answered} columns were read and {refused} were refused");
    }

    /// <summary>
    /// What a caller is listed is asked of the planner once for everyone entitled to the same, and the
    /// statements it is read from take no place in the cache.
    /// </summary>
    [Fact]
    public async Task A_listing_is_shared_by_callers_entitled_to_the_same()
    {
        await using var engine = await EngineAsync();
        await using var data = engine.WithEntitlements().AsDataSource(PolicyCorpus.Planning(PlansFor.EachSetOfEntitlements));
        var listing = new CallerListing(data, (_, _, _) => { });
        var tables = engine.Catalog.Schemas.SelectMany(s => s.Tables.Select(t => (s, t))).ToList();
        async Task<List<string>> ListedAsync(string caller) =>
            [.. (await listing.ListAsync(PolicyCorpus.ContextOf(caller), tables, Ct)).SelectMany(t => t.Columns.Select(c => $"{t.Schema}.{t.Name}.{c.Name} {c.Disclosure}"))];

        foreach (var (caller, colleague) in PolicyCorpus.Callers.Zip(PolicyCorpus.Colleagues))
        {
            var before = listing.Probes;
            var own = await ListedAsync(caller);
            var asked = listing.Probes;
            Assert.True(asked >= before + tables.Count, $"{caller} was not asked about");
            Assert.Equal(own, await ListedAsync(colleague));
            Assert.Equal(asked, listing.Probes);
        }

        Assert.Equal(0, data.CachedStatements);
    }

    /// <summary>
    /// A host whose canonical form gives every caller one person's entitlements gives nobody that person's rows:
    /// everyone else's statements are refused, told only where the detail is, and the log names what differs.
    /// </summary>
    [Fact]
    public async Task A_canonical_form_with_anothers_entitlements_is_refused()
    {
        await using var engine = await EngineAsync();
        await using var host = await TdsHost.StartAsync(
            engine.WithEntitlements(), PolicyCorpus.Login, new ChalkDataSourceOptions { CanonicalContext = _ => ContextOf("u1") });
        await using var one = await host.OpenAsync("u1");
        await using var other = await host.OpenAsync("u2");

        Assert.NotEmpty(await TdsHost.QueryAsync(one, "SELECT id FROM members"));
        var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(other, "SELECT id FROM members"));

        Assert.Contains("its detail is in the server's log under correlation id", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("CanonicalContext", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ChalkDataSourceOptions.CanonicalContext gives 'user' values that are not the caller's", host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>A key is listed only where each of its columns is: it names them.</summary>
    [Fact]
    public async Task The_keys_listed_name_only_columns_listed()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());
        var seen = 0;

        foreach (var (name, _) in TenancyFixture.Principals)
        {
            await using var connection = await host.OpenAsync(name);
            var columns = (await TdsHost.QueryAsync(connection, ExcelConnector.Columns)).Select(r => (r[0], r[1], r[2])).ToHashSet();
            foreach (var key in await TdsHost.QueryAsync(connection, ExcelConnector.UniqueKeys))
            {
                Assert.Contains((key[0], key[1], key[3]), columns);
                seen++;
            }
        }

        Assert.True(seen > 0, "no principal was listed a key");
    }

    /// <summary>
    /// What a caller is told does not depend on how they ask: for every principal of the fixture, SQL Server's
    /// procedures and the JDBC driver's scripts list the tables and columns that Excel's connector is given, and
    /// no key, relation, index or privilege names a column that is not listed as a value.
    /// </summary>
    [Fact]
    public async Task Every_client_is_told_the_same_and_no_more()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());
        var (relations, keys, indexes) = (0, 0, 0);

        foreach (var (name, _) in TenancyFixture.Principals)
        {
            await using var connection = await host.OpenAsync(name);
            var told = await TdsHost.QueryAsync(connection, ExcelConnector.Columns);
            var columns = told.Select(r => (r[0], r[1], r[2], r[5], r[11])).ToList();
            var values = told.Where(r => r[11] is null).Select(r => (r[0], r[1], r[2])).ToHashSet();
            var tables = told.Select(r => (r[0], r[1])).Distinct().ToList();

            Assert.Equal(tables, (await TdsHost.QueryAsync(connection, "EXEC sp_tables")).Select(r => (r[1], r[2])));
            Assert.Equal(columns, (await TdsHost.QueryAsync(connection, "EXEC sp_columns_100 '%'")).Select(r => (r[1], r[2], r[3], r[5], r[11])));
            Assert.Equal(
                columns,
                (await TdsHost.QueryAsync(connection, JdbcDriver.Recorded["columns-100"], ("@P0", "%"), ("@P1", null), ("@P2", null), ("@P3", "%"), ("@P4", "3"), ("@P5", null)))
                    .Select(r => (r[1], r[2], r[3], r[5], r[11])));
            Assert.Equal(tables, (await TdsHost.QueryAsync(connection, "EXEC sp_table_privileges '%'")).Select(r => (r[1], r[2])));

            foreach (var (schema, table) in tables)
            {
                var about = $"'{table}', '{schema}'";
                foreach (var row in await TdsHost.QueryAsync(connection, "EXEC sp_fkeys " + $"@fktable_name = '{table}', @fktable_owner = '{schema}'"))
                {
                    Assert.Contains((row[1], row[2], row[3]), values);
                    Assert.Contains((row[5], row[6], row[7]), values);
                    relations++;
                }

                foreach (var row in await TdsHost.QueryAsync(connection, "EXEC sp_pkeys " + about))
                {
                    Assert.Contains((row[1], row[2], row[3]), values);
                    keys++;
                }

                foreach (var row in await TdsHost.QueryAsync(connection, "EXEC sp_statistics_100 " + about))
                {
                    // The table's own row, which says no count: the number is of every caller's rows.
                    Assert.Null(row[10]);
                    if ((short)row[6]! != 0)
                    {
                        Assert.Contains((row[1], row[2], row[8]), values);
                        indexes++;
                    }
                }

                Assert.Equal(
                    values.Where(v => (v.Item1, v.Item2).Equals((schema, table))).Select(v => v.Item3).Order(),
                    (await TdsHost.QueryAsync(connection, "EXEC sp_column_privileges " + about)).Select(r => r[3]).Order());
            }
        }

        Assert.True(relations > 0 && keys > 0 && indexes > 0, $"{relations} relations, {keys} keys and {indexes} indexes were listed");
    }

    /// <summary>A table that is not the caller's is answered as one there is not, whatever is asked about it.</summary>
    [Fact]
    public async Task A_table_that_is_not_the_callers_is_answered_as_one_there_is_not()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements(), bareHasContext: true);
        await using var member = await host.OpenAsync("u1");
        await using var bare = await host.OpenAsync(Bare);

        foreach (var question in new[]
        {
            "EXEC sp_tables '{0}'", "EXEC sp_columns_100 '{0}'", "EXEC sp_pkeys '{0}'", "EXEC sp_fkeys @fktable_name = '{0}'", "EXEC sp_fkeys '{0}'",
            "EXEC sp_statistics_100 '{0}'", "EXEC sp_special_columns_100 '{0}'", "EXEC sp_table_privileges '{0}'", "EXEC sp_column_privileges '{0}'",
        })
        {
            Assert.Empty(await TdsHost.QueryAsync(bare, string.Format(CultureInfo.InvariantCulture, question, "members")));
            Assert.Empty(await TdsHost.QueryAsync(bare, string.Format(CultureInfo.InvariantCulture, question, "no_such_table")));
        }

        Assert.NotEmpty(await TdsHost.QueryAsync(member, "EXEC sp_columns_100 'members'"));
    }

    /// <summary>A row limit is of the caller's own rows: the first of those the policy gives them.</summary>
    [Theory]
    [InlineData("u1")]
    [InlineData("u2")]
    [InlineData("u5")]
    public async Task A_row_limit_counts_the_callers_own_rows(string user)
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);
        await using var connection = await host.OpenAsync(user);
        await using (var limit = new SqlCommand("SET ROWCOUNT 2", connection))
        {
            await limit.ExecuteNonQueryAsync(Ct);
        }

        var rows = await TdsHost.QueryAsync(connection, Members);

        Assert.Equal((await DirectAsync(entitled, ContextOf(user), Members)).Take(2), rows.Select(r => r[0]));
    }

    /// <summary>
    /// A name in double quotes is the name it is in brackets, under the policy too: each caller has the same rows by
    /// either, and the policy's own values cannot be read by either.
    /// </summary>
    [Fact]
    public async Task A_name_in_double_quotes_is_under_the_policy_as_any_other()
    {
        await using var engine = await EngineAsync();
        var entitled = engine.WithEntitlements();
        await using var host = await HostAsync(entitled);
        var answers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var user in new[] { "u1", "u2", "u5" })
        {
            await using var connection = await host.OpenAsync(user);

            var rows = await TdsHost.QueryAsync(connection, "SELECT \"id\" FROM \"members\" ORDER BY \"id\";");

            Assert.Equal(await DirectAsync(entitled, ContextOf(user), Members), rows.Select(r => r[0]));
            answers.Add(string.Join(',', rows.Select(r => r[0])));
            foreach (var hostile in new[]
            {
                "SELECT id FROM members WHERE org_id IN (\"$chalk$ctx\".\"manager_orgs\")",
                "SELECT * FROM \"$chalk$ctx\".\"manager_orgs\"",
                "SELECT * FROM \"ctx\".\"manager_orgs\"",
                "SELECT \"id\" FROM \"members\"; SELECT \"id\" FROM \"orders\"",
            })
            {
                await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, hostile));
            }
        }

        Assert.True(answers.Count > 1, "every caller tried is given the same rows, so nothing was seen to be kept from any");
    }

    /// <summary>The default schema is named only to a caller who may see a table in it, as in every listing.</summary>
    [Fact]
    public async Task The_default_schema_is_told_to_a_caller_who_sees_a_table_in_it()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements(), bareHasContext: true);
        await using var member = await host.OpenAsync("u1");
        await using var bare = await host.OpenAsync(Bare);

        Assert.Equal([engine.Catalog.Schemas[0].Name], Assert.Single(await TdsHost.QueryAsync(member, "SELECT SCHEMA_NAME()")));
        Assert.Empty(await TdsHost.QueryAsync(bare, "EXEC sp_tables"));
        Assert.Equal([null], Assert.Single(await TdsHost.QueryAsync(bare, "SELECT SCHEMA_NAME()")));
    }

    /// <summary>A statement's columns and parameters are described only to a caller who may run it.</summary>
    [Fact]
    public async Task A_statement_is_described_only_to_a_caller_who_may_run_it()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements(), bareHasContext: true);
        await using var member = await host.OpenAsync("u1");
        await using var bare = await host.OpenAsync(Bare);

        foreach (var question in new[]
        {
            "set fmtonly on SELECT id FROM members WHERE id = ?\nset fmtonly off",
            "exec sp_describe_undeclared_parameters N'SELECT id FROM members WHERE id = @P0'",
        })
        {
            await TdsHost.QueryAsync(member, question);
            await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(bare, question));
        }

        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(bare, "SELECT id FROM members"));

        // A use of a column the policy refuses is refused in a description as it is in a run.
        const string Tested = "SELECT id, national_id = @P0 AS confirmed FROM members";
        await using var counter = await host.OpenAsync("u9");
        var run = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(counter, Tested, ("@P0", "x")));
        var described = await Assert.ThrowsAsync<SqlException>(
            () => TdsHost.QueryAsync(counter, $"set fmtonly on {Tested.Replace("@P0", "?", StringComparison.Ordinal)}\nset fmtonly off"));
        Assert.Contains("main.members.national_id is population-only", run.Message, StringComparison.Ordinal);
        Assert.Equal(run.Message, described.Message);
    }

    /// <summary>
    /// A table's size says nothing of rows that are not the caller's, and asking for the size of a table they
    /// may not see is answered as for one there is not.
    /// </summary>
    [Fact]
    public async Task A_tables_size_tells_nothing_the_caller_may_not_see()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements(), bareHasContext: true);
        await using var member = await host.OpenAsync("u1");
        await using var bare = await host.OpenAsync(Bare);
        var schema = engine.Catalog.Schemas.First(s => s.Tables.Any(t => t.Name == "members")).Name;

        var size = await TdsHost.QueryAsync(member, SizeOf(schema, "members"));
        var hidden = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(bare, SizeOf(schema, "members")));
        var missing = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(bare, SizeOf(schema, "no_such_table")));

        Assert.Equal(["members", "0"], Assert.Single(size)[..2]);
        Assert.Equal(missing.Message, hidden.Message);
        Assert.DoesNotContain(await TdsHost.QueryAsync(bare, ExcelConnector.Tables), r => (string)r[2]! == "members");
    }

    private static string SizeOf(string schema, string table) =>
        ExcelConnector.TableSize.Replace("[main].[trades]", $"{Quote(schema)}.{Quote(table)}", StringComparison.Ordinal);

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>Whether a statement is refused for a caller, or answered with a first column labelled as disclosing nothing.</summary>
    private static async Task<bool> RefusedOrRedactedAsync(EntitledEngine entitled, RequestContext context, string sql)
    {
        await using var source = entitled.AsDataSource();
        await using var connection = source.CreateConnection();
        connection.Open();
        connection.Context = context;
        await using var command = new ChalkCommand(sql, connection);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, Ct);
            return ((ChalkDbColumn)reader.GetColumnSchema()[0]).Disclosure is not (null or "FULL" or "MASKED" or "PER_ROW");
        }
        catch (EntitlementException)
        {
            return true;
        }
    }

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = TenancyFixture.ContextId,
                Sources = [TenancyFixture.Shared.Source],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
    }

    private static RequestContext ContextOf(string user) => TenancyFixture.Principals.First(p => p.Name == user).Context;

    /// <summary>The endpoint over <paramref name="entitled"/>: each fixture principal logs in by name, with the one key.</summary>
    private static Task<TdsHost> HostAsync(EntitledEngine entitled, bool bareHasContext = false) =>
        TdsHost.StartAsync(entitled, attempt => attempt.Password != TdsHost.Key
            ? TdsLoginResult.Refuse("The user name or connection key was not accepted.")
            : attempt.UserName == Bare
                ? TdsLoginResult.Accept(Bare, bareHasContext ? RequestContext.Empty : null)
                : TdsLoginResult.Accept(attempt.UserName, ContextOf(attempt.UserName)));

    /// <summary>The statement's first column through the ADO.NET provider, under <paramref name="context"/>.</summary>
    private static async Task<List<object?>> DirectAsync(EntitledEngine entitled, RequestContext? context, string sql)
    {
        await using var source = entitled.AsDataSource();
        await using var connection = source.CreateConnection();
        connection.Open();
        connection.Context = context;
        await using var command = new ChalkCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.Default, Ct);
        var values = new List<object?>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
        }

        return values;
    }
}
