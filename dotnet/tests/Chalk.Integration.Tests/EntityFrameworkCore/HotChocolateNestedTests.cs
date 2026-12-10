using System.Text.Json;
using Chalk.Client;
using Chalk.Data;
using Chalk.Integration.Tests.Data;
using Chalk.Sources.Poco;
using GreenDonut.Data;
using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Integration.Tests.EntityFrameworkCore;

/// <summary>A fill of a trade, in process beside the trades.</summary>
public sealed record FillOf(int Id, int TradeId, long Qty);

/// <summary>A trade with its fills, as HotChocolate projects and filters through the navigation.</summary>
public sealed class TradeWithFills
{
    public int Id { get; set; }

    public string Symbol { get; set; } = string.Empty;

    public List<FillRow> Fills { get; set; } = [];
}

/// <summary>A fill, as an entity.</summary>
public sealed class FillRow
{
    public int Id { get; set; }

    public int TradeId { get; set; }

    public long Qty { get; set; }
}

/// <summary>Trades and their fills, one to many.</summary>
public sealed class FillsContext(DbContextOptions<FillsContext> options) : DbContext(options)
{
    public DbSet<TradeWithFills> Trades => Set<TradeWithFills>();

    public DbSet<FillRow> Fills => Set<FillRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TradeWithFills>(t =>
        {
            t.ToTable("trades");
            t.HasKey(x => x.Id);
            t.HasMany(x => x.Fills).WithOne().HasForeignKey(f => f.TradeId);
        });
        modelBuilder.Entity<FillRow>(f =>
        {
            f.ToTable("fills");
            f.HasKey(x => x.Id);
        });
    }
}

