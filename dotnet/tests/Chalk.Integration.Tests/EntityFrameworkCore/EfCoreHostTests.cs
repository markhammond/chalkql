using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Integration.Tests.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Chalk.Integration.Tests.EntityFrameworkCore;

/// <summary>A SQLite fill, and the in-process trade it belongs to, read across both sources in one model.</summary>
public sealed class Fill
{
    public int Id { get; set; }

    public string Symbol { get; set; } = string.Empty;

    public long Qty { get; set; }
}

/// <summary>Fills in SQLite (<c>db.fills</c>) beside trades in process (<c>main.trades</c>).</summary>
public sealed class DeskContext(DbContextOptions<DeskContext> options) : DbContext(options)
{
    public DbSet<Fill> Fills => Set<Fill>();

    public DbSet<Trade> Trades => Set<Trade>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Fill>(f =>
        {
            f.ToTable("fills", "db");
            f.HasKey(x => x.Id);
            f.Property(x => x.Id).HasColumnName("id");
            f.Property(x => x.Symbol).HasColumnName("symbol");
            f.Property(x => x.Qty).HasColumnName("qty");
        });
        modelBuilder.Entity<Trade>(t =>
        {
            t.ToTable("trades", "main");
            t.HasKey(x => x.Id);
        });
    }
}

/// <summary>A model with a list property, which the first build does not map.</summary>
public sealed class ListContext(DbContextOptions<ListContext> options) : DbContext(options)
{
    public DbSet<Basket> Baskets => Set<Basket>();

    public sealed class Basket
    {
        public int Id { get; set; }

        public int[] Items { get; set; } = [];
    }
}

