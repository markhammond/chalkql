using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Dapper;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// Dapper over ChalkQL's data source (design 83 §5, D379), as hosts use it: rows mapped to records,
/// an anonymous object's members as parameters, a list Dapper expands itself, over in-process tables,
/// over a database, and under an access policy.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetDapperTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The columns a Dapper query maps, by name, regardless of case.</summary>
    public sealed record Line(int Id, string Symbol, long Qty, decimal Price, DateOnly Day, DateTime At);

    /// <summary>Rows map to a record, from an anonymous object's parameters, over in-process tables.</summary>
    [Fact]
    public async Task Dapper_maps_rows_over_in_process_tables()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = await desk.DataSource.OpenConnectionAsync(Ct);

        var lines = (await connection.QueryAsync<Line>(
            "SELECT Id, Symbol, Qty, Price, Day, At FROM trades WHERE Symbol = @symbol AND Id > @after ORDER BY Id",
            new { symbol = "JPY", after = 3 })).ToList();

        Assert.Equal([4, 7, 10], lines.Select(l => l.Id));
        Assert.Equal(new Line(4, "JPY", 400, 5.25m, new DateOnly(2026, 12, 5), AdoNetDesk.Open.AddMinutes(4)), lines[0]);
    }

    /// <summary>Dapper expands a list parameter itself, into a placeholder per element, which ChalkQL binds.</summary>
    [Fact]
    public async Task Dapper_expands_a_list_and_ChalkQL_binds_it()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();

        var ids = connection.Query<int>(
            "SELECT Id FROM trades WHERE Id IN @ids ORDER BY Id", new { ids = new[] { 9, 2, 5 } }).ToList();
        var count = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM trades WHERE Symbol IN @symbols", new { symbols = new List<string> { "EUR", "GBP" } });

        Assert.Equal([2, 5, 9], ids);
        Assert.Equal(8L, count);
    }

    /// <summary>
    /// Dapper sets <c>DbType.DateTime</c> on every <see cref="DateTime"/>, which declares nothing, so a
    /// wall-clock value compares with a <c>TIMESTAMP</c> as the column types it.
    /// </summary>
    [Fact]
    public async Task Dapper_DateTime_parameters_are_typed_from_the_column()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();

        var count = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM trades WHERE At >= @since AND Price < @below",
            new { since = AdoNetDesk.Open.AddMinutes(6), below = 10m });

        Assert.Equal(3L, count);
    }

    /// <summary>Dapper over a SQLite table behind ChalkQL.</summary>
    [Fact]
    public async Task Dapper_maps_rows_over_a_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (source, keepAlive) = AdoNetDatabaseTests.Sqlite();
        await using var _ = keepAlive;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();

        var fills = (await connection.QueryAsync<(long Id, string Symbol)>(
            "SELECT id, symbol FROM fills WHERE qty > @qty ORDER BY id", new { qty = 350 })).ToList();

        Assert.Equal([(4L, "JPY"), (5L, "GBP"), (6L, "EUR")], fills);
    }

    /// <summary>Dapper under an access policy: the connection's context decides the rows.</summary>
    [Fact]
    public async Task Dapper_reads_under_an_access_policy()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        await using var connection = entitled.OpenConnection();

        connection.Context = RequestContext.Empty.With("desk", 1);
        var odd = connection.Query<int>("SELECT Id FROM trades WHERE Symbol = @s ORDER BY Id", new { s = "EUR" }).ToList();
        connection.Context = RequestContext.Empty.With("desk", 0);
        var even = connection.Query<int>("SELECT Id FROM trades WHERE Symbol = @s ORDER BY Id", new { s = "EUR" }).ToList();

        Assert.Equal([3, 9], odd);
        Assert.Equal([6, 12], even);
        Assert.Equal(1, entitled.CachedStatements);
    }
}