/// <summary>
/// The query API of <see cref="HotChocolateTests"/>, through a navigation (design 83 §12.1, §12.6, D382):
/// filters through a one-to-many navigation, a projected nested list, and paged nested lists in one batch,
/// which ChalkQL answers with a window per parent. Offset paging is <c>Skip</c> and <c>Take</c>, which
/// <see cref="EfCoreQueryTests"/> reads. Expected answers come from LINQ to objects (D163).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class HotChocolateNestedTests(SharedSidecar sidecar)
{
    private static readonly IReadOnlyList<Trade> Trades = AdoNetDesk.Trades(12);

    private static readonly FillOf[] Fills =
        [.. Trades.SelectMany(t => Enumerable.Range(1, t.Id % 4).Select(n => new FillOf((t.Id * 10) + n, t.Id, n * 25L)))];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><c>some</c> and <c>none</c> over a list, as EXISTS, read what LINQ to objects reads.</summary>
    [Fact]
    public async Task Filters_over_a_list_read_as_linq_to_objects()
    {
        await using var engine = await EngineAsync();
        var executor = await ExecutorAsync(engine);

        var some = await QueryAsync(executor, "{ trades(first: 50, where: { fills: { some: { qty: { gte: 75 } } } }, order: [{ id: ASC }]) { nodes { id } } }");
        Assert.Equal(Trades.Where(t => Fills.Any(f => f.TradeId == t.Id && f.Qty >= 75)).Select(t => t.Id), Ids(some));

        var none = await QueryAsync(executor, "{ trades(first: 50, where: { fills: { none: { qty: { gt: 0 } } } }, order: [{ id: ASC }]) { nodes { id } } }");
        Assert.Equal(Trades.Where(t => !Fills.Any(f => f.TradeId == t.Id && f.Qty > 0)).Select(t => t.Id), Ids(none));
    }

    /// <summary>A projected nested list carries each trade's fills, on a keyset page.</summary>
    [Fact]
    public async Task A_nested_list_is_projected_with_its_page()
    {
        await using var engine = await EngineAsync();
        var executor = await ExecutorAsync(engine);

        var data = await QueryAsync(executor, "{ trades(first: 4, order: [{ id: DESC }]) { nodes { id fills { id qty } } } }");
        var read = data.GetProperty("nodes").EnumerateArray()
            .Select(n => (n.GetProperty("id").GetInt32(), n.GetProperty("fills").EnumerateArray().Select(f => f.GetProperty("id").GetInt32()).Order().ToArray()))
            .ToList();
        var expected = Trades.OrderByDescending(t => t.Id).Take(4)
            .Select(t => (t.Id, Fills.Where(f => f.TradeId == t.Id).Select(f => f.Id).Order().ToArray()))
            .ToList();
        Assert.Equal(expected.Select(e => e.Id), read.Select(r => r.Item1));
        Assert.Equal(expected.Select(e => e.Item2), read.Select(r => r.Item2));
    }

    /// <summary>
    /// Paged nested lists in one batch (D382, decision ab): GreenDonut asks for each parent's first page in one
    /// statement, a window per parent, and ChalkQL answers it as LINQ to objects would.
    /// </summary>
    [Fact]
    public async Task Paged_nested_lists_come_back_in_one_batch()
    {
        await using var engine = await EngineAsync();
        await using var dataSource = engine.AsDataSource();
        var sent = new List<string>();
        await using var db = new FillsContext(new DbContextOptionsBuilder<FillsContext>()
            .UseChalk(dataSource)
            .LogTo(sent.Add, [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted])
            .Options);
        int[] parents = [3, 6, 7, 11];

        var pages = await db.Fills
            .Where(f => parents.Contains(f.TradeId))
            .OrderByDescending(f => f.Qty).ThenBy(f => f.Id)
            .ToBatchPageAsync(f => f.TradeId, new PagingArguments(2), Ct);

        var statement = Assert.Single(sent);
        Assert.Contains("ROW_NUMBER() OVER(PARTITION BY", statement, StringComparison.Ordinal);
        foreach (var parent in parents)
        {
            var expected = Fills.Where(f => f.TradeId == parent).OrderByDescending(f => f.Qty).ThenBy(f => f.Id).ToList();
            var page = pages[parent];
            Assert.Equal(expected.Take(2).Select(f => f.Id), page.Items.Select(f => f.Id));
            Assert.Equal(expected.Count > 2, page.HasNextPage);
        }
    }

    private static List<int> Ids(JsonElement connection) =>
        [.. connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetInt32())];

    private static async Task<JsonElement> QueryAsync(IRequestExecutor executor, string query)
    {
        var result = (await executor.ExecuteAsync(query, Ct)).ExpectOperationResult();
        Assert.True(result.Errors is null or { Count: 0 }, string.Join("\n", result.Errors?.Select(e => e.Message + " " + e.Exception) ?? []));
        using var json = JsonDocument.Parse(result.ToJson());
        return json.RootElement.GetProperty("data").GetProperty("trades").Clone();
    }

    private static async Task<IRequestExecutor> ExecutorAsync(ChalkEngine engine)
    {
        var dataSource = engine.AsDataSource();
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<FillsContext>(o => o.UseChalk(dataSource));
        services.AddGraphQL()
            .AddQueryType<NestedQuery>()
            .AddFiltering()
            .AddSorting()
            .AddProjections()
            .AddPagingArguments();
        return await services.BuildServiceProvider().GetRequestExecutorAsync(cancellationToken: Ct);
    }

    private async Task<ChalkEngine> EngineAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .AddTable("trades", Trades, t => t.UniqueKey(x => x.Id))
            .AddTable("fills", Fills, f => f.UniqueKey(x => x.Id))
            .Build();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    /// <summary>Trades with their fills, paged by keyset.</summary>
    public sealed class NestedQuery
    {
        [UsePaging(IncludeTotalCount = true, MaxPageSize = 100)]
        [UseProjection]
        [UseFiltering]
        [UseSorting]
        public async Task<Connection<TradeWithFills>> GetTrades(
            PagingArguments paging, QueryContext<TradeWithFills> query, [Service] IDbContextFactory<FillsContext> contexts, CancellationToken ct)
        {
            await using var db = await contexts.CreateDbContextAsync(ct);
            var sorting = (query.Sorting ?? SortDefinition<TradeWithFills>.Empty).AddAscending(t => t.Id);
            var keyed = sorting.Operations.Aggregate(query with { Sorting = sorting }, (context, sortBy) => Include(context, sortBy.KeySelector));
            var page = await db.Trades.With(keyed, sort => sort).ToPageAsync(paging, ct);
            return page.ToConnection();
        }

        private static QueryContext<TradeWithFills> Include(QueryContext<TradeWithFills> context, System.Linq.Expressions.LambdaExpression key) =>
            context.Selector is null
                ? context
                : (QueryContext<TradeWithFills>)IncludeMethod.MakeGenericMethod(typeof(TradeWithFills), key.ReturnType).Invoke(null, [context, key])!;

        private static readonly System.Reflection.MethodInfo IncludeMethod =
            typeof(GreenDonutQueryContextExtensions).GetMethod(nameof(GreenDonutQueryContextExtensions.Include))!;
    }
}
