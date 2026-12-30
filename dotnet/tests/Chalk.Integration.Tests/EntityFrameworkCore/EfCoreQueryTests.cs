using Chalk.Data;
using Chalk.EntityFrameworkCore;
using Chalk.Integration.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Chalk.Integration.Tests.EntityFrameworkCore;

/// <summary>The trades as an EF Core model: the table the ADO.NET tests read, keyed by Id.</summary>
public sealed class TradesContext(DbContextOptions<TradesContext> options) : DbContext(options)
{
    public DbSet<Trade> Trades => Set<Trade>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Trade>(t =>
        {
            t.ToTable("trades");
            t.HasKey(x => x.Id);
        });
}

/// <summary>
/// LINQ through the read-only EF Core provider (design 83 level 2, D379): each query reads what LINQ to
/// objects reads over the same trades, so nothing expected is written by hand (D163).
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class EfCoreQueryTests(SharedSidecar sidecar)
{
    private static readonly IReadOnlyList<Trade> Rows = AdoNetDesk.Trades(12);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A filter, an ordering on two keys and a page read what LINQ to objects reads, written as ChalkQL pages.</summary>
    [Fact]
    public async Task A_filtered_ordered_page_reads_as_linq_to_objects()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        var query = db.Trades
            .Where(t => t.Qty > 300 && t.Symbol != "GBP")
            .OrderByDescending(t => t.Price).ThenBy(t => t.Id)
            .Skip(1).Take(3)
            .Select(t => new { t.Id, t.Symbol });
        var expected = Rows
            .Where(t => t.Qty > 300 && t.Symbol != "GBP")
            .OrderByDescending(t => t.Price).ThenBy(t => t.Id)
            .Skip(1).Take(3)
            .Select(t => new { t.Id, t.Symbol });

        Assert.Equal(expected, await query.ToListAsync(Ct));
        var sql = query.ToQueryString();
        Assert.Matches(@"OFFSET @\w+ ROWS FETCH NEXT @\w+ ROWS ONLY", sql);
        Assert.DoesNotContain(";", sql, StringComparison.Ordinal);
    }

    /// <summary>Every type the mappings have reads back as the value the row holds.</summary>
    [Fact]
    public async Task Every_mapped_type_reads_back()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        Assert.Equal(Rows, await db.Trades.OrderBy(t => t.Id).ToListAsync(Ct));
    }

    /// <summary>A captured value of each type binds as a parameter its mapping declares, and filters as in LINQ to objects.</summary>
    [Fact]
    public async Task Captured_values_bind_as_declared_parameters()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);
        var symbol = "EUR";
        var qty = 500L;
        var price = 4.25m;
        var score = 1.5;
        var live = true;
        var day = new DateOnly(2026, 12, 3);
        var at = AdoNetDesk.Open.AddMinutes(6);
        var stamped = new DateTimeOffset(AdoNetDesk.Open.AddMinutes(6), TimeSpan.Zero);
        var reference = Rows[4].Ref;

        Assert.Equal(Rows.Count(t => t.Symbol == symbol), await db.Trades.CountAsync(t => t.Symbol == symbol, Ct));
        Assert.Equal(Rows.Count(t => t.Qty >= qty), await db.Trades.CountAsync(t => t.Qty >= qty, Ct));
        Assert.Equal(Rows.Count(t => t.Price > price), await db.Trades.CountAsync(t => t.Price > price, Ct));
        Assert.Equal(Rows.Count(t => t.Score < score), await db.Trades.CountAsync(t => t.Score < score, Ct));
        Assert.Equal(Rows.Count(t => t.Live == live), await db.Trades.CountAsync(t => t.Live == live, Ct));
        Assert.Equal(Rows.Count(t => t.Day == day), await db.Trades.CountAsync(t => t.Day == day, Ct));
        Assert.Equal(Rows.Count(t => t.At > at), await db.Trades.CountAsync(t => t.At > at, Ct));
        Assert.Equal(Rows.Count(t => t.Stamped <= stamped), await db.Trades.CountAsync(t => t.Stamped <= stamped, Ct));
        Assert.Equal(1, await db.Trades.CountAsync(t => t.Ref == reference, Ct));
    }

    /// <summary>Constants are written as ChalkQL reads them: TRUE, DATE '…', TIMESTAMP '…', a DOUBLE with its exponent.</summary>
    [Fact]
    public async Task Constants_are_written_as_chalkql_literals()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        var query = db.Trades.Where(t =>
            t.Live == true
            && t.Day >= new DateOnly(2026, 12, 2)
            && t.At < new DateTime(2026, 12, 8, 9, 10, 0)
            && t.Score > 0.5
            && t.Stamped > new DateTimeOffset(2026, 12, 8, 9, 1, 0, TimeSpan.Zero));
        var expected = Rows.Where(t =>
            t.Live
            && t.Day >= new DateOnly(2026, 12, 2)
            && t.At < new DateTime(2026, 12, 8, 9, 10, 0)
            && t.Score > 0.5
            && t.Stamped > new DateTimeOffset(2026, 12, 8, 9, 1, 0, TimeSpan.Zero));

        Assert.Equal(expected.Select(t => t.Id), await query.Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
        var sql = query.ToQueryString();
        Assert.Contains("DATE '2026-12-02'", sql, StringComparison.Ordinal);
        Assert.Contains("TIMESTAMP '2026-12-08 09:10:00'", sql, StringComparison.Ordinal);
        Assert.Contains("0.5E0", sql, StringComparison.Ordinal);
    }

    /// <summary>Aggregates and grouping read as LINQ to objects.</summary>
    [Fact]
    public async Task Aggregates_and_groups_read_as_linq_to_objects()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        Assert.Equal(Rows.Count, await db.Trades.CountAsync(Ct));
        Assert.Equal(Rows.Sum(t => t.Qty), await db.Trades.SumAsync(t => t.Qty, Ct));
        Assert.Equal(Rows.Max(t => t.Price), await db.Trades.MaxAsync(t => t.Price, Ct));
        Assert.Equal(Rows.Average(t => t.Score), await db.Trades.AverageAsync(t => t.Score, Ct), 12);
        var groups = await db.Trades
            .GroupBy(t => t.Symbol)
            .Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(t => t.Qty) })
            .OrderBy(g => g.Key)
            .ToListAsync(Ct);
        Assert.Equal(
            Rows.GroupBy(t => t.Symbol).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(t => t.Qty) }).OrderBy(g => g.Key),
            groups);
    }

    /// <summary>String methods read through ChalkQL's built-ins as .NET computes them.</summary>
    [Fact]
    public async Task String_methods_read_as_dotnet_computes_them()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        await Same(db, t => t.Symbol.Contains("U"));
        await Same(db, t => t.Symbol.StartsWith("E"));
        await Same(db, t => t.Symbol.EndsWith("Y"));
        await Same(db, t => t.Symbol.ToLower() == "jpy");
        await Same(db, t => t.Symbol.ToUpper().Length == 3);
        await Same(db, t => t.Symbol.Substring(1, 2) == "BP");
        await Same(db, t => t.Symbol.Substring(2) == "R");
        await Same(db, t => t.Symbol.IndexOf("P") == 1);
        await Same(db, t => t.Symbol.Replace("E", "e") == "eUR");
        await Same(db, t => !string.IsNullOrEmpty(t.Note));
        await Same(db, t => (t.Symbol + "-" + t.Note) == "JPY-n1");
    }

    /// <summary>Date parts and date arithmetic read through ChalkQL's built-ins as .NET computes them.</summary>
    [Fact]
    public async Task Date_parts_and_arithmetic_read_as_dotnet_computes_them()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        await Same(db, t => t.Day.Day == 3);
        await Same(db, t => t.Day.Month == 12 && t.Day.Year == 2026);
        await Same(db, t => t.At.Minute > 6 && t.At.Hour == 9);
        await Same(db, t => t.At.Date == new DateTime(2026, 12, 8));
        await Same(db, t => t.At.AddMinutes(30) > new DateTime(2026, 12, 8, 9, 40, 0));
        await Same(db, t => t.At.AddDays(0.5) > new DateTime(2026, 12, 8, 21, 5, 0));
        await Same(db, t => t.Day.AddDays(1) == new DateOnly(2026, 12, 3));
    }

    /// <summary>
    /// Math and modulo read through ChalkQL's built-ins as .NET computes them. A decimal's <c>Math.Round</c> to
    /// even, .NET's default, has no ChalkQL spelling, so it is refused rather than answered otherwise (F350); the
    /// same with <see cref="MidpointRounding.AwayFromZero"/>, and a double's to even, are ChalkQL's ROUND.
    /// </summary>
    [Fact]
    public async Task Math_reads_as_dotnet_computes_it()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        await Same(db, t => Math.Abs(t.Score - 2) < 0.6);
        await Same(db, t => Math.Floor(t.Score) == 1);
        await Same(db, t => Math.Ceiling(t.Score) == 2);
        await Same(db, t => Math.Round(t.Price, 0, MidpointRounding.AwayFromZero) == 5m);
        await Same(db, t => Math.Round(t.Score) == 2);
        await Same(db, t => Math.Truncate(t.Price) == 5m);
        await Same(db, t => (int)t.Price == 5);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Trades.Where(t => Math.Round(t.Price, 0) == 5m).ToListAsync(Ct));
        await Same(db, t => Math.Pow(t.Score, 2) > 4);
        await Same(db, t => Math.Max(t.Score, 1.0) == 1.0);
        await Same(db, t => Math.Min(t.Id, 5) == t.Id);
        await Same(db, t => t.Id % 3 == 0);
    }

    /// <summary>A list binds one parameter per element (decision g), or as constants where asked.</summary>
    [Fact]
    public async Task A_list_binds_one_parameter_per_element()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);
        int[] ids = [2, 5, 7];

        Assert.Equal(ids, await db.Trades.Where(t => ids.Contains(t.Id)).Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
        Assert.Contains("IN (@ids1, @ids2, @ids3)", db.Trades.Where(t => ids.Contains(t.Id)).ToQueryString(), StringComparison.Ordinal);

        await using var constants = Context(desk, o => o.UseParameterizedCollectionMode(ParameterTranslationMode.Constant));
        Assert.Equal(ids, await constants.Trades.Where(t => ids.Contains(t.Id)).Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct));
    }

    /// <summary>Raw ChalkQL goes through FromSql and SqlQuery, and LINQ composes over it.</summary>
    [Fact]
    public async Task Raw_chalkql_composes_with_linq()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);
        var symbol = "EUR";

        var composed = await db.Trades
            .FromSql($"SELECT * FROM trades WHERE \"Symbol\" = {symbol}")
            .Where(t => t.Live)
            .Select(t => t.Id)
            .OrderBy(i => i)
            .ToListAsync(Ct);
        Assert.Equal(Rows.Where(t => t.Symbol == symbol && t.Live).Select(t => t.Id), composed);

        var qty = 900L;
        var ids = await db.Database.SqlQuery<int>($"SELECT \"Id\" AS \"Value\" FROM trades WHERE \"Qty\" >= {qty}").OrderBy(i => i).ToListAsync(Ct);
        Assert.Equal(Rows.Where(t => t.Qty >= qty).Select(t => t.Id), ids);
    }

    private sealed class Misspelt(DbContextOptions<Misspelt> options) : DbContext(options)
    {
        public DbSet<Trade> Trades => Set<Trade>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Trade>().ToTable("trades");
            modelBuilder.Entity<Trade>().Property(t => t.Symbol).HasColumnName("symbol");
        }
    }

    /// <summary>EF Core quotes every name, so a model that spells one otherwise than the catalog is told how it is spelled.</summary>
    [Fact]
    public async Task A_model_spells_its_names_as_the_catalog_does()
    {
        await using var desk = await DeskAsync();
        await using var db = new Misspelt(new DbContextOptionsBuilder<Misspelt>().UseChalk(desk.DataSource).Options);

        Assert.Equal(Rows.Count, await db.Trades.CountAsync(Ct));
        var refused = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => db.Trades.ToListAsync(Ct));

        Assert.Contains("\"symbol\" is spelled \"Symbol\"", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>Queries do not track by default (decision i), and track where asked.</summary>
    [Fact]
    public async Task Queries_do_not_track_unless_asked()
    {
        await using var desk = await DeskAsync();
        await using var db = Context(desk);

        await db.Trades.ToListAsync(Ct);
        Assert.Empty(db.ChangeTracker.Entries());
        await db.Trades.AsTracking().Where(t => t.Id < 3).ToListAsync(Ct);
        Assert.Equal(2, db.ChangeTracker.Entries().Count());
    }

    private static async Task Same(TradesContext db, System.Linq.Expressions.Expression<Func<Trade, bool>> predicate)
    {
        var expected = Rows.AsQueryable().Where(predicate).Select(t => t.Id).OrderBy(i => i).ToList();
        var actual = await db.Trades.Where(predicate).Select(t => t.Id).OrderBy(i => i).ToListAsync(Ct);
        Assert.True(expected.SequenceEqual(actual), $"{predicate}: expected [{string.Join(", ", expected)}], read [{string.Join(", ", actual)}]\n{db.Trades.Where(predicate).ToQueryString()}");
    }

    internal static TradesContext Context(AdoNetDesk desk, Action<ChalkDbContextOptionsBuilder>? chalk = null) =>
        new(new DbContextOptionsBuilder<TradesContext>().UseChalk(desk.DataSource, chalk).Options);

    private async Task<AdoNetDesk> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar, Rows);
    }
}
