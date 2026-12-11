using Chalk.Integration.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Chalk.Integration.Tests.EntityFrameworkCore;

/// <summary>
/// The forms EF Core writes that ChalkQL did not read, or that the provider typed wrongly (F313), found by EF Core's
/// Northwind suites (design 83 §5). Each query reads what LINQ to objects reads over the same trades.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class EfCoreSqlFormsTests(SharedSidecar sidecar)
{
    private static readonly IReadOnlyList<Trade> Rows = AdoNetDesk.Trades(12);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Two <c>Take</c>s, and two <c>Skip</c>s, over the same rows: EF Core fetches <c>LEAST(a, b)</c> and skips
    /// <c>a + b</c>, which ChalkQL's <c>FETCH</c> and <c>OFFSET</c> do not read, so the provider writes the number
    /// each comes to once the parameters' values are known.
    /// </summary>
    [Fact]
    public async Task Combined_takes_and_skips_fetch_and_skip_the_rows_they_come_to()
    {
        await using var desk = await DeskAsync();
        await using var db = EfCoreQueryTests.Context(desk);
        var take = 5;
        var skip = 2;

        Assert.Equal(
            Rows.OrderBy(t => t.Id).Take(take).Take(3).Select(t => t.Id),
            await db.Trades.OrderBy(t => t.Id).Take(take).Take(3).Select(t => t.Id).ToListAsync(Ct));
        Assert.Equal(
            Rows.OrderBy(t => t.Id).Skip(skip).Skip(3).Take(4).Select(t => t.Id),
            await db.Trades.OrderBy(t => t.Id).Skip(skip).Skip(3).Take(4).Select(t => t.Id).ToListAsync(Ct));

        // A later execution with other values reads its own rows: the folded SQL is not cached.
        take = 2;
        Assert.Equal(
            Rows.OrderBy(t => t.Id).Take(take).Take(3).Select(t => t.Id),
            await db.Trades.OrderBy(t => t.Id).Take(take).Take(3).Select(t => t.Id).ToListAsync(Ct));
    }

    /// <summary>A NULL in the select list is written with its type, which ChalkQL needs.</summary>
    [Fact]
    public async Task A_null_in_the_select_list_reads_back_as_null()
    {
        await using var desk = await DeskAsync();
        await using var db = EfCoreQueryTests.Context(desk);

        var query = db.Trades.Where(t => t.Id < 4).OrderBy(t => t.Id).Select(t => new { t.Id, Missing = (string?)null });

        Assert.Equal(
            Rows.Where(t => t.Id < 4).OrderBy(t => t.Id).Select(t => new { t.Id, Missing = (string?)null }),
            await query.ToListAsync(Ct));
        Assert.Contains("CAST(NULL AS VARCHAR)", query.ToQueryString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A part of a date in a correlated comparison: the provider gives <c>EXTRACT</c>'s unit as a word that is never
    /// NULL, where EF Core had written <c>MONTH IS NULL</c>.
    /// </summary>
    [Fact]
    public async Task A_date_part_compared_in_a_sub_query_names_no_null_unit()
    {
        await using var desk = await DeskAsync();
        await using var db = EfCoreQueryTests.Context(desk);

        var query = db.Trades
            .GroupBy(t => t.Day.Month)
            .Select(g => new { Month = g.Key, Count = g.Count(), Again = db.Trades.Count(t => t.Day.Month == g.Key) })
            .OrderBy(x => x.Month);

        Assert.Equal(
            Rows.GroupBy(t => t.Day.Month).Select(g => new { Month = g.Key, Count = g.Count(), Again = g.Count() }).OrderBy(x => x.Month),
            await query.ToListAsync(Ct));
        Assert.DoesNotContain("MONTH IS NULL", query.ToQueryString(), StringComparison.Ordinal);
    }

    /// <summary>One timestamp minus another reads back as the <c>TimeSpan</c> between them.</summary>
    [Fact]
    public async Task One_timestamp_minus_another_reads_back_as_a_time_span()
    {
        await using var desk = await DeskAsync();
        await using var db = EfCoreQueryTests.Context(desk);
        var since = new DateTime(2026, 1, 1);

        var query = db.Trades.OrderBy(t => t.Id).Select(t => new { t.Id, Elapsed = t.At - since });

        Assert.Equal(
            Rows.OrderBy(t => t.Id).Select(t => new { t.Id, Elapsed = t.At - since }),
            await query.ToListAsync(Ct));
        Assert.Contains("DAY TO SECOND", query.ToQueryString(), StringComparison.Ordinal);
    }

    private async Task<AdoNetDesk> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return await AdoNetDesk.CreateAsync(sidecar, Rows);
    }
}
