using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.EntityFrameworkCore;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Chalk.Integration.Tests;

/// <summary>
/// Whether a statement is totally ordered, asked by a host (design 86, D385): over in-process tables that
/// declare their order, where an open first row is stabilised by it, and over SQLite, which declares
/// none, where it is reported, or refused under <see cref="TotalOrderingPolicy.Require"/>; through the engine,
/// through ADO.NET and through EF Core's LINQ.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class TotalOrderingTests(SharedSidecar sidecar) : IDisposable
{
    private sealed record Customer(string Id, string Name);

    private sealed record Order(int Id, string CustomerId, int Amount);

    private static readonly Customer[] Customers = [new("A", "Alpha"), new("B", "Beta"), new("C", "Gamma")];

    // In key order, as the in-process table declares; A's first order by key is 1, B's is 2.
    private static readonly Order[] Orders =
    [
        new(1, "A", 10), new(2, "B", 20), new(3, "A", 30), new(4, "B", 40), new(5, "A", 50),
    ];

    public static TheoryData<string> Hosts => ["in-process", "sqlite"];

    private readonly List<DbConnection> _open = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string OpenLimit = "SELECT o.Id FROM orders o WHERE o.Amount > 15 FETCH FIRST 2 ROWS ONLY";

    /// <summary>
    /// In process the table declares its order by key, so an open first row is chosen by it, as if the
    /// statement said <c>ORDER BY Id</c>: the limit carries the order, and what is left is the result's
    /// order, which the statement does not ask for.
    /// </summary>
    [Fact]
    public async Task Report_stabilises_an_open_first_row_by_the_declared_order()
    {
        await using var engine = await EngineAsync("in-process");

        var off = await engine.PrepareAsync(OpenLimit, ct: Ct);
        var report = await engine.PrepareAsync(OpenLimit, new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report }, Ct);

        Assert.Null(off.TotalOrdering);
        Assert.False(LimitsByAnOrder(off.Plan));
        Assert.True(LimitsByAnOrder(report.Plan));
        Assert.True(report.TotalOrdering!.Rows);
        Assert.Equal([new TotalOrderingReason { Kind = TotalOrderingReasons.UnorderedResult, Operator = "SELECT" }], report.TotalOrdering.Reasons, ReasonEquality.Instance);
        Assert.Equal([2L, 3L], await IdsAsync(engine, report));
    }

    /// <summary>Over SQLite no order is declared, so the open first row is reported, naming the limit.</summary>
    [Fact]
    public async Task Report_names_an_open_first_row_over_a_database()
    {
        await using var engine = await EngineAsync("sqlite");

        var report = await engine.PrepareAsync(OpenLimit, new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report }, Ct);

        Assert.False(report.TotalOrdering!.Rows);
        Assert.Contains(
            new TotalOrderingReason { Kind = TotalOrderingReasons.UnorderedRowLimit, Operator = "LIMIT" }, report.TotalOrdering.Reasons, ReasonEquality.Instance);
    }

    /// <summary><see cref="TotalOrderingPolicy.Require"/> refuses what is left at prepare, naming it.</summary>
    [Fact]
    public async Task Require_refuses_an_open_first_row_over_a_database()
    {
        await using var engine = await EngineAsync("sqlite");

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => engine
            .PrepareAsync(OpenLimit, new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require }, Ct).AsTask());

        Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, refused.Code);
        Assert.Equal("0A000", refused.SqlState);
        Assert.Contains("UnorderedRowLimit at LIMIT", refused.Message, StringComparison.Ordinal);

        // The planner's refusal says it all; the call that carried it is not chained beneath.
        Assert.Null(refused.InnerException);
    }

    /// <summary>And plans a statement whose order decides every row, on either host.</summary>
    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Require_plans_a_statement_its_order_decides(string host)
    {
        await using var engine = await EngineAsync(host);

        var prepared = await engine.PrepareAsync(
            "SELECT o.Id FROM orders o WHERE o.Amount > 15 ORDER BY o.Id FETCH FIRST 2 ROWS ONLY",
            new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require },
            Ct);

        Assert.True(prepared.TotalOrdering!.IsTotal);
        Assert.Equal([2L, 3L], await IdsAsync(engine, prepared));
    }

    /// <summary>
    /// Through ADO.NET the level is the data source's, for every command, and the command says what its
    /// statement leaves open once it is prepared.
    /// </summary>
    [Fact]
    public async Task A_command_says_what_its_statement_leaves_open()
    {
        await using var engine = await EngineAsync("sqlite");
        await using var source = engine.AsDataSource(
            new ChalkDataSourceOptions { Prepare = new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report } });
        await using var command = source.CreateCommand(OpenLimit);

        Assert.Null(command.TotalOrdering);
        await command.PrepareAsync(Ct);

        Assert.Contains(
            new TotalOrderingReason { Kind = TotalOrderingReasons.UnorderedRowLimit, Operator = "LIMIT" }, command.TotalOrdering!.Reasons, ReasonEquality.Instance);
    }

    /// <summary>
    /// EF Core's first order per customer, written with no order, in the three forms the Northwind suites
    /// take one: the first, the first that matches, and the first when there is one. In process the
    /// declared order stabilises each and it answers by key under <see cref="TotalOrderingPolicy.Require"/>; over
    /// SQLite each is refused, and answers the same once the LINQ names the order.
    /// </summary>
    [Theory]
    [InlineData("first")]
    [InlineData("first matching")]
    [InlineData("first if any")]
    public async Task An_ef_core_first_row_is_stabilised_in_process_and_refused_over_a_database(string form)
    {
        var require = new ChalkDataSourceOptions { Prepare = new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require } };
        int?[] expected = form switch
        {
            "first" => [1, 2, null],
            "first matching" => [30, 20, null],
            _ => [10, 20, 0],
        };

        await using (var engine = await EngineAsync("in-process"))
        await using (var source = engine.AsDataSource(require))
        await using (var db = Context(source))
        {
            Assert.Equal(expected, await FirstRows(db, form, ordered: false).ToListAsync(Ct));
        }

        await using (var engine = await EngineAsync("sqlite"))
        await using (var source = engine.AsDataSource(require))
        await using (var db = Context(source))
        {
            var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => FirstRows(db, form, ordered: false).ToListAsync(Ct));
            Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, refused.Code);
            // Each decorrelates to a first row per customer, numbered with no order.
            Assert.Contains("TiedWindow at ROW_NUMBER over CustomerId", refused.Message, StringComparison.Ordinal);

            Assert.Equal(expected, await FirstRows(db, form, ordered: true).ToListAsync(Ct));
        }
    }

    /// <summary>Each customer's first order in one of three forms, by key when <paramref name="ordered"/>.</summary>
    private static IQueryable<int?> FirstRows(ShopContext db, string form, bool ordered)
    {
        var customers = db.Customers.OrderBy(c => c.Id);
        return (form, ordered) switch
        {
            ("first", false) => customers.Select(c => c.Orders.Select(o => (int?)o.Id).FirstOrDefault()),
            ("first", true) => customers.Select(c => c.Orders.OrderBy(o => o.Id).Select(o => (int?)o.Id).FirstOrDefault()),
            ("first matching", false) => customers.Select(c => (int?)c.Orders.FirstOrDefault(o => o.Amount > 15)!.Amount),
            ("first matching", true) =>
                customers.Select(c => (int?)c.Orders.OrderBy(o => o.Id).FirstOrDefault(o => o.Amount > 15)!.Amount),
            ("first if any", false) => customers.Select(c => (int?)(c.Orders.Any() ? c.Orders.First().Amount : 0)),
            ("first if any", true) =>
                customers.Select(c => (int?)(c.Orders.Any() ? c.Orders.OrderBy(o => o.Id).First().Amount : 0)),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, "no such form"),
        };
    }

    /// <summary>
    /// Under <see cref="TotalOrderingPolicy.Report"/>, EF Core's own logging carries ChalkQL's finding as
    /// <see cref="ChalkEventId.NotTotallyOrderedWarning"/>, here for a first row taken with a filter, which EF
    /// Core's own warnings do not name. Over SQLite it reaches <c>LogTo</c> once however often the query runs,
    /// and, configured to throw, it throws every time; in process the declared order stabilises the first
    /// row, which is A, and nothing is logged.
    /// </summary>
    [Fact]
    public async Task Ef_core_logs_a_query_that_is_not_totally_ordered()
    {
        var report = new ChalkDataSourceOptions { Prepare = new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report } };

        await using (var engine = await EngineAsync("sqlite"))
        await using (var source = engine.AsDataSource(report))
        {
            var logged = new List<string>();
            var options = Options(source, o => o.LogTo(logged.Add, [ChalkEventId.NotTotallyOrderedWarning]));
            for (var run = 0; run < 2; run++)
            {
                await using var db = new ShopContext(options);
                Assert.NotNull(await db.Customers.FirstOrDefaultAsync(c => c.Name != "Beta", Ct));
            }

            var line = Assert.Single(logged);
            Assert.Contains("ChalkEventId.NotTotallyOrderedWarning", line, StringComparison.Ordinal);
            Assert.Contains("The query is not totally ordered: UnorderedRowLimit at LIMIT.", line, StringComparison.Ordinal);

            var throwing = Options(source, o => o.ConfigureWarnings(w => w.Throw(ChalkEventId.NotTotallyOrderedWarning)));
            for (var run = 0; run < 2; run++)
            {
                await using var db = new ShopContext(throwing);
                var thrown = await Assert.ThrowsAnyAsync<InvalidOperationException>(
                    () => db.Customers.FirstOrDefaultAsync(c => c.Name != "Beta", Ct));
                Assert.Contains("ChalkEventId.NotTotallyOrderedWarning", thrown.Message, StringComparison.Ordinal);
            }
        }

        await using (var engine = await EngineAsync("in-process"))
        await using (var source = engine.AsDataSource(report))
        {
            var logged = new List<string>();
            await using var db = new ShopContext(Options(source, o => o.LogTo(logged.Add, [ChalkEventId.NotTotallyOrderedWarning])));

            Assert.Equal("A", (await db.Customers.FirstOrDefaultAsync(c => c.Name != "Beta", Ct))?.Id);
            Assert.Empty(logged);
        }
    }

    /// <summary>
    /// A refusal reaches EF Core's <c>LogTo</c> through EF Core's own <c>QueryIterationFailed</c>, which logs the
    /// exception whole: the planner's reason appears once, and nothing of the gRPC call that carried it.
    /// </summary>
    [Fact]
    public async Task An_ef_core_refusal_is_logged_once_without_the_call_that_carried_it()
    {
        await using var engine = await EngineAsync("sqlite");
        await using var source = engine.AsDataSource(
            new ChalkDataSourceOptions { Prepare = new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require } });
        var logged = new List<string>();
        await using var db = new ShopContext(Options(source, o => o.LogTo(logged.Add, [CoreEventId.QueryIterationFailed])));

        await Assert.ThrowsAnyAsync<ChalkException>(() => db.Customers.FirstOrDefaultAsync(c => c.Name != "Beta", Ct));

        var line = Assert.Single(logged);
        Assert.Equal(2, line.Split("UnorderedRowLimit at LIMIT").Length);
        Assert.DoesNotContain("RpcException", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// A list parameter is judged as several values. Prepared, a list is planned with one element,
    /// which reads as at most one row; judged so, the statement was admitted and then refused on its
    /// first run with a longer list. Now it is refused at prepare, and reported as open in its order;
    /// ordered by its key, it is admitted and answers any list.
    /// </summary>
    [Fact]
    public async Task A_list_parameter_is_judged_as_several_values()
    {
        await using var engine = await EngineAsync("sqlite");
        const string ByIds = "SELECT o.Id FROM orders o WHERE o.Id IN @ids";

        var report = await engine.PrepareAsync(ByIds, new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report }, Ct);
        Assert.True(report.TotalOrdering!.Rows);
        Assert.False(report.TotalOrdering.Order);
        Assert.Contains(report.TotalOrdering.Reasons, r => r.Kind == TotalOrderingReasons.UnorderedResult);

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => engine
            .PrepareAsync(ByIds, new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require }, Ct).AsTask());
        Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, refused.Code);

        var ordered = await engine.PrepareAsync(
            ByIds + " ORDER BY o.Id", new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Require }, Ct);
        Assert.True(ordered.TotalOrdering!.IsTotal);
        await using var run = await engine.ExecuteAsync(
            ordered, (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["ids"] = new long[] { 4, 2, 5 } }, ct: Ct);
        var ids = new List<long>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                ids.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => Convert.ToInt64(row[0])));
            }
        }

        Assert.Equal([2L, 4L, 5L], ids);
    }

    public void Dispose()
    {
        foreach (var connection in _open)
        {
            connection.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------- the model

    private sealed class CustomerEntity
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public List<OrderEntity> Orders { get; set; } = [];
    }

    private sealed class OrderEntity
    {
        public int Id { get; set; }

        public string CustomerId { get; set; } = "";

        public int Amount { get; set; }
    }

    private sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
    {
        public DbSet<CustomerEntity> Customers => Set<CustomerEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CustomerEntity>(c =>
            {
                c.ToTable("customers");
                c.HasKey(x => x.Id);
                c.HasMany(x => x.Orders).WithOne().HasForeignKey(o => o.CustomerId);
            });
            modelBuilder.Entity<OrderEntity>(o =>
            {
                o.ToTable("orders");
                o.HasKey(x => x.Id);
            });
        }
    }

    private static ShopContext Context(ChalkDataSource source) =>
        new(new DbContextOptionsBuilder<ShopContext>().UseChalk(source).Options);

    private static DbContextOptions<ShopContext> Options(
        ChalkDataSource source, Action<DbContextOptionsBuilder<ShopContext>> configure)
    {
        var builder = new DbContextOptionsBuilder<ShopContext>();
        builder.UseChalk(source);
        configure(builder);
        return builder.Options;
    }

    // ------------------------------------------------------------------------------------- the hosts

    private async Task<ChalkEngine> EngineAsync(string host)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        ISourceRuntime source = host switch
        {
            "in-process" => new PocoSourceBuilder("mem")
                .AddTable("customers", Customers, t => t.UniqueKey(c => c.Id).OrderedBy(c => c.Id))
                .AddTable("orders", Orders, t => t.UniqueKey(o => o.Id).OrderedBy(o => o.Id))
                .Build(),
            "sqlite" => Database(),
            _ => throw new ArgumentOutOfRangeException(nameof(host), host, "no such host"),
        };
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    /// <summary>The same rows in SQLite, discovered, which declares keys and no order.</summary>
    private AdoSource Database()
    {
        var connectionString = $"Data Source=chalk-total-ordering-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keepAlive = new SqliteConnection(connectionString);
        keepAlive.Open();
        _open.Add(keepAlive);
        using (var command = keepAlive.CreateCommand())
        {
            command.CommandText =
                "CREATE TABLE customers (Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL);"
                + "CREATE TABLE orders (Id INTEGER NOT NULL PRIMARY KEY, CustomerId TEXT NOT NULL, Amount INTEGER NOT NULL);"
                + "INSERT INTO customers VALUES " + string.Join(", ", Customers.Select(c => $"('{c.Id}', '{c.Name}')")) + ";"
                + "INSERT INTO orders VALUES " + string.Join(", ", Orders.Select(o => $"({o.Id}, '{o.CustomerId}', {o.Amount})")) + ";";
            command.ExecuteNonQuery();
        }

        return new AdoSourceBuilder("db", () => new SqliteConnection(connectionString))
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables()
            .Build();
    }

    /// <summary>Whether the plan limits rows by an order: a top-N, or a fetch that records its order.</summary>
    private static bool LimitsByAnOrder(Plan plan) =>
        PlanWalker.Rels(plan.Root).Any(rel =>
            rel.KindCase == Rel.KindOneofCase.TopN
            || (rel.KindCase == Rel.KindOneofCase.Fetch && rel.Fetch.Order.Count > 0)
            || (rel.KindCase == Rel.KindOneofCase.RemoteQuery
                && rel.RemoteQuery.QueryText.Contains("ORDER BY", StringComparison.Ordinal)));

    private static async Task<List<long>> IdsAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var run = await engine.ExecuteAsync(prepared, ct: Ct);
        var ids = new List<long>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                ids.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => Convert.ToInt64(row[0])));
            }
        }

        return ids;
    }

    /// <summary>Reasons compared by value, their columns included.</summary>
    private sealed class ReasonEquality : IEqualityComparer<TotalOrderingReason>
    {
        public static readonly ReasonEquality Instance = new();

        public bool Equals(TotalOrderingReason? x, TotalOrderingReason? y) =>
            x is not null && y is not null && x.Kind == y.Kind && x.Operator == y.Operator && x.Columns.SequenceEqual(y.Columns);

        public int GetHashCode(TotalOrderingReason obj) => HashCode.Combine(obj.Kind, obj.Operator);
    }
}
