using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Entitlements.Tenancy;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Integration.Tests;

/// <summary>
/// A tenancy policy for each catalog, and one caller bound to each: the two name their tenancies and
/// roles alike, and a grant in one is nothing to the other.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogTenancyTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Account(int Id, int OrgId, string Name);

    private static readonly Account[] Accounts = [new(1, 1, "Ada"), new(2, 1, "Bob"), new(3, 2, "Cyd"), new(4, 2, "Dee")];

    /// <summary>One catalog as its owner writes it: a source, and a policy compiled over that source alone.</summary>
    private sealed class Region
    {
        private readonly TenancyEntitlements _entitlements;
        private readonly Kind _org;
        private readonly Role _manager;
        private readonly Role _agent;

        public Region(string name)
        {
            Name = name;
            var catalog = new CatalogContext { ContextId = name, Schemas = [Source(null).DescribeSchema()] };
            var policy = TenancyPolicy.Declare(catalog);
            _org = policy.Tenancy("org");
            _manager = policy.Role("manager");
            _agent = policy.Role("agent");
            var accounts = policy.Source(name).Table("accounts");
            var pii = policy.Realm("pii");
            accounts.Tenancy(t => t.Direct(_org, accounts.Column("org_id")))
                .Realm(pii, accounts.Column("name"))
                .Access(new AccessRule { Roles = [_manager], Realm = pii, Grants = Verdict.Full })
                .Access(new AccessRule { Roles = [_agent], Realm = pii, Grants = Verdict.Mask, Mask = Sql.Of("lambda v: SUBSTRING(v, 1, 1)") });
            _entitlements = policy.Compile(catalog);
        }

        public string Name { get; }

        public ChalkCatalog Catalog => new(Name, [Source(_entitlements.For(Name, "accounts"))]);

        public RequestContext Bind(int managerOf, int agentOf) => _entitlements.Bind(new TenancyPrincipal
        {
            User = 42,
            Grants = [Grant.ForTenancy(_org, managerOf, _manager), Grant.ForTenancy(_org, agentOf, _agent)],
        });

        private PocoSource Source(TableEntitlementDescriptor? policy) =>
            new PocoSourceBuilder(Name, Name).NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("accounts", Accounts, t =>
                {
                    t.UniqueKey(a => a.Id);
                    if (policy is not null)
                    {
                        t.Entitlement(policy);
                    }
                })
                .Build();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_catalog_has_a_tenancy_policy_of_its_own_and_one_caller_is_bound_to_both(bool atRun)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (eu, us) = (new Region("eu"), new Region("us"));
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "catalog-tenancy", Catalogs = [Named(eu, "europe"), Named(us, "america")], Planner = sidecar.CreatePlanner(),
            },
            Ct);

        // Manager of org 1 in Europe and of org 2 in America, and an agent in the other of each.
        var caller = RequestContext.ForCatalogs(new Dictionary<string, RequestContext>
        {
            ["europe"] = eu.Bind(managerOf: 1, agentOf: 2),
            ["america"] = us.Bind(managerOf: 2, agentOf: 1),
        });
        var prepared = await engine.WithEntitlements().PrepareAsync(
            "SELECT e.id, e.name, a.name FROM eu.accounts e JOIN us.accounts a ON a.id = e.id", atRun ? caller.Shape() : caller, ct: Ct);
        await using var run = atRun ? await engine.ExecuteAsync(prepared, caller, ct: Ct) : await engine.ExecuteAsync(prepared.Query, ct: Ct);

        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(BatchReader.ToRows(batch).Select(r => string.Join('|', r)));
            }
        }

        Assert.Equal(["1|Ada|A", "2|Bob|B", "3|C|Cyd", "4|D|Dee"], rows.Order());

        static ChalkCatalog Named(Region region, string name) => new(name, region.Catalog.Sources);
    }
}
