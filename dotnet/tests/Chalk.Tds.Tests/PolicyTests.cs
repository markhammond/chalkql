using System.Data;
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
            var tables = (await TdsHost.QueryAsync(connection, ConnectorStatements.Tables)).Select(r => ((string)r[1]!, (string)r[2]!)).ToList();
            var columns = (await TdsHost.QueryAsync(connection, ConnectorStatements.Columns)).ToLookup(r => ((string)r[0]!, (string)r[1]!));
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

        var listed = (await TdsHost.QueryAsync(connection, ConnectorStatements.Columns)).Select(r => $"{r[2]}: {r[11] ?? "as a value"}");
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
            var columns = (await TdsHost.QueryAsync(connection, ConnectorStatements.Columns)).Select(r => (r[0], r[1], r[2])).ToHashSet();
            foreach (var key in await TdsHost.QueryAsync(connection, ConnectorStatements.UniqueKeys))
            {
                Assert.Contains((key[0], key[1], key[3]), columns);
                seen++;
            }
        }

        Assert.True(seen > 0, "no principal was listed a key");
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
        Assert.DoesNotContain(await TdsHost.QueryAsync(bare, ConnectorStatements.Tables), r => (string)r[2]! == "members");
    }

    private static string SizeOf(string schema, string table) =>
        ConnectorStatements.TableSize.Replace("[main].[trades]", $"{Quote(schema)}.{Quote(table)}", StringComparison.Ordinal);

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
