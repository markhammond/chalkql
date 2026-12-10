using System.Text.Json;
using Chalk.Client;
using Chalk.Data;
using Chalk.Catalog;
using Chalk.Entitlements;
using Chalk.Integration.Tests.Data;
using GreenDonut.Data;
using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RequestContext = Chalk.Client.RequestContext;

namespace Chalk.Integration.Tests.EntityFrameworkCore;

/// <summary>A trade as an EF Core entity is usually written, a class with settable properties, which HotChocolate's projections build.</summary>
public sealed class TradeRow
{
    public int Id { get; set; }

    public string Symbol { get; set; } = string.Empty;

    public long Qty { get; set; }

    public decimal Price { get; set; }

    public double Score { get; set; }

    public bool Live { get; set; }

    public DateOnly Day { get; set; }

    public DateTime At { get; set; }

    public DateTimeOffset Stamped { get; set; }

    public Guid Ref { get; set; }

    public string? Note { get; set; }

    public int Desk { get; set; }
}

/// <summary>The trades table, read as <see cref="TradeRow"/>s.</summary>
public sealed class TradeRowsContext(DbContextOptions<TradeRowsContext> options) : DbContext(options)
{
    public DbSet<TradeRow> Trades => Set<TradeRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<TradeRow>(t =>
        {
            t.ToTable("trades");
            t.HasKey(x => x.Id);
        });
}

