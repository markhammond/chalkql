using System.Diagnostics;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.TestKit;
using DuckDB.NET.Data;

namespace Chalk.Integration.Tests;

/// <summary>
/// F331: a DuckDB query that does its work before its first chunk — here an aggregate over twenty
/// billion rows, which takes minutes — is stopped by a timeout and by the caller's own cancellation,
/// within seconds, and DuckDB stops working. The interrupt used to be registered once the query had
/// produced a result to read: a timeout waited for all of that work, and a caller who cancelled got
/// control back while DuckDB went on hashing in the background.
/// </summary>
/// <remarks>
/// In the timing collection, alone: whether DuckDB stopped is read from the process's CPU time, which
/// other test classes running beside these would spend too.
/// </remarks>
[Collection(TimingCollection.Name)]
public sealed class DuckDbInterruptTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    private const string Waits = "SELECT id FROM waits";

    [Fact]
    public async Task A_timeout_stops_a_query_still_working_toward_its_first_row()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        await using var engine = await EngineAsync(TimeSpan.FromMilliseconds(300));

        var watch = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<SourceTimeoutException>(() => ReadAsync(engine, ct));

        Assert.Equal("db", failure.SourceId);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"DuckDB was waited out: {watch.Elapsed}");
        await AssertStoppedAsync();
    }

    [Fact]
    public async Task A_caller_stops_a_query_still_working_toward_its_first_row()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(System.Threading.Timeout.InfiniteTimeSpan);
        var prepared = await engine.PrepareAsync(Waits, ct: TestContext.Current.CancellationToken);

        // The clock starts with the read, so the cancellation lands while DuckDB is working.
        using var cancelling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelling.CancelAfter(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var run = await engine.ExecuteAsync(prepared, ct: cancelling.Token);
            await foreach (var batch in run.Batches.WithCancellation(cancelling.Token))
            {
                batch.Dispose();
            }
        });

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"DuckDB was waited out: {watch.Elapsed}");
        await AssertStoppedAsync();
    }

    /// <summary>
    /// DuckDB is no longer working: over the next two seconds the process spends less than a second
    /// and a half of CPU, where an aggregate still running would spend that on each of its threads.
    /// </summary>
    private static async Task AssertStoppedAsync()
    {
        using var self = Process.GetCurrentProcess();
        var before = self.TotalProcessorTime;
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        self.Refresh();
        var spent = self.TotalProcessorTime - before;
        Assert.True(spent < TimeSpan.FromSeconds(1.5), $"DuckDB is still working: {spent.TotalSeconds:F1} s of CPU in 2 s");
    }

    private static async Task ReadAsync(ChalkEngine engine, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(Waits, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        await foreach (var batch in run.Batches.WithCancellation(ct))
        {
            batch.Dispose();
        }
    }

    private async Task<ChalkEngine> EngineAsync(TimeSpan timeout) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "duckdb-interrupt",
            Sources =
            [
                DuckDbSources.AddDuckDbSource("db", "DataSource=" + await DuckFileAsync())
                    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
                    .DiscoverTables()
                    .Build(),
            ],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions
            {
                SourceOptions = new Dictionary<string, SourceOptions> { ["db"] = new() { QueryTimeout = timeout } },
            },
        });

    /// <summary>A view DuckDB answers only after hashing twenty billion rows.</summary>
    private static async Task<string> DuckFileAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-duckdb-interrupt-{Environment.ProcessId}-{Guid.NewGuid():N}.duckdb");
        await using var connection = new DuckDBConnection("DataSource=" + path);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText =
            "CREATE VIEW waits AS SELECT CAST(sum(hash(range)) % 7 AS BIGINT) AS id FROM range(20000000000);";
        await create.ExecuteNonQueryAsync();
        return path;
    }
}
