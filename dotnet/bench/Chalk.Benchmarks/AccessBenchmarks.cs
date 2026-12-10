using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Chalk.Benchmarks;

/// <summary>
/// One query through each way into ChalkQL (design 83): ChalkQL's own API, which hands back Arrow batches and
/// makes no object; the ADO.NET reader, mapping each row to a record with its typed getters; Dapper over it; and
/// EF Core, by LINQ, by a compiled query, and on a pooled context. Every way but the first makes the same records,
/// so the difference between them is what each layer costs, and the difference from the first is what objects cost.
/// Run with <c>--access</c>; the README's second table is this one.
/// </summary>
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByParams)]
[MemoryDiagnoser]
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class AccessBenchmarks
{
    private const int Total = 2000;

    private const string Sql =
        "SELECT Id, Symbol, Qty, Price, Score, Live, Day, At, Stamped, Ref, Note, Desk FROM trades WHERE Qty > @q ORDER BY Id";

    private static readonly Func<TradesContext, long, IAsyncEnumerable<Trade>> Compiled =
        EF.CompileAsyncQuery<TradesContext, long, Trade>((db, q) => db.Trades.Where(t => t.Qty > q).OrderBy(t => t.Id));

    private SidecarFixture _sidecar = null!;
    private ChalkEngine _engine = null!;
    private ChalkDataSource _dataSource = null!;
    private ChalkConnection _connection = null!;
    private PreparedQuery _prepared = null!;
    private TradesContext _context = null!;
    private PooledDbContextFactory<TradesContext> _pool = null!;
    private long _q;

    /// <summary>The rows the query returns, of the 2,000 it reads.</summary>
    [Params(10, 1000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _sidecar = await SidecarFixture.StartAsync();
        if (!_sidecar.IsAvailable)
        {
            throw new InvalidOperationException(_sidecar.SkipReason);
        }

        var source = new PocoSourceBuilder("desk").AddTable("trades", Trades(), t => t.UniqueKey(x => x.Id)).Build();
        // The execution options the indicative numbers use: pooled output, so a batch's buffers go back to the pool
        // when it is disposed, which ChalkQL's own path and the ADO.NET reader both do as they move past it.
        _engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            Sources = [source],
            Planner = _sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { BatchSize = 4096, OutputMemory = OutputMemory.Pooled },
        });
        _dataSource = _engine.AsDataSource();
        _connection = await _dataSource.OpenConnectionAsync();
        _prepared = await _engine.PrepareAsync(Sql.Replace("@q", "?", StringComparison.Ordinal));
        var options = new DbContextOptionsBuilder<TradesContext>().UseChalk(_dataSource).Options;
        _context = new TradesContext(options);
        _pool = new PooledDbContextFactory<TradesContext>(options);
        _q = (Total - Rows) * 100L;
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
        await _dataSource.DisposeAsync();
        await _engine.DisposeAsync();
        await _sidecar.DisposeAsync();
    }

    [Benchmark(Baseline = true, Description = "ChalkQL, Arrow batches")]
    public async Task<int> Native()
    {
        var read = 0;
        await using var execution = await _engine.ExecuteAsync(_prepared, [_q]);
        await foreach (var batch in execution.Batches)
        {
            read += batch.Length;
            batch.Dispose();
        }

        return read;
    }

    [Benchmark(Description = "ADO.NET reader, typed getters")]
    public async Task<int> AdoNet()
    {
        var trades = new List<Trade>();
        await using var command = new ChalkCommand(Sql, _connection);
        command.Parameters.AddWithValue("q", _q);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            trades.Add(new Trade(
                reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.GetDecimal(3), reader.GetDouble(4),
                reader.GetBoolean(5), reader.GetFieldValue<DateOnly>(6), reader.GetDateTime(7),
                reader.GetFieldValue<DateTimeOffset>(8), reader.GetGuid(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11)));
        }

        return trades.Count;
    }

    [Benchmark(Description = "Dapper")]
    public async Task<int> Dapper() => (await _connection.QueryAsync<Trade>(Sql, new { q = _q })).AsList().Count;

    [Benchmark(Description = "EF Core, LINQ")]
    public async Task<int> EfCoreLinq() => (await _context.Trades.Where(t => t.Qty > _q).OrderBy(t => t.Id).ToListAsync()).Count;

    [Benchmark(Description = "EF Core, compiled query")]
    public async Task<int> EfCoreCompiled()
    {
        var read = 0;
        await foreach (var _ in Compiled(_context, _q))
        {
            read++;
        }

        return read;
    }

    [Benchmark(Description = "EF Core, LINQ on a pooled context")]
    public async Task<int> EfCorePooled()
    {
        await using var db = await _pool.CreateDbContextAsync();
        return (await db.Trades.Where(t => t.Qty > _q).OrderBy(t => t.Id).ToListAsync()).Count;
    }

    private static IReadOnlyList<Trade> Trades() =>
        [.. Enumerable.Range(1, Total).Select(i => new Trade(
            Id: i,
            Symbol: (i % 3) switch { 0 => "EUR", 1 => "JPY", _ => "GBP" },
            Qty: i * 100L,
            Price: 1.25m + i,
            Score: i / 4.0,
            Live: i % 2 == 0,
            Day: new DateOnly(2026, 12, 1).AddDays(i % 5),
            At: new DateTime(2026, 12, 8, 9, 0, 0).AddMinutes(i),
            Stamped: new DateTimeOffset(new DateTime(2026, 12, 8, 9, 0, 0).AddMinutes(i), TimeSpan.Zero),
            Ref: new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)i]),
            Note: i % 4 == 0 ? null : "n" + i,
            Desk: i % 2))];

    /// <summary>A trade of twelve columns, one of each type a host commonly reads.</summary>
    public sealed record Trade(
        int Id, string Symbol, long Qty, decimal Price, double Score, bool Live, DateOnly Day, DateTime At,
        DateTimeOffset Stamped, Guid Ref, string? Note, int Desk);

    /// <summary>The trades as an EF Core model.</summary>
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
}