/// <summary>
/// A GraphQL query API built the way HotChocolate's documentation builds one over EF Core, its standard data
/// integration: <c>[UsePaging]</c>, <c>[UseFiltering]</c> and <c>[UseSorting]</c> over a <c>DbContext</c>, paged by
/// keyset through <c>ToPageAsync</c> into a Relay connection. Pointed at ChalkQL, the same schema reads across every
/// source under the principal's policy (design 83 §12, D382). Run in process, with no web server; expected answers
/// come from LINQ to objects over the same trades (D163).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class HotChocolateTests(SharedSidecar sidecar)
{
    private static readonly IReadOnlyList<Trade> Rows = AdoNetDesk.Trades(40);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Keyset pages, forwards with <c>first</c>/<c>after</c> and backwards with <c>last</c>/<c>before</c>,
    /// each read every row once, in the order asked for, with <c>totalCount</c>, <c>hasNextPage</c> forwards
    /// and <c>hasPreviousPage</c> backwards.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(40)]
    public async Task Keyset_pages_read_every_row_once_in_order(int size)
    {
        await using var desk = await DeskAsync();
        var executor = await ExecutorAsync(desk);
        var expected = Rows.Where(t => t.Qty > 500).OrderByDescending(t => t.Price).ThenBy(t => t.Id).Select(t => t.Id).ToList();

        var forwards = new List<int>();
        string? after = null;
        while (true)
        {
            var page = await PageAsync(executor, $"first: {size}{(after is null ? "" : $", after: \"{after}\"")}");
            Assert.Equal(expected.Count, page.TotalCount);
            forwards.AddRange(page.Ids);

            // Relay lets a page read forwards leave hasPreviousPage false, and HotChocolate does; only
            // hasNextPage is asked of it.
            if (!page.HasNext)
            {
                break;
            }

            after = page.EndCursor;
        }

        Assert.Equal(expected, forwards);

        var backwards = new List<int>();
        string? before = null;
        while (true)
        {
            var page = await PageAsync(executor, $"last: {size}{(before is null ? "" : $", before: \"{before}\"")}");
            backwards.InsertRange(0, page.Ids);
            if (!page.HasPrevious)
            {
                break;
            }

            before = page.StartCursor;
        }

        Assert.Equal(expected, backwards);
    }

    /// <summary>Filters on several types and sorts on several keys read what LINQ to objects reads.</summary>
    [Fact]
    public async Task Filters_and_sorts_read_as_linq_to_objects()
    {
        await using var desk = await DeskAsync();
        var executor = await ExecutorAsync(desk);

        var data = await QueryAsync(executor, """
            { trades(first: 100,
                     where: { and: [ { symbol: { in: ["EUR", "JPY"] } }, { live: { eq: true } }, { score: { gte: 2.5 } },
                                     { day: { neq: "2026-12-03" } }, { note: { neq: null } } ] },
                     order: [ { symbol: DESC }, { qty: ASC } ]) {
                nodes { id } } }
            """);
        var expected = Rows
            .Where(t => (t.Symbol == "EUR" || t.Symbol == "JPY") && t.Live && t.Score >= 2.5 && t.Day != new DateOnly(2026, 12, 3) && t.Note != null)
            .OrderByDescending(t => t.Symbol).ThenBy(t => t.Qty).ThenBy(t => t.Id)
            .Select(t => t.Id);
        Assert.Equal(expected, Ids(data.GetProperty("trades")));
    }

    /// <summary>
    /// The string filters read as LINQ to objects: <c>contains</c>, <c>startsWith</c> and <c>endsWith</c> and their
    /// negations, which become ChalkQL's POSITION, STARTS_WITH and ENDS_WITH (F308).
    /// </summary>
    [Fact]
    public async Task String_filters_read_as_linq_to_objects()
    {
        await using var desk = await DeskAsync();
        var executor = await ExecutorAsync(desk);

        foreach (var (filter, predicate) in new (string, Func<Trade, bool>)[]
        {
            ("{ symbol: { contains: \"U\" } }", t => t.Symbol.Contains('U')),
            ("{ symbol: { ncontains: \"U\" } }", t => !t.Symbol.Contains('U')),
            ("{ symbol: { startsWith: \"J\" } }", t => t.Symbol.StartsWith('J')),
            ("{ symbol: { nstartsWith: \"J\" } }", t => !t.Symbol.StartsWith('J')),
            ("{ symbol: { endsWith: \"P\" } }", t => t.Symbol.EndsWith('P')),
            ("{ note: { contains: \"1\" } }", t => t.Note?.Contains('1') == true),
        })
        {
            var data = await QueryAsync(executor, "{ trades(first: 100, where: " + filter + ", order: [{ id: ASC }]) { nodes { id } } }");
            Assert.Equal(Rows.Where(predicate).Select(t => t.Id), Ids(data.GetProperty("trades")));
        }
    }

    /// <summary>
    /// A keyset cursor carries on from the same row across a refresh that adds and removes rows before
    /// it: the next page starts after the last row read, whatever moved.
    /// </summary>
    [Fact]
    public async Task A_keyset_cursor_carries_on_across_a_refresh()
    {
        await using var desk = await DeskAsync();
        var executor = await ExecutorAsync(desk);
        var first = await PageAsync(executor, "first: 10", order: "[{ id: ASC }]", where: null);
        Assert.Equal(Enumerable.Range(1, 10), first.Ids);

        // Rows 1 to 5 go, and 41 to 45 come: none of it touches where the cursor stands.
        var refreshed = Rows.Where(t => t.Id > 5).Concat(AdoNetDesk.Trades(45).Where(t => t.Id > 40)).ToList();
        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "trades", refreshed), Ct);

        var second = await PageAsync(executor, $"first: 10, after: \"{first.EndCursor}\"", order: "[{ id: ASC }]", where: null);
        Assert.Equal(Enumerable.Range(11, 10), second.Ids);
        Assert.Equal(40, second.TotalCount);
    }

    /// <summary>
    /// Each request sets its principal on a pooled context (D382), and reads only that principal's rows; a
    /// request that sets none, on a context back from the pool, is refused rather than served as the last.
    /// </summary>
    [Fact]
    public async Task Each_request_reads_as_its_own_principal()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar, Rows, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        var executor = await ExecutorAsync(entitled);

        foreach (var deskOf in new[] { 1, 0, 1 })
        {
            var data = await QueryAsync(executor, "{ trades(first: 100, order: [{ id: ASC }]) { totalCount nodes { id } } }", deskOf);
            Assert.Equal(Rows.Where(t => t.Desk == deskOf).Select(t => t.Id), Ids(data.GetProperty("trades")));
        }

        var refused = await executor.ExecuteAsync("{ trades(first: 5) { nodes { id } } }", Ct);
        var errors = refused.ExpectOperationResult().Errors;
        Assert.NotNull(errors);
        Assert.NotEmpty(errors);
    }

    /// <summary>
    /// What a client composes cannot read past the policy (design 83 §12.5): a sort and a filter on a masked
    /// column work on the masked value, so a cursor holds only what the client was shown; a sort or a filter on
    /// a population-only column is refused.
    /// </summary>
    [Fact]
    public async Task Sorts_and_filters_work_on_what_the_policy_shows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, Rows, entitlement: new TableEntitlementDescriptor
        {
            Columns =
            [
                new ColumnEntitlementDescriptor { Column = 1, Otherwise = Disclosure.Masked, Mask = "SUBSTRING(Symbol, 1, 1)" },
                new ColumnEntitlementDescriptor { Column = 2, Otherwise = Disclosure.AggregateOnly, AggregateOnlyFunctions = ["SUM"] },
            ],
        });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        var executor = await ExecutorAsync(entitled);
        static string Masked(Trade t) => t.Symbol[..1];

        // Sorted by the masked symbol, paged by keyset: every row once, in the masked order.
        var read = new List<(int Id, string Symbol)>();
        string? after = null;
        do
        {
            var cursor = after is null ? string.Empty : $", after: \"{after}\"";
            var data = await QueryAsync(
                executor,
                "{ trades(first: 6" + cursor + ", order: [{ symbol: DESC }]) { pageInfo { hasNextPage endCursor } nodes { id symbol } } }",
                desk: 0);
            var trades = data.GetProperty("trades");
            read.AddRange(trades.GetProperty("nodes").EnumerateArray().Select(n => (n.GetProperty("id").GetInt32(), n.GetProperty("symbol").GetString()!)));
            var info = trades.GetProperty("pageInfo");
            after = info.GetProperty("hasNextPage").GetBoolean() ? info.GetProperty("endCursor").GetString() : null;
        }
        while (after is not null);
        Assert.Equal(Rows.OrderByDescending(Masked).ThenBy(t => t.Id).Select(t => (t.Id, Masked(t))), read);

        // A filter compares with the masked value: "EUR" matches nothing, "E" matches what was shown as E.
        var exact = await QueryAsync(executor, "{ trades(first: 50, where: { symbol: { eq: \"EUR\" } }) { nodes { id } } }", desk: 0);
        Assert.Empty(Ids(exact.GetProperty("trades")));
        var shown = await QueryAsync(
            executor, "{ trades(first: 50, where: { symbol: { eq: \"E\" } }, order: [{ id: ASC }]) { nodes { id } } }", desk: 0);
        Assert.Equal(Rows.Where(t => Masked(t) == "E").Select(t => t.Id), Ids(shown.GetProperty("trades")));

        // A population-only column may be summed, not sorted or filtered by.
        foreach (var refused in new[]
        {
            "{ trades(first: 5, order: [{ qty: ASC }]) { nodes { id } } }",
            "{ trades(first: 5, where: { qty: { gt: 100 } }) { nodes { id } } }",
        })
        {
            var request = OperationRequestBuilder.New()
                .SetDocument(refused)
                .SetGlobalState(nameof(RequestContext), RequestContext.Empty.With("desk", 0))
                .Build();
            var result = (await executor.ExecuteAsync(request, Ct)).ExpectOperationResult();
            var error = Assert.Single(result.Errors ?? []);
            var chalk = Assert.IsAssignableFrom<ChalkException>(error.Exception);

            // The error filter: the code, and a message that names neither the table nor the column.
            Assert.Equal(chalk.Code, error.Code);
            Assert.Equal("The query was refused.", error.Message);
            Assert.DoesNotContain("Qty", result.ToJson(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// A paging key the policy masks to values that repeat cannot order pages totally (design 83 §12.5, D382):
    /// the next page's comparison cannot break the ties, so rows go missing between pages. Documented, since the
    /// provider cannot tell which column a page is keyed on; the guide says to page by a key every principal
    /// reads in full.
    /// </summary>
    [Fact]
    public async Task A_masked_paging_key_loses_rows_between_pages()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, Rows, entitlement: new TableEntitlementDescriptor
        {
            Columns = [new ColumnEntitlementDescriptor { Column = 0, Otherwise = Disclosure.Masked, Mask = "CASE WHEN Id > 20 THEN 1 ELSE 0 END" }],
        });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        var executor = await ExecutorAsync(entitled);

        var read = 0;
        string? after = null;
        for (var pages = 0; pages < 20; pages++)
        {
            var cursor = after is null ? string.Empty : $", after: \"{after}\"";
            var data = await QueryAsync(executor, "{ trades(first: 5" + cursor + ") { pageInfo { hasNextPage endCursor } nodes { id } } }", desk: 0);
            var trades = data.GetProperty("trades");
            read += Ids(trades).Count;
            var info = trades.GetProperty("pageInfo");
            if (!info.GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = info.GetProperty("endCursor").GetString();
        }

        Assert.True(read < Rows.Count, $"the pages read {read} of {Rows.Count} rows; ties under the mask should have lost some");
    }

    private sealed record Page(List<int> Ids, int TotalCount, bool HasNext, bool HasPrevious, string? StartCursor, string? EndCursor);

    private static async Task<Page> PageAsync(
        IRequestExecutor executor, string arguments, string order = "[{ price: DESC }, { id: ASC }]", string? where = "{ qty: { gt: 500 } }")
    {
        var data = await QueryAsync(executor, $$"""
            { trades({{arguments}}, order: {{order}}{{(where is null ? "" : $", where: {where}")}}) {
                totalCount
                pageInfo { hasNextPage hasPreviousPage startCursor endCursor }
                nodes { id } } }
            """);
        var trades = data.GetProperty("trades");
        var info = trades.GetProperty("pageInfo");
        return new Page(
            Ids(trades),
            trades.GetProperty("totalCount").GetInt32(),
            info.GetProperty("hasNextPage").GetBoolean(),
            info.GetProperty("hasPreviousPage").GetBoolean(),
            info.GetProperty("startCursor").GetString(),
            info.GetProperty("endCursor").GetString());
    }

    private static List<int> Ids(JsonElement connection) =>
        [.. connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetInt32())];

    private static async Task<JsonElement> QueryAsync(IRequestExecutor executor, string query, int? desk = null)
    {
        var request = OperationRequestBuilder.New().SetDocument(query);
        if (desk is { } value)
        {
            request.SetGlobalState(nameof(RequestContext), RequestContext.Empty.With("desk", value));
        }

        var result = (await executor.ExecuteAsync(request.Build(), Ct)).ExpectOperationResult();
        Assert.True(result.Errors is null or { Count: 0 }, string.Join("\n", result.Errors?.Select(e => e.Message + " " + e.Exception) ?? []));
        using var json = JsonDocument.Parse(result.ToJson());
        return json.RootElement.GetProperty("data").Clone();
    }

    private static async Task<IRequestExecutor> ExecutorAsync(ChalkDataSource dataSource)
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<TradeRowsContext>(o => o.UseChalk(dataSource));
        services.AddGraphQL()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddProjections()
            .AddPagingArguments()
            .AddErrorFilter(ChalkErrors);
        return await services.BuildServiceProvider().GetRequestExecutorAsync(cancellationToken: Ct);
    }

    /// <summary>
    /// A ChalkQL error as a GraphQL error (design 83 §12.7, D382): its code, and its SQLSTATE where it has one,
    /// in the error's extensions, and no message, which can name tables, columns and principals.
    /// </summary>
    internal static IError ChalkErrors(IError error) =>
        error.Exception is ChalkException chalk
            ? ErrorBuilder.FromError(error)
                .SetMessage("The query was refused.")
                .SetCode(chalk.Code)
                .SetExtension("sqlState", chalk.SqlState)
                .Build()
            : error;

    private static Task<IRequestExecutor> ExecutorAsync(AdoNetDesk desk) => ExecutorAsync(desk.DataSource);

    private async Task<AdoNetDesk> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar, Rows);
    }

    /// <summary>
    /// The schema: trades, filtered, sorted and paged by keyset, each page keyed last by Id, read on a
    /// pooled context with the request's principal set on it (D382).
    /// </summary>
    public sealed class Query
    {
        [UsePaging(IncludeTotalCount = true, MaxPageSize = 100)]
        [UseFiltering]
        [UseSorting]
        public async Task<Connection<TradeRow>> GetTrades(
            PagingArguments paging,
            QueryContext<TradeRow> query,
            [Service] IDbContextFactory<TradeRowsContext> contexts,
            [GlobalState(nameof(RequestContext))] RequestContext? principal,
            CancellationToken ct)
        {
            await using var db = await contexts.CreateDbContextAsync(ct);
            if (principal is not null)
            {
                db.Database.SetChalkContext(principal);
            }

            // The key last, so each page's order is total; and every sort key projected, since a keyset cursor
            // is made of the values the page is sorted by, and a key left out of the projection would be its
            // default in the cursor.
            var sorting = (query.Sorting ?? SortDefinition<TradeRow>.Empty).AddAscending(t => t.Id);
            var keyed = sorting.Operations.Aggregate(query with { Sorting = sorting }, (context, sortBy) => Include(context, sortBy.KeySelector));
            var page = await db.Trades.With(keyed, sort => sort).ToPageAsync(paging with { IncludeTotalCount = true }, ct);
            return page.ToConnection();
        }

        private static QueryContext<TradeRow> Include(QueryContext<TradeRow> context, System.Linq.Expressions.LambdaExpression key) =>
            context.Selector is null
                ? context
                : (QueryContext<TradeRow>)IncludeMethod.MakeGenericMethod(typeof(TradeRow), key.ReturnType).Invoke(null, [context, key])!;

        private static readonly System.Reflection.MethodInfo IncludeMethod =
            typeof(GreenDonutQueryContextExtensions).GetMethod(nameof(GreenDonutQueryContextExtensions.Include))!;
    }
}
