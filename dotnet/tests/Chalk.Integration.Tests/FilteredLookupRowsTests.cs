using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using CatalogContext = Chalk.Catalog.CatalogContext;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using SourcePairRule = Chalk.Catalog.SourcePairRule;

namespace Chalk.Integration.Tests;

/// <summary>
/// A join that looks one side up by the other's keys gives the rows the other side's filter keeps, and
/// no other. The filter is ChalkQL's own here, over rows held in process, so the rows it leaves out
/// are still in the batch the join reads. Each statement is asked with every way of joining and
/// answers as the plain join does; with the filter a policy, no row of another company comes out.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class FilteredLookupRowsTests(SharedSidecar sidecar)
{
    private sealed record Order(int Id, string Company, int Amount, string Note);

    /// <summary>
    /// Two orders in three are acme's, and the first is not: 28 of 42. A filter that keeps few of a
    /// batch's rows copies them out, so only one that keeps most leaves the others in place.
    /// </summary>
    private static readonly Order[] Orders =
    [
        .. Enumerable.Range(1, 42).Select(i => new Order(
            i, i % 3 == 1 ? "rival" : "acme", i % 4 == 0 ? 1 : 100, i % 3 == 1 ? $"rival {i}" : $"acme {i}")),
    ];

    /// <summary>Orders 5 to 30 have a delivery, and order 5 has two.</summary>
    private const string Deliveries = """
        CREATE TABLE deliveries(id INTEGER NOT NULL PRIMARY KEY, order_id INTEGER NOT NULL, city VARCHAR(20));
        WITH RECURSIVE n(i) AS (SELECT 5 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
        INSERT INTO deliveries SELECT i, i, 'city ' || i FROM n;
        INSERT INTO deliveries VALUES (99, 5, 'city 5 again');
        CREATE TABLE invoices(order_id INTEGER NOT NULL PRIMARY KEY, total INTEGER NOT NULL);
        INSERT INTO invoices SELECT id, id * 10 FROM deliveries WHERE id < 99;
        """;

    private static readonly string[] Joins =
    [
        "SELECT o.id, o.note, d.city FROM own.orders o JOIN db.deliveries d ON d.order_id = o.id",
        "SELECT o.id, o.note, d.city FROM own.orders o LEFT JOIN db.deliveries d ON d.order_id = o.id",
        "SELECT o.id, o.note FROM own.orders o WHERE EXISTS (SELECT 1 FROM db.deliveries d WHERE d.order_id = o.id)",
        "SELECT o.id, o.note FROM own.orders o WHERE NOT EXISTS (SELECT 1 FROM db.deliveries d WHERE d.order_id = o.id)",
        "SELECT o.id, o.note, i.total FROM own.orders o JOIN db.invoices i ON i.order_id = o.id",
        "SELECT o.id, o.note FROM own.orders o WHERE EXISTS (SELECT 1 FROM db.invoices i WHERE i.order_id = o.id)",
        "SELECT o.company, COUNT(*), MIN(d.city) FROM own.orders o JOIN db.deliveries d ON d.order_id = o.id GROUP BY o.company",
    ];

    public static TheoryData<JoinStrategy, int> Ways()
    {
        var ways = new TheoryData<JoinStrategy, int>();
        foreach (var way in new[] { JoinStrategy.Unspecified, JoinStrategy.Lookup, JoinStrategy.Broadcast, JoinStrategy.Adaptive })
        {
            for (var join = 0; join < Joins.Length; join++)
            {
                ways.Add(way, join);
            }
        }

        return ways;
    }

    /// <summary>The filter is the statement's.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_look_up_gives_the_rows_the_statements_filter_keeps(JoinStrategy way, int join)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var database = await DatabaseAsync();

        foreach (var filter in new[] { "o.company = 'acme'", "o.amount > 10", "o.company = 'acme' AND o.amount > 10" })
        {
            var sql = Filtered(Joins[join], filter);
            var expected = await RowsAsync(database, JoinStrategy.Local, policy: null, sql, looksUp: false);
            Assert.NotEmpty(expected);
            Assert.Equal(expected, await RowsAsync(database, way, policy: null, sql, LooksUp(way, join)));
        }
    }

    /// <summary>The filter is a policy's: no row of another company comes out, whichever way it joins.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_look_up_gives_no_row_a_policy_keeps_back(JoinStrategy way, int join)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var database = await DatabaseAsync();
        var policy = new TableEntitlementDescriptor { RowPredicate = "company = @ctx.company" };

        var rows = await RowsAsync(database, way, policy, Joins[join], LooksUp(way, join));

        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.DoesNotContain("rival", row, StringComparison.Ordinal));
        Assert.Equal(
            await RowsAsync(database, JoinStrategy.Local, null, Filtered(Joins[join], "o.company = 'acme'"), looksUp: false),
            rows);
    }

    /// <summary>
    /// Which of these are answered by a look-up, so the answers above are of look-ups: every join a host
    /// asks for one of, but where the other side may match a row twice and is only asked whether it does.
    /// Left to cost, or to what the first rows show, the existence test over a unique key is one too.
    /// </summary>
    private static bool LooksUp(JoinStrategy way, int join) =>
        Joins[join].Contains("EXISTS (SELECT 1 FROM db.invoices", StringComparison.Ordinal)
        || (way is JoinStrategy.Lookup or JoinStrategy.Broadcast && !Joins[join].Contains("EXISTS", StringComparison.Ordinal));

    private static string Filtered(string sql, string filter)
    {
        if (sql.Contains(" WHERE ", StringComparison.Ordinal))
        {
            return $"{sql} AND {filter}";
        }

        var group = sql.IndexOf(" GROUP BY ", StringComparison.Ordinal);
        return group < 0 ? $"{sql} WHERE {filter}" : sql.Insert(group, $" WHERE {filter}");
    }

    private static async Task<SqliteConnection> DatabaseAsync()
    {
        var database = new SqliteConnection($"Data Source=filtered-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await database.OpenAsync(TestContext.Current.CancellationToken);
        await using var create = database.CreateCommand();
        create.CommandText = Deliveries;
        await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return database;
    }

    private async Task<string[]> RowsAsync(
        SqliteConnection database, JoinStrategy way, TableEntitlementDescriptor? policy, string sql, bool looksUp)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "filtered-look-ups",
                Sources =
                [
                    new AdoSourceBuilder("db", () => new SqliteConnection(database.ConnectionString), "db")
                        .Dialect(DialectProfiles.Sqlite)
                        .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite, maxInList: 50))
                        .DiscoverTables()
                        .Build(),
                    new PocoSourceBuilder("own", "own")
                        .NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("orders", Orders, t =>
                        {
                            if (policy is not null)
                            {
                                t.Entitlement(policy);
                            }
                        })
                        .Build(),
                ],
                Planner = sidecar.CreatePlanner(),

                // Several batches, each with rows the filter leaves out.
                Execution = new ExecutionOptions { BatchSize = 8 },
                JoinPolicy = way == JoinStrategy.Unspecified ? null : new Preferring(way),
            },
            ct);

        var query = policy is null
            ? await engine.PrepareAsync(sql, ct: ct)
            : (await engine.WithEntitlements().PrepareAsync(
                sql, new RequestContext { Scalars = new Dictionary<string, object?> { ["company"] = "acme" } }, ct: ct)).Query;
        if (looksUp)
        {
            Assert.True(
                PlanWalker.Has(query.Plan, Rel.KindOneofCase.LookupJoin) || PlanWalker.Has(query.Plan, Rel.KindOneofCase.AdaptiveJoin),
                $"{way} does not look up: {sql}");
        }

        var rows = new List<string>();
        await using var run = await engine.ExecuteAsync(query, ct: ct);
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch).Select(row => string.Join('|', row.Select(value => value ?? "NULL"))));
            }
        }

        return [.. rows.Order(StringComparer.Ordinal)];
    }

    private sealed class Preferring(JoinStrategy way) : ICrossSourceJoinPolicy
    {
        public CrossSourceJoinPolicy Build(CatalogContext catalog) => new() { Pairs = [new SourcePairRule { Preferred = way }] };
    }
}
