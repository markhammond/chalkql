using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Sql;
using Arrow.Flight.Protocol.Sql;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.TestKit;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.FlightSql.Tests.Calls;
using Field = Apache.Arrow.Field;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// The endpoint over an engine with an access policy (design 92 §4.2, §8 step 2): the host's delegate gives
/// each caller its request context, statements run under it, and the catalog a caller browses is the
/// catalog a statement of theirs could read: every listed table and column prepares for that caller, and
/// every one left out is refused or discloses nothing.
/// </summary>
/// <remarks>Over the tenancy fixture and every principal it names, as the policy battery runs them.</remarks>
[Collection(SidecarCollection.Name)]
public sealed class PolicyTests(SharedSidecar sidecar)
{
    /// <summary>
    /// The property the listing is held to: for every principal, every listed table and column prepares —
    /// a column the principal may only aggregate under an aggregate it allows, and refused as a value — and
    /// every column left out is refused as a value or comes back disclosing nothing.
    /// </summary>
    [Fact]
    public async Task The_listing_agrees_with_what_statements_do_for_every_principal()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());
        var catalog = engine.Catalog;
        var checkedColumns = 0;

        foreach (var (name, _) in TenancyFixture.Principals)
        {
            var listed = await ListAsync(host, name);
            foreach (var schema in catalog.Schemas)
            {
                foreach (var table in schema.Tables)
                {
                    listed.TryGetValue((schema.Name, table.Name), out var columns);
                    foreach (var column in table.Columns)
                    {
                        var field = columns?.FieldsList.FirstOrDefault(f => f.Name == column.Name);
                        var value = $"SELECT {Quote(column.Name)} FROM {Quote(schema.Name)}.{Quote(table.Name)}";
                        if (field is null)
                        {
                            Assert.True(
                                await RefusedOrDisclosesNothingAsync(host, name, value),
                                $"{name}: {schema.Name}.{table.Name}.{column.Name} is not listed, and selecting it neither is refused nor discloses nothing");
                        }
                        else if (field.Metadata.TryGetValue("chalk.aggregates", out var aggregates))
                        {
                            var aggregate = aggregates.Split(',')[0];
                            await host.Sql(name).ExecuteAsync(
                                $"SELECT {aggregate}({Quote(column.Name)}) FROM {Quote(schema.Name)}.{Quote(table.Name)}", cancellationToken: Ct);
                            var refused = await FailsAsync(() => host.Sql(name).ExecuteAsync(value, cancellationToken: Ct));
                            Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
                        }
                        else
                        {
                            var info = await host.Sql(name).ExecuteAsync(value, cancellationToken: Ct);
                            Assert.NotEqual("REDACTED", Disclosure(info.Schema.GetFieldByIndex(0)));
                        }

                        checkedColumns++;
                    }
                }
            }
        }

        Assert.True(checkedColumns > 100, $"only {checkedColumns} columns were checked");
    }

    /// <summary>A column the principal may only aggregate is listed, saying which aggregates it allows.</summary>
    [Fact]
    public async Task A_column_that_may_only_be_aggregated_is_listed_with_its_aggregates()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        var aggregateOnly = new List<string>();
        foreach (var (name, _) in TenancyFixture.Principals)
        {
            foreach (var ((schema, table), columns) in await ListAsync(host, name))
            {
                foreach (var field in columns.FieldsList.Where(f => f.Metadata.ContainsKey("chalk.aggregates")))
                {
                    Assert.Equal("AGGREGATE", Disclosure(field));
                    aggregateOnly.Add($"{name}:{table}.{field.Name}");
                }
            }
        }

        Assert.NotEmpty(aggregateOnly);
    }

    /// <summary>
    /// A table no statement can be prepared for is not listed: here, for a caller whose context binds none
    /// of the names the policy reads, every table of the fixture, since each carries a policy.
    /// </summary>
    [Fact]
    public async Task A_table_whose_statements_are_refused_is_not_listed()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        var listedForU1 = await ListAsync(host, "u1");
        var listedForBare = await ListAsync(host, Bare);

        Assert.True(listedForBare.Count < listedForU1.Count, $"{listedForBare.Count} tables listed for a bare context, {listedForU1.Count} for u1");
        foreach (var (schema, table) in listedForU1.Keys.Except(listedForBare.Keys))
        {
            var column = engine.Catalog.Schemas.Single(s => s.Name == schema).Tables.Single(t => t.Name == table).Columns[0];
            var refused = await FailsAsync(() => host.Sql(Bare).ExecuteAsync(
                $"SELECT {Quote(column.Name)} FROM {Quote(schema)}.{Quote(table)}", cancellationToken: Ct));
            Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        }
    }

    [Fact]
    public async Task Schemas_are_those_holding_a_listed_table()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        foreach (var name in TenancyFixture.Principals.Select(p => p.Name).Append(Bare))
        {
            var (_, batches) = await ReadAsync(host.Flight(name), await host.Sql(name).GetDbSchemasAsync(cancellationToken: Ct));
            var schemas = Column(batches, "db_schema_name").Cast<string>().ToList();
            Assert.Equal((await ListAsync(host, name)).Keys.Select(k => k.Schema).Distinct().Order(StringComparer.Ordinal), schemas);
        }
    }

    /// <summary>
    /// A table's answer is remembered per context: a second listing for the same context prepares nothing,
    /// and one for another context prepares again.
    /// </summary>
    [Fact]
    public async Task A_second_listing_is_answered_from_memory()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());
        var listing = Assert.IsType<EntitledCatalogListing>(host.Services.GetRequiredService<CatalogListing>());

        var first = await ListAsync(host, "u1");
        var probes = listing.Probes;
        var second = await ListAsync(host, "u1");
        Assert.Equal(probes, listing.Probes);
        Assert.Equal(first.Keys, second.Keys);

        await ListAsync(host, "u2");
        Assert.True(listing.Probes > probes);
    }

    /// <summary>A table's key is answered only where every column of it is listed as a value: a key names its columns.</summary>
    [Fact]
    public async Task A_primary_key_names_only_columns_listed_as_values()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());
        var keysSeen = 0;

        foreach (var (name, _) in TenancyFixture.Principals)
        {
            foreach (var ((schema, table), columns) in await ListAsync(host, name))
            {
                var (_, batches) = await ReadAsync(host.Flight(name), await host.Sql(name).GetPrimaryKeysAsync(new TableRef(schema, table), cancellationToken: Ct));
                var key = Column(batches, "column_name").Cast<string>().ToList();
                var declared = engine.Catalog.Schemas.Single(s => s.Name == schema).Tables.Single(t => t.Name == table);
                var declaredKey = declared.UniqueKeys.Count == 0 ? [] : declared.UniqueKeys[0].Columns.Select(i => declared.Columns[i].Name).ToList();
                var asValues = declaredKey.All(k => columns.FieldsList.Any(f => f.Name == k && !f.Metadata.ContainsKey("chalk.aggregates")));
                Assert.Equal(asValues ? declaredKey : [], key);
                keysSeen += key.Count;
            }
        }

        Assert.True(keysSeen > 0);
    }

    [Fact]
    public async Task Each_principal_reads_only_its_own_rows()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        foreach (var (name, context) in new[] { ("u1", TenancyFixture.U1), ("u2", TenancyFixture.U2), ("u5", TenancyFixture.U5) })
        {
            var (_, through) = await QueryAsync(host, "SELECT id FROM members ORDER BY id", name);
            var direct = new List<object?>();
            var entitled = await engine.WithEntitlements().PrepareAsync("SELECT id FROM members ORDER BY id", context, ct: Ct);
            await using var execution = await engine.ExecuteAsync(entitled, ct: Ct);
            await foreach (var batch in execution.Batches)
            {
                direct.AddRange(Column([batch], "id"));
            }

            Assert.Equal(direct, Column(through, "id"));
        }
    }

    [Fact]
    public async Task A_caller_the_host_gives_no_context_is_refused()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        var refused = await FailsAsync(() => host.Sql("nobody").ExecuteAsync("SELECT id FROM members", cancellationToken: Ct));

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Contains("no request context", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_delegate_that_throws_is_Internal_and_logged()
    {
        await using var engine = await EngineAsync();
        await using var host = await EndpointHost.StartAsync(engine.WithEntitlements(), new ChalkFlightSqlOptions
        {
            ContextFor = (_, _) => throw new InvalidOperationException("the directory is down"),
        });

        var refused = await FailsAsync(() => host.Sql("u1").ExecuteAsync("SELECT id FROM members", cancellationToken: Ct));

        Assert.Equal(StatusCode.Internal, refused.StatusCode);
        Assert.DoesNotContain("directory", refused.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("the directory is down", host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>A prepared statement's parameters are typed through the policy, under the caller's context.</summary>
    [Fact]
    public async Task A_prepared_statement_runs_under_the_policy()
    {
        await using var engine = await EngineAsync();
        await using var host = await HostAsync(engine.WithEntitlements());

        var prepared = await host.Sql("u2").PrepareAsync("SELECT id FROM members WHERE id > ? ORDER BY id", cancellationToken: Ct);
        prepared.SetParameters(PreparedStatementTests.Row(("p1", 0)));
        var (_, rows) = await ReadAsync(host.Flight("u2"), await prepared.ExecuteAsync(cancellationToken: Ct));
        var (_, direct) = await QueryAsync(host, "SELECT id FROM members WHERE id > 0 ORDER BY id", "u2");

        Assert.Equal(Column(direct, "id"), Column(rows, "id"));
    }

    // ------------------------------------------------------------------

    /// <summary>A caller the host gives an empty context: it binds none of the names the policy reads.</summary>
    private const string Bare = "bare";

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

    /// <summary>The endpoint over <paramref name="entitled"/>, giving each fixture principal its own context.</summary>
    private static Task<EndpointHost> HostAsync(EntitledEngine entitled) =>
        EndpointHost.StartAsync(entitled, new ChalkFlightSqlOptions
        {
            ContextFor = (caller, _) => ValueTask.FromResult<RequestContext?>(
                caller.Subject == Bare ? RequestContext.Empty : TenancyFixture.Principals.FirstOrDefault(p => p.Name == caller.Subject).Context),
        });

    /// <summary>The tables listed for <paramref name="subject"/>, each with its wire schema.</summary>
    private static async Task<Dictionary<(string Schema, string Table), Schema>> ListAsync(EndpointHost host, string subject)
    {
        var command = new CommandGetTables { IncludeSchema = true };
        var info = await host.Flight(subject).GetInfo(FlightDescriptor.CreateCommandDescriptor(Any.Pack(command).ToByteArray())).ResponseAsync;
        var (_, batches) = await ReadAsync(host.Flight(subject), info);
        var listed = new Dictionary<(string, string), Schema>();
        foreach (var batch in batches)
        {
            for (var i = 0; i < batch.Length; i++)
            {
                listed[(((StringArray)batch.Column(1)).GetString(i), ((StringArray)batch.Column(2)).GetString(i))] =
                    SchemaExtensions.DeserializeSchema(((BinaryArray)batch.Column(4)).GetBytes(i).ToArray());
            }
        }

        return listed;
    }

    private static async Task<bool> RefusedOrDisclosesNothingAsync(EndpointHost host, string subject, string sql)
    {
        try
        {
            var info = await host.Sql(subject).ExecuteAsync(sql, cancellationToken: Ct);
            return Disclosure(info.Schema.GetFieldByIndex(0)) == "REDACTED";
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException)
        {
            var rpc = e as RpcException ?? (RpcException)e.InnerException!;
            return rpc.StatusCode is StatusCode.PermissionDenied or StatusCode.InvalidArgument;
        }
    }

    private static string? Disclosure(Field field) =>
        field.Metadata is { } metadata && metadata.TryGetValue("chalk.disclosure", out var label) ? label : null;

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
