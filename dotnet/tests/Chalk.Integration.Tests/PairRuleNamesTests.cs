using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Incremental;
using Chalk.Ir;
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
/// A pair rule that names a source the engine doesn't have would do nothing: the keys it was to keep from
/// <c>warehouse</c> were sent there. It is refused, whether the engine's policy says it or a statement's.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class PairRuleNamesTests(SharedSidecar sidecar)
{
    private const string Sales = "SELECT p.id, s.amount FROM main.people p JOIN warehouse.sales s ON s.id = p.id";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The two sources of a rule, and the one that isn't there.</summary>
    public static TheoryData<string, string, string> Wrong => new()
    {
        { "", "warehose", "warehose" },
        { "mian", "warehouse", "mian" },
        { "", "Warehouse", "Warehouse" },
        { "sales", "warehouse", "sales" },
        { "nowhere", "nothing", "nowhere" },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task An_engine_whose_policy_names_no_source_of_its_own_is_not_made(string left, string right, string named)
    {
        var refused = await Assert.ThrowsAsync<CatalogValidationException>(() => StartAsync(new Switched { Current = Never(left, right) }));

        Assert.Equal(ChalkErrorCodes.InvalidJoinPolicy, refused.Code);
        Assert.Contains(Why(left, right, named), refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "warehouse")]
    [InlineData("main", "warehouse")]
    [InlineData("main", "")]
    public async Task A_rule_for_the_engines_own_sources_holds_their_keys_back(string left, string right)
    {
        await using var world = await StartAsync(new Switched { Current = Never(left, right) });

        var prepared = await world.Engine.PrepareAsync(Sales, new PrepareOptions(), Ct);

        Assert.DoesNotContain(PlanWalker.Rels(prepared.Plan.Root), rel => rel.LookupJoin is not null);
    }

    /// <summary>The policy is asked for again at a refresh. Nothing is planned under a wrong one, and the next may be right.</summary>
    [Fact]
    public async Task A_refresh_to_a_policy_that_names_no_source_is_refused_until_it_is_right()
    {
        var policy = new Switched { Current = new CrossSourceJoinPolicy() };
        await using var world = await StartAsync(policy);
        policy.Current = Never("", "warehose");

        var refused = await Assert.ThrowsAsync<CatalogValidationException>(() => world.Engine.RefreshAsync(Ct).AsTask());
        Assert.Contains(Why("", "warehose", "warehose"), refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<CatalogValidationException>(() => world.Engine.PrepareAsync(Sales, new PrepareOptions(), Ct).AsTask());

        policy.Current = Never("", "warehouse");
        await world.Engine.RefreshAsync(Ct);
        var held = await world.Engine.PrepareAsync(Sales, new PrepareOptions(), Ct);
        Assert.DoesNotContain(PlanWalker.Rels(held.Plan.Root), rel => rel.LookupJoin is not null);
    }

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task A_statement_whose_policy_names_no_source_is_refused(string left, string right, string named)
    {
        await using var world = await StartAsync();
        var options = new PrepareOptions { JoinPolicy = Never(left, right) };

        await RefusedEveryWay(world.Engine, options, Why(left, right, named));
    }

    /// <summary>A statement's policy is held to the rest of the engine's rules too. A limit below none was taken for none.</summary>
    [Fact]
    public async Task So_is_one_whose_limit_is_below_none()
    {
        await using var world = await StartAsync();

        await RefusedEveryWay(
            world.Engine,
            new PrepareOptions { JoinPolicy = new CrossSourceJoinPolicy { LookupMaxCalls = -1 } },
            "lookup_max_calls=-1");
    }

    [Fact]
    public async Task A_statement_that_names_its_sources_right_holds_their_keys_back()
    {
        await using var world = await StartAsync();

        var open = await world.Engine.PrepareAsync(Sales, new PrepareOptions(), Ct);
        var held = await world.Engine.PrepareAsync(Sales, new PrepareOptions { JoinPolicy = Never("main", "warehouse") }, Ct);

        Assert.Contains(PlanWalker.Rels(open.Plan.Root), rel => rel.LookupJoin is not null);
        Assert.DoesNotContain(PlanWalker.Rels(held.Plan.Root), rel => rel.LookupJoin is not null);
    }

    private static async Task RefusedEveryWay(ChalkEngine engine, PrepareOptions options, string why)
    {
        Refused(await Record.ExceptionAsync(() => engine.PrepareAsync(Sales, options, Ct).AsTask()));
        Refused(await Record.ExceptionAsync(() =>
            engine.WithEntitlements(new EntitlementsOptions()).PrepareAsync(Sales, new RequestContext(), options, Ct).AsTask()));
        Refused(await Record.ExceptionAsync(async () =>
        {
            await using var source = engine.AsDataSource(new ChalkDataSourceOptions { Prepare = options });
            await using var connection = await source.OpenConnectionAsync(Ct);
            await using var command = new ChalkCommand(Sales, connection);
            await command.ExecuteScalarAsync(Ct);
        }));
        Refused(await Record.ExceptionAsync(() => engine.MaterializeAsync(
            Sales,
            new ViewOptions<Id, Sale>
            {
                Key = ["id"],
                Map = static (in ViewRow row, out Id key, out Sale value) =>
                {
                    key = new Id { Value = row.GetInt32(0) };
                    value = new Sale { Amount = row.GetInt32(1) };
                },
                LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
                DatabaseReads = ViewDatabaseReads.WhenRefreshed,
                Prepare = options,
            },
            Ct).AsTask()));

        void Refused(Exception? thrown)
        {
            var refused = Assert.IsAssignableFrom<Exception>(thrown);
            Assert.Contains(why, refused.ToString(), StringComparison.Ordinal);
            Assert.Contains(nameof(ChalkErrorCodes.InvalidJoinPolicy), refused.ToString(), StringComparison.Ordinal);
        }
    }

    private static string Why(string left, string right, string named) =>
        $"pair rule '{left}' -> '{right}' names the source '{named}', and there is none of that id. "
        + "The sources are 'main', 'warehouse'; an empty id is any of them";

    private static CrossSourceJoinPolicy Never(string left, string right) => new()
    {
        Pairs = [new SourcePairRule { LeftSource = left, RightSource = right, Allowed = [JoinStrategy.Local] }],
    };

    private Task<World> StartAsync(Switched? policy = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return World.CreateAsync(sidecar, policy);
    }

    private sealed record Person(int Id, string Name);

    private struct Id
    {
        public int Value;
    }

    private struct Sale
    {
        public int Amount;
    }

    private sealed class Switched : ICrossSourceJoinPolicy
    {
        public required CrossSourceJoinPolicy Current { get; set; }

        public CrossSourceJoinPolicy Build(CatalogContext catalog) => Current;
    }

    private sealed class World(SqliteConnection database, ChalkEngine engine) : IAsyncDisposable
    {
        public ChalkEngine Engine => engine;

        public static async Task<World> CreateAsync(SharedSidecar sidecar, Switched? policy)
        {
            var text = $"Data Source=pair-rules-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var database = new SqliteConnection(text);
            try
            {
                await database.OpenAsync(Ct);
                await using (var create = database.CreateCommand())
                {
                    create.CommandText =
                        """
                        CREATE TABLE sales (id INTEGER NOT NULL PRIMARY KEY, amount INTEGER NOT NULL);
                        WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000)
                        INSERT INTO sales SELECT i, i * 10 FROM n;
                        """;
                    await create.ExecuteNonQueryAsync(Ct);
                }

                return new World(
                    database,
                    await ChalkEngine.CreateAsync(
                        new ChalkEngineOptions
                        {
                            Sources =
                            [
                                new PocoSourceBuilder("main")
                                    .NamingPolicy(PocoNamingPolicy.SnakeCase)
                                    .AddTable("people", [new Person(1, "ann"), new Person(2, "bob")], t => t.UniqueKey(p => p.Id))
                                    .Build(),
                                new AdoSourceBuilder("warehouse", () => new SqliteConnection(text), "warehouse")
                                    .Dialect(DialectProfiles.Sqlite)
                                    .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
                                    .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
                                    .DiscoverTables()
                                    .Build(),
                            ],
                            Planner = sidecar.CreatePlanner(),
                            JoinPolicy = policy,
                        },
                        Ct));
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await engine.DisposeAsync();
            await database.DisposeAsync();
        }
    }
}