/// <summary>
/// The read-only EF Core provider on each host path (design 83 level 2, D379, D382): what it refuses and
/// how, the principal on the context, and LINQ over a database behind the ADO.NET source, joined to
/// in-process tables.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class EfCoreHostTests(SharedSidecar sidecar)
{
    private static readonly IReadOnlyList<Trade> Rows = AdoNetDesk.Trades(12);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// SaveChanges with changes is refused by name, and with none returns 0; ExecuteUpdate and ExecuteDelete are
    /// refused when translated; schema creation, migrations, transactions and raw commands that change data too.
    /// </summary>
    [Fact]
    public async Task What_would_change_data_is_refused_by_name()
    {
        await using var desk = await DeskAsync();
        await using var db = EfCoreQueryTests.Context(desk);

        Assert.Equal(0, await db.SaveChangesAsync(Ct));
        db.Trades.Add(Rows[0] with { Id = 99 });
        var save = await Assert.ThrowsAsync<NotSupportedException>(() => db.SaveChangesAsync(Ct));
        Assert.Contains("ChalkQL has no statements that change data", save.Message, StringComparison.Ordinal);
        db.ChangeTracker.Clear();

        var delete = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Trades.Where(t => t.Id == 1).ExecuteDeleteAsync(Ct));
        Assert.Contains("ChalkQL has no statements that change data", delete.Message, StringComparison.Ordinal);
        var update = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Trades.ExecuteUpdateAsync(s => s.SetProperty(t => t.Qty, 1L), Ct));
        Assert.Contains("ChalkQL has no statements that change data", update.Message, StringComparison.Ordinal);

        Assert.Contains("no schema to create", Assert.Throws<NotSupportedException>(() => db.Database.EnsureCreated()).Message, StringComparison.Ordinal);
        Assert.Contains("no schema to delete", Assert.Throws<NotSupportedException>(() => db.Database.EnsureDeleted()).Message, StringComparison.Ordinal);
        Assert.Contains("no migrations", Assert.Throws<NotSupportedException>(() => db.Database.Migrate()).Message, StringComparison.Ordinal);
        Assert.Contains("no transactions", Assert.Throws<NotSupportedException>(() => db.Database.BeginTransaction()).Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => db.Database.ExecuteSqlRaw("SELECT 1"));
        Assert.True(await db.Database.CanConnectAsync(Ct));
    }

    /// <summary>What cannot work is refused before any query: when the context is configured, or when its model is built.</summary>
    [Fact]
    public async Task What_cannot_work_is_refused_before_a_query()
    {
        await using var desk = await DeskAsync();

        // A list as one array parameter is refused as it is configured (decision g).
        var arrays = Assert.Throws<InvalidOperationException>(
            () => EfCoreQueryTests.Context(desk, o => o.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter)));
        Assert.Contains("one parameter per element", arrays.Message, StringComparison.Ordinal);

        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        var wrong = Assert.Throws<ArgumentException>(() => new DbContextOptionsBuilder<TradesContext>().UseChalk((DbConnection)sqlite));
        Assert.Contains("UseChalk takes a ChalkConnection", wrong.Message, StringComparison.Ordinal);

        await using var lists = new ListContext(new DbContextOptionsBuilder<ListContext>().UseChalk(desk.DataSource).Options);
        var list = Assert.Throws<NotSupportedException>(() => lists.Model);
        Assert.Contains("'Basket.Items' is a list", list.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The principal rides on the context (design 83 §3.8): configured with UseChalk, or set per request with
    /// SetChalkContext, which may change between queries on one context.
    /// </summary>
    [Fact]
    public async Task The_principal_rides_on_the_context()
    {
        var (desk, entitled) = await EntitledAsync();
        await using var _ = desk;
        await using var __ = entitled;

        await using (var configured = new TradesContext(
            new DbContextOptionsBuilder<TradesContext>().UseChalk(entitled, o => o.Context(DeskOf(1))).Options))
        {
            Assert.Equal(Ids(1), await configured.Trades.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
        }

        await using var db = new TradesContext(new DbContextOptionsBuilder<TradesContext>().UseChalk(entitled).Options);
        db.Database.SetChalkContext(DeskOf(0));
        Assert.Equal(Ids(0), await db.Trades.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
        db.Database.SetChalkContext(DeskOf(1));
        Assert.Equal(Ids(1), await db.Trades.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
    }

    /// <summary>
    /// Each principal is given all that the policy gives them: a desk's own people read a quantity that an auditor
    /// of the desk may only sum, one after the other on one DbContext. Told to share one plan, the data source
    /// refuses the quantity to both.
    /// </summary>
    [Fact]
    public async Task Each_principal_is_given_all_the_policy_gives_them()
    {
        var (desk, entitled) = await EntitledAsync(new TableEntitlementDescriptor
        {
            RowPredicate = "Desk IN (@ctx.desks) OR Desk IN (@ctx.audited)",
            Columns =
            [
                new ColumnEntitlementDescriptor
                {
                    // Qty.
                    Column = 2,
                    AggregateOnlyFunctions = ["SUM"],
                    Rules =
                    [
                        new DisclosureRule { When = "Desk IN (@ctx.desks)", Then = Disclosure.Full },
                        new DisclosureRule { When = "Desk IN (@ctx.audited)", Then = Disclosure.AggregateOnly },
                    ],
                    Otherwise = Disclosure.None,
                },
            ],
        });
        await using var _ = desk;
        await using var __ = entitled;
        var (own, auditor) = (Of([1], []), Of([], [1]));
        var quantities = Rows.Where(t => t.Desk == 1).Select(t => t.Qty).Order().ToList();
        await using var db = new TradesContext(new DbContextOptionsBuilder<TradesContext>().UseChalk(entitled).Options);

        db.Database.SetChalkContext(own);
        Assert.Equal(quantities, await db.Trades.Select(t => t.Qty).OrderBy(q => q).ToListAsync(Ct));
        db.Database.SetChalkContext(auditor);
        Assert.Equal(quantities.Sum(), await db.Trades.SumAsync(t => t.Qty, Ct));
        await Assert.ThrowsAsync<EntitlementException>(() => db.Trades.Select(t => t.Qty).ToListAsync(Ct));

        await using var shared = desk.Engine.WithEntitlements().AsDataSource(
            new ChalkDataSourceOptions { CanonicalContext = context => context.Shape() });
        await using var sharing = new TradesContext(new DbContextOptionsBuilder<TradesContext>().UseChalk(shared).Options);
        sharing.Database.SetChalkContext(own);
        await Assert.ThrowsAsync<EntitlementException>(() => sharing.Trades.Select(t => t.Qty).ToListAsync(Ct));

        static RequestContext Of(int[] desks, int[] audited) => new()
        {
            Lists = new Dictionary<string, ContextRelation> { ["desks"] = List(desks), ["audited"] = List(audited) },
        };

        static ContextRelation List(int[] desks) => new()
        {
            Columns = ["desk"],
            Rows = [.. desks.Select(d => (IReadOnlyList<object?>)[d])],
            ColumnTypes = [ChalkType.Int32()],
        };
    }

    /// <summary>
    /// A plan set for one principal with SetChalkPreparedFor is refused to the next, and does not give them the
    /// first's rows: a DbContext whose principal changes changes both, or sets the first back to null.
    /// </summary>
    [Fact]
    public async Task A_plan_set_for_another_principal_is_refused()
    {
        var (desk, entitled) = await EntitledAsync();
        await using var _ = desk;
        await using var __ = entitled;
        await using var db = new TradesContext(new DbContextOptionsBuilder<TradesContext>().UseChalk(entitled).Options);
        db.Database.SetChalkContext(DeskOf(1));
        db.Database.SetChalkPreparedFor(DeskOf(1));
        Assert.Equal(Ids(1), await db.Trades.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));

        db.Database.SetChalkContext(DeskOf(0));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Trades.Select(t => t.Id).ToListAsync(Ct));
        Assert.StartsWith("ChalkConnection.PreparedFor gives '", refused.Message, StringComparison.Ordinal);
        Assert.Contains("values that are not the caller's", refused.Message, StringComparison.Ordinal);

        db.Database.SetChalkPreparedFor(null);
        Assert.Equal(Ids(0), await db.Trades.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
    }

    /// <summary>
    /// A pooled context forgets its principal when it goes back to its pool (D382): the next request that sets
    /// none is refused, ContextRequired, rather than served as the last principal.
    /// </summary>
    [Fact]
    public async Task A_pooled_context_forgets_its_principal()
    {
        var (desk, entitled) = await EntitledAsync();
        await using var _ = desk;
        await using var __ = entitled;
        var pool = new PooledDbContextFactory<TradesContext>(new DbContextOptionsBuilder<TradesContext>().UseChalk(entitled).Options);

        TradesContext first;
        await using (first = await pool.CreateDbContextAsync(Ct))
        {
            first.Database.SetChalkContext(DeskOf(1));
            Assert.Equal(Ids(1), await first.Trades.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
        }

        await using var second = await pool.CreateDbContextAsync(Ct);
        Assert.Same(first, second);
        var refused = await Assert.ThrowsAnyAsync<ChalkException>(() => second.Trades.CountAsync(Ct));
        Assert.Equal(ChalkErrorCodes.ContextRequired, refused.Code);
    }

    /// <summary>
    /// LINQ over SQLite behind the ADO.NET source reads as LINQ to objects, and one query joins it to an
    /// in-process table, which ChalkQL federates.
    /// </summary>
    [Fact]
    public async Task Linq_reads_a_database_and_joins_it_to_in_process_rows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (fills, keepAlive) = AdoNetDatabaseTests.Sqlite();
        await using var _ = keepAlive;
        var trades = new Chalk.Sources.Poco.PocoSourceBuilder("desk").AddTable("trades", Rows, t => t.UniqueKey(x => x.Id)).Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [fills, trades], Planner = sidecar.CreatePlanner() }, Ct);
        await using var dataSource = engine.AsDataSource();
        await using var db = new DeskContext(new DbContextOptionsBuilder<DeskContext>().UseChalk(dataSource).Options);
        Fill[] expected = [new() { Id = 1, Symbol = "JPY", Qty = 100 }, new() { Id = 2, Symbol = "GBP", Qty = 200 },
            new() { Id = 3, Symbol = "EUR", Qty = 300 }, new() { Id = 4, Symbol = "JPY", Qty = 400 },
            new() { Id = 5, Symbol = "GBP", Qty = 500 }, new() { Id = 6, Symbol = "EUR", Qty = 600 }];

        var symbol = "JPY";
        Assert.Equal(
            expected.Where(f => f.Symbol != symbol && f.Qty > 150).OrderByDescending(f => f.Qty).Take(3).Select(f => f.Id),
            await db.Fills.Where(f => f.Symbol != symbol && f.Qty > 150).OrderByDescending(f => f.Qty).Take(3).Select(f => f.Id).ToListAsync(Ct));
        Assert.Equal(
            expected.GroupBy(f => f.Symbol).Select(g => (g.Key, g.Sum(f => f.Qty))).OrderBy(g => g.Key),
            (await db.Fills.GroupBy(f => f.Symbol).Select(g => new { g.Key, Total = g.Sum(f => f.Qty) }).OrderBy(g => g.Key).ToListAsync(Ct))
                .Select(g => (g.Key, g.Total)));

        var joined = await db.Trades
            .Join(db.Fills, t => t.Id, f => f.Id, (t, f) => new { t.Id, t.Live, f.Qty })
            .Where(x => x.Live)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Qty })
            .ToListAsync(Ct);
        Assert.Equal(
            Rows.Join(expected, t => t.Id, f => f.Id, (t, f) => new { t.Id, t.Live, f.Qty }).Where(x => x.Live).OrderBy(x => x.Id).Select(x => new { x.Id, x.Qty }),
            joined);
    }

    private static RequestContext DeskOf(int desk) => RequestContext.Empty.With("desk", desk);

    private static IEnumerable<int> Ids(int desk) => Rows.Where(t => t.Desk == desk).Select(t => t.Id);

    private async Task<(AdoNetDesk Desk, ChalkDataSource Entitled)> EntitledAsync(TableEntitlementDescriptor? policy = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = await AdoNetDesk.CreateAsync(sidecar, Rows, entitlement: policy ?? new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" });
        return (desk, desk.Engine.WithEntitlements().AsDataSource());
    }

    private async Task<AdoNetDesk> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar, Rows);
    }
}
