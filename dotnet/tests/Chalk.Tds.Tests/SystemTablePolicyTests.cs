using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;
using static Chalk.Tds.Tests.SystemTableTests;
using Disclosure = Chalk.Entitlements.Disclosure;

namespace Chalk.Tds.Tests;

/// <summary>
/// SQL Server's own tables under an access policy: they tell a caller of what is theirs, and of nothing else that there is
/// something else. Each rule is held with two callers of one policy at least.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SystemTablePolicyTests(SharedSidecar sidecar)
{
    /// <summary>A caller of the fixture whom the policy gives nothing.</summary>
    internal const string Bare = "bare";

    /// <summary>
    /// For every caller of the fixture, the tables tell what SQL Server's procedures tell: the same tables, columns, keys,
    /// relations and indexes. So what holds of a listing holds of these, and no name is in any of them that is not there.
    /// </summary>
    [Fact]
    public async Task Every_caller_is_told_what_the_procedures_tell_and_no_more()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine);
        var names = engine.Catalog.Schemas.SelectMany(s => s.Tables.SelectMany(t => t.Columns.Select(c => c.Name).Append(t.Name))).ToHashSet(StringComparer.Ordinal);
        names.ExceptWith(SystemTables.All.SelectMany(t => t.Columns.Select(c => c.Name).Append(t.Name)));
        var (hidden, relations, keys, indexes) = (0, 0, 0, 0);

        await Parallel.ForEachAsync(PolicyCorpus.Callers, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = Ct }, async (caller, _) =>
        {
            await using var connection = await host.OpenAsync(caller);
            async Task<List<string>> AskAsync(string sql) => [.. Texts(await TdsHost.QueryAsync(connection, sql)).Order(StringComparer.Ordinal)];

            var columns = await AskAsync("EXEC sp_columns_100 '%'");
            var told = columns.Select(c => c.Split('|')).Select(c => $"{c[1]}|{c[2]}|{c[3]}|{c[16]}").Order(StringComparer.Ordinal).ToList();
            Assert.Equal(told, await AskAsync(
                "SELECT OBJECT_SCHEMA_NAME(c.object_id), OBJECT_NAME(c.object_id), c.name, c.column_id FROM sys.columns c"));
            Assert.Equal(told, await AskAsync(
                "SELECT s.name, o.name, c.name, c.colid FROM sys.syscolumns c JOIN sys.sysobjects o ON o.id = c.id JOIN sys.schemas s ON s.schema_id = o.uid WHERE s.name <> 'sys'"));
            var tables = told.Select(c => c.Split('|')).Select(c => $"{c[0]}|{c[1]}").Distinct().ToList();
            Assert.Equal(tables, await AskAsync("SELECT SCHEMA_NAME(schema_id), name FROM sys.tables"));
            Assert.Equal(
                tables.Select(t => t.Split('|')[0]).Append("sys").Distinct().Order(StringComparer.Ordinal), await AskAsync("SELECT name FROM sys.schemas"));

            List<string> related = [], primary = [], indexed = [];
            foreach (var table in tables.Select(t => t.Split('|')))
            {
                related.AddRange((await AskAsync($"EXEC sp_fkeys @fktable_name = '{table[1]}', @fktable_owner = '{table[0]}'"))
                    .Select(r => r.Split('|')).Select(r => $"{r[11]}|{r[5]}|{r[6]}|{r[7]}|{r[1]}|{r[2]}|{r[3]}"));
                primary.AddRange((await AskAsync($"EXEC sp_pkeys '{table[1]}', '{table[0]}'")).Select(r => r.Split('|')).Select(r => $"{r[5]}|{r[2]}|{r[3]}|{r[4]}"));
                indexed.AddRange((await AskAsync($"EXEC sp_statistics_100 '{table[1]}', '{table[0]}'"))
                    .Select(r => r.Split('|')).Where(r => r[6] != "0").Select(r => $"{r[5]}|{r[2]}|{r[8]}|{r[7]}"));
            }

            Assert.Equal(related.Order(StringComparer.Ordinal), await AskAsync(
                "SELECT f.name, SCHEMA_NAME(f.schema_id), OBJECT_NAME(f.parent_object_id), COL_NAME(c.parent_object_id, c.parent_column_id), "
                + "OBJECT_SCHEMA_NAME(f.referenced_object_id), OBJECT_NAME(f.referenced_object_id), COL_NAME(c.referenced_object_id, c.referenced_column_id) "
                + "FROM sys.foreign_keys f JOIN sys.foreign_key_columns c ON c.constraint_object_id = f.object_id"));
            Assert.Equal(primary.Order(StringComparer.Ordinal), await AskAsync(
                "SELECT k.name, OBJECT_NAME(k.parent_object_id), COL_NAME(c.object_id, c.column_id), c.key_ordinal FROM sys.key_constraints k "
                + "JOIN sys.index_columns c ON c.object_id = k.parent_object_id AND c.index_id = k.unique_index_id WHERE k.type = 'PK'"));
            Assert.Equal(indexed.Order(StringComparer.Ordinal), await AskAsync(
                "SELECT i.name, OBJECT_NAME(i.object_id), COL_NAME(c.object_id, c.column_id), c.key_ordinal FROM sys.indexes i JOIN sys.index_columns c ON c.object_id = i.object_id AND c.index_id = i.index_id"));
            Interlocked.Add(ref relations, related.Count);
            Interlocked.Add(ref keys, primary.Count);
            Interlocked.Add(ref indexes, indexed.Count);

            // And in no column of any table is there a name that is not among those told.
            var said = (await DumpAsync(connection)).SelectMany(r => r.Split('|', ':', ' ', '.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var theirs = told.SelectMany(c => c.Split('|')).ToHashSet(StringComparer.Ordinal);
            var others = names.Where(n => !theirs.Contains(n)).ToList();
            Assert.DoesNotContain(others, said.Contains);
            Interlocked.Add(ref hidden, others.Count);
        });

        Assert.True(hidden > 0 && relations > 0 && keys > 0 && indexes > 0, $"{hidden} names were hidden, and {relations} relations, {keys} keys and {indexes} indexes told of");
    }

    /// <summary>
    /// What is asked about a table that is not the caller's, or a column, is answered as about one there is not, to the
    /// last word of a refusal; and a caller who has it is told of it.
    /// </summary>
    [Fact]
    public async Task What_is_not_the_callers_is_answered_as_what_there_is_not()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine);
        await using var member = await host.OpenAsync("u1");
        await using var bare = await host.OpenAsync(Bare);
        var schema = engine.Catalog.Schemas[0].Name;

        foreach (var question in new[]
        {
            "SELECT OBJECT_ID('{0}'), OBJECT_ID('{1}.{0}', 'U'), SCHEMA_ID('{1}'), SCHEMA_NAME()",
            "SELECT HAS_PERMS_BY_NAME('{1}.{0}', 'OBJECT', 'SELECT'), COLUMNPROPERTY(OBJECT_ID('{1}.{0}'), 'id', 'ColumnId'), COL_NAME(OBJECT_ID('{1}.{0}'), 1)",
            "SELECT * FROM sys.all_objects WHERE name LIKE '%{0}%'",
            "SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('{1}.{0}')",
            "SELECT * FROM sys.indexes WHERE name LIKE '%{0}%'",
            "SELECT * FROM sys.foreign_keys WHERE name LIKE '%{0}%' OR referenced_object_id = OBJECT_ID('{1}.{0}')",
            "SELECT * FROM fn_listextendedproperty(default, 'schema', '{1}', 'table', '{0}', 'column', default)",
            "SELECT * FROM sys.tables JOIN {0} ON 1 = 1",
            "SELECT * FROM sys.tables WHERE name IN (SELECT id FROM {1}.{0})",
            "SELECT * FROM sys.{0}",
        })
        {
            string Asked(string table) => string.Format(CultureInfo.InvariantCulture, question, table, schema);

            Assert.Equal(await AnswerAsync(bare, Asked("no_such_table")), await AnswerAsync(bare, Asked("members")));
            if (!question.Contains("JOIN {0}", StringComparison.Ordinal) && !question.Contains("FROM {1}.{0}", StringComparison.Ordinal)
                && !question.Contains("sys.{0}", StringComparison.Ordinal) && !question.Contains("fn_", StringComparison.Ordinal))
            {
                Assert.NotEqual(await AnswerAsync(member, Asked("no_such_table")), await AnswerAsync(member, Asked("members")));
            }
        }

        // What an answer says, with the name asked about left out of it.
        static async Task<string> AnswerAsync(SqlConnection connection, string sql)
        {
            try
            {
                return string.Join('\n', Texts(await TdsHost.QueryAsync(connection, sql)));
            }
            catch (SqlException e)
            {
                return $"{e.Number} {e.State} {e.Class} {e.Message.Replace("no_such_table", "?", StringComparison.Ordinal).Replace("members", "?", StringComparison.Ordinal)}";
            }
        }
    }

    /// <summary>
    /// How many rows and how large is of every caller's rows together, so under a policy each table has none and no size,
    /// for those who see every row as for those who see few.
    /// </summary>
    [Fact]
    public async Task A_table_has_no_size_under_a_policy()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine);

        foreach (var caller in PolicyCorpus.Callers)
        {
            await using var connection = await host.OpenAsync(caller);
            foreach (var (table, columns) in new[]
            {
                ("partitions", "rows"), ("dm_db_partition_stats", "row_count, used_page_count, reserved_page_count, in_row_data_page_count"),
                ("sysindexes", "[rows], rowcnt, dpages, reserved, used, rowmodctr"), ("allocation_units", "total_pages, used_pages, data_pages"),
            })
            {
                var rows = await TdsHost.QueryAsync(connection, $"SELECT DISTINCT {columns} FROM sys.{table}");
                Assert.All(rows, r => Assert.All(r, v => Assert.Equal(0L, Convert.ToInt64(v, CultureInfo.InvariantCulture))));
            }
        }
    }

    private sealed record Payment(int Id, string Desk, decimal Amount, string Card, string Holder);

    /// <summary>
    /// Nothing the policy is written with is in any table: no condition, mask, placeholder or name of who is asking, though
    /// a masked column is there and an aggregated one says what it is for. Nor is a date, another caller's name, a
    /// connection key, or a connection.
    /// </summary>
    [Fact]
    public async Task Nothing_of_the_policy_is_told()
    {
        await using var engine = await PaymentsAsync();
        await using var host = await TdsHost.StartAsync(
            engine.WithEntitlements(),
            attempt => TdsLoginResult.Accept(attempt.UserName, RequestContext.Empty.With("desk", attempt.UserName == "ann" ? "secret-desk" : "other-desk")),
            new ChalkDataSourceOptions(),
            systemTables: true);
        await using var ann = await host.OpenAsync("ann");
        await using var bob = await host.OpenAsync("bob");

        foreach (var (connection, own, other) in new[] { (ann, "ann", "bob"), (bob, "bob", "ann") })
        {
            var all = await DumpAsync(connection);
            Assert.Contains("payments", string.Join('\n', all), StringComparison.Ordinal);
            foreach (var secret in new[] { "marker", "desk = ", "secret-desk", "other-desk", "card", "masked-as", other, TdsHost.Key, "Chalk.Tds.Tests", "127.0.0.1" })
            {
                Assert.DoesNotContain(all, r => r.Contains(secret, StringComparison.OrdinalIgnoreCase));
            }

            Assert.Contains(all, r => r.Contains(own, StringComparison.Ordinal));
            Assert.Equal(["amount|Aggregates only: COUNT, SUM."], await RowsAsync(
                connection, "SELECT COL_NAME(major_id, minor_id) AS of_column, value FROM sys.extended_properties", "of_column, value"));
            Assert.Equal(["COLUMN|amount|MS_Description|Aggregates only: COUNT, SUM."], Texts(await TdsHost.QueryAsync(
                connection, "SELECT * FROM fn_listextendedproperty(N'MS_Description', 'SCHEMA', @s, 'TABLE', @t, 'COLUMN', default)", ("@s", "main"), ("@t", "payments"))));
            Assert.Empty(await TdsHost.QueryAsync(connection, "SELECT * FROM fn_listextendedproperty(default, 'schema', 'main', 'table', 'payments', 'column', 'holder')"));
        }

        foreach (var table in SystemTables.All)
        {
            foreach (var column in table.Columns.Where(c => c.Type.Name is "datetime" or "datetime2" || c.Name.EndsWith("sid", StringComparison.Ordinal)))
            {
                Assert.All(await TdsHost.QueryAsync(ann, $"SELECT [{column.Name}] FROM sys.{table.Name}"), r => Assert.Null(r[0]));
            }
        }

        // Each is refused by name, not answered with a part of it.
        foreach (var refused in new[] { "dm_exec_sessions", "dm_exec_connections", "dm_exec_requests", "sysprocesses", "security_policies", "security_predicates", "masked_columns", "sql_logins", "configurations" })
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(ann, $"SELECT * FROM sys.{refused}"));
            Assert.Contains($"sys.{refused} is not one of the sys tables this server has", error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A caller's grants change, and then go, while their connection is open: what they are told follows at the next statement.</summary>
    [Theory]
    [InlineData(PlansFor.Everyone)]
    [InlineData(PlansFor.EachContext)]
    [InlineData(PlansFor.EachSetOfEntitlements)]
    public async Task A_change_of_grants_is_seen_at_the_next_statement(PlansFor plans)
    {
        await using var engine = await EngineAsync();
        RequestContext? now = PolicyCorpus.ContextOf("u1");
        await using var host = await TdsHost.StartAsync(engine.WithEntitlements(), PolicyCorpus.Login, PolicyCorpus.Planning(plans), contextNow: () => now, systemTables: true);
        await using var connection = await host.OpenAsync("u1");
        var told = new HashSet<string>(StringComparer.Ordinal);

        foreach (var grants in new[] { "u1", "u2", "u4", "u5", "u1" })
        {
            now = PolicyCorpus.ContextOf(grants);
            var before = await DumpAsync(connection, OfTheHosts);
            await using var fresh = await host.OpenAsync("u1");
            Assert.Equal(before, await DumpAsync(fresh, OfTheHosts));
            Assert.Equal(
                (await TdsHost.QueryAsync(connection, "EXEC sp_columns_100 '%'")).Select(r => $"{r[1]}|{r[2]}|{r[3]}").Order(StringComparer.Ordinal),
                Texts(await TdsHost.QueryAsync(connection, "SELECT OBJECT_SCHEMA_NAME(object_id), OBJECT_NAME(object_id), name FROM sys.columns")).Order(StringComparer.Ordinal));
            Assert.Equal(1, host.SystemTables!.Count);
            told.Add(string.Join('\n', before));
        }

        // One plan for everyone is planned as for a caller whose grants are not known, and tells each the same.
        Assert.Equal(plans == PlansFor.Everyone, told.Count == 1);
        now = null;
        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT name FROM sys.tables"));
        await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "SELECT DB_NAME()"));
    }

    /// <summary>The policy over a table changes while two callers are connected, one with a statement prepared: each is told what it gives them now.</summary>
    [Fact]
    public async Task A_change_of_policy_is_seen_at_the_next_statement()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine);
        await using var one = await host.OpenAsync("u1");
        await using var other = await host.OpenAsync("u2");
        await using var prepared = new SqlCommand("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(@table) AND name = @name", one);
        prepared.Parameters.Add("@table", System.Data.SqlDbType.NVarChar, 128).Value = "members";
        prepared.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = "last_name";
        await prepared.PrepareAsync(Ct);
        var members = RefreshTarget.Table(engine.Catalog.Schemas[0].Name, "members");
        var before = engine.Catalog.Schemas[0].FindTable("members")!.Entitlement!;
        var told = (await DumpAsync(one, OfTheHosts), await DumpAsync(other, OfTheHosts));
        Assert.Equal(1L, Convert.ToInt64(await prepared.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));

        var hidden = engine.Catalog.Schemas[0].FindTable("members")!.Columns.ToList().FindIndex(c => c.Name == "last_name");
        await engine.RefreshAsync(r => r.Entitle(members, new() { Columns = [new ColumnEntitlementDescriptor { Column = hidden, Otherwise = Disclosure.None }] }), Ct);

        Assert.Equal(0L, Convert.ToInt64(await prepared.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
        foreach (var connection in new[] { one, other })
        {
            Assert.DoesNotContain(await DumpAsync(connection, OfTheHosts), r => r.Contains("last_name", StringComparison.Ordinal));
            Assert.NotEmpty(await TdsHost.QueryAsync(connection, "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID('members')"));
        }

        await engine.RefreshAsync(r => r.Entitle(members, before), Ct);
        Assert.Equal(told.Item1, await DumpAsync(one, OfTheHosts));
        Assert.Equal(told.Item2, await DumpAsync(other, OfTheHosts));
        Assert.Equal(1L, Convert.ToInt64(await prepared.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Callers with other rights have an engine of their own, and those with the same share one. Asking at the same time,
    /// each is told of their own tables, and called by their own name, which no plan they share has in it.
    /// </summary>
    [Fact]
    public async Task Callers_who_ask_at_once_are_each_told_of_their_own()
    {
        await using var engine = await EngineAsync();
        await using var host = await TdsHost.StartAsync(
            engine.WithEntitlements(), PolicyCorpus.Login, PolicyCorpus.Planning(PlansFor.EachSetOfEntitlements), systemTables: true);
        var callers = new[] { "u1", "u2", "u5" }.SelectMany(c => new[] { c, PolicyCorpus.Colleagues[PolicyCorpus.Callers.ToList().IndexOf(c)] }).ToList();
        var connections = new List<SqlConnection>();
        try
        {
            foreach (var caller in callers)
            {
                connections.Add(await host.OpenAsync(caller));
            }

            var told = await Task.WhenAll(callers.Zip(connections).Select(async c =>
            {
                var first = (await DumpAsync(c.Second, OfTheHosts)).Where(r => !r.Contains(c.First, StringComparison.Ordinal)).ToList();
                for (var i = 0; i < 25; i++)
                {
                    var asked = await TdsHost.QueryAsync(
                        c.Second, "SELECT ORIGINAL_LOGIN(), p.name, (SELECT COUNT(*) FROM sys.columns) FROM sys.server_principals p WHERE p.name = ORIGINAL_LOGIN()");
                    Assert.Equal([c.First, c.First], Assert.Single(asked)[..2]);
                    Assert.Equal(first.Count(r => r.StartsWith("columns: ", StringComparison.Ordinal)), Convert.ToInt32(asked[0][2], CultureInfo.InvariantCulture));
                }

                Assert.Equal(first, (await DumpAsync(c.Second, OfTheHosts)).Where(r => !r.Contains(c.First, StringComparison.Ordinal)));
                return first;
            }));

            for (var i = 0; i < callers.Count; i += 2)
            {
                Assert.Equal(told[i], told[i + 1]);
            }

            Assert.Equal(3, told.Select(t => string.Join('\n', t)).Distinct().Count());
            Assert.Equal(3, host.SystemTables!.Count);
            Assert.DoesNotContain(host.Requests.Where(r => r.Kind == "system"), r => callers.Any(c => r.Text.Contains(c, StringComparison.Ordinal)));
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Two tables' names make one number, and one caller may see only the second. Its number for them is the one its name
    /// makes, as if the first were not there; whoever sees both has two.
    /// </summary>
    [Fact]
    public async Task A_number_does_not_tell_of_a_table_that_is_not_the_callers()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (first, second) = SameNumber("main");
        (first, second) = string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
        var source = new PocoSourceBuilder("desk")
            .AddTable(first, [new Venue("XLON", "GB")], t => t.UniqueKey(x => x.Code).Entitlement(new TableEntitlementDescriptor
            {
                Columns =
                [
                    new ColumnEntitlementDescriptor { Column = 0, Rules = [new DisclosureRule { When = "@ctx.all", Then = Disclosure.Full }], Otherwise = Disclosure.None },
                    new ColumnEntitlementDescriptor { Column = 1, Rules = [new DisclosureRule { When = "@ctx.all", Then = Disclosure.Full }], Otherwise = Disclosure.None },
                ],
            }))
            .AddTable(second, [new Venue("XLON", "GB")], t => t.UniqueKey(x => x.Code).Entitlement(new TableEntitlementDescriptor { RowPredicate = "TRUE" }))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var host = await TdsHost.StartAsync(
            engine.WithEntitlements(),
            attempt => TdsLoginResult.Accept(attempt.UserName, RequestContext.Empty.With("all", attempt.UserName == "both")),
            new ChalkDataSourceOptions(),
            systemTables: true);
        await using var both = await host.OpenAsync("both");
        await using var few = await host.OpenAsync("few");
        var number = SystemRows.Numbers.ObjectId("main", second, null, 0);

        Assert.Equal([$"{second}|{number}"], await RowsAsync(few, "SELECT name, object_id FROM sys.tables", "name, object_id"));
        Assert.Equal([$"{number}|NULL"], Texts(await TdsHost.QueryAsync(few, $"SELECT OBJECT_ID('{second}'), OBJECT_ID('{first}')")));
        var numbers = (await TdsHost.QueryAsync(both, "SELECT object_id FROM sys.tables ORDER BY name")).Select(r => (int)r[0]!).ToList();
        Assert.Equal(2, numbers.Distinct().Count());
        Assert.Equal(number, numbers[0]);
    }

    // ------------------------------------------------------------------ helpers

    private Task<ChalkEngine> EngineAsync() => EngineAsync(sidecar);

    internal static async Task<ChalkEngine> EngineAsync(SharedSidecar sidecar)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { ContextId = TenancyFixture.ContextId, Sources = [TenancyFixture.Shared.Source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    /// <summary>The endpoint over the fixture's policy, where each of its callers logs in by name, and one more whom it gives nothing.</summary>
    internal static Task<TdsHost> HostAsync(ChalkEngine engine) => TdsHost.StartAsync(
        engine.WithEntitlements(),
        attempt => attempt.UserName == Bare ? TdsLoginResult.Accept(Bare, RequestContext.Empty) : PolicyCorpus.Login(attempt),
        new ChalkDataSourceOptions(),
        systemTables: true);

    private async Task<ChalkEngine> PaymentsAsync()
    {
        const string Theirs = "desk = @ctx.desk OR desk = 'marker-of-a-tenant'";
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources =
                [
                    new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable(
                        "payments",
                        [new Payment(1, "secret-desk", 10m, "4111", "Ann Marker"), new Payment(2, "other-desk", 32m, "4222", "Bob Marker")],
                        t => t.UniqueKey(x => x.Id).Entitlement(new TableEntitlementDescriptor
                        {
                            RowPredicate = Theirs,
                            Columns =
                            [
                                new ColumnEntitlementDescriptor
                                {
                                    Column = 2,
                                    AggregateOnlyFunctions = ["COUNT", "SUM", "SUM0"],
                                    MinGroupSize = 1,
                                    Rules = [new DisclosureRule { When = Theirs, Then = Disclosure.AggregateOnly }],
                                },
                                new ColumnEntitlementDescriptor { Column = 3, Otherwise = Disclosure.None },
                                new ColumnEntitlementDescriptor
                                {
                                    Column = 4,
                                    Mask = "'masked-as-' || SUBSTRING(holder FROM 1 FOR 1)",
                                    Rules = [new DisclosureRule { When = Theirs, Then = Disclosure.Masked }],
                                },
                            ],
                        })).Build(),
                ],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
    }
}
