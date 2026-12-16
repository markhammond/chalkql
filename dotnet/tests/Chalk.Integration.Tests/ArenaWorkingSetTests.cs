using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A statement run again and again on one arena falls back to the heap on every run when the arena's
/// ceiling is its peak but not its working set, and on none once the ceiling covers the working set: an
/// arena given only a generous ceiling keeps its working set and no more, with no sizing by the host.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ArenaWorkingSetTests(SharedSidecar sidecar)
{
    private sealed record Tick(long Seq, long Inst, DateTime Ts, double Px);

    private const string Buckets =
        "SELECT inst, FLOOR(ts TO MINUTE) AS b, MAX(px) AS m FROM ticks GROUP BY inst, FLOOR(ts TO MINUTE)";

    [Fact]
    public async Task Retaining_the_working_set_keeps_repeats_off_the_heap()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var start = new DateTime(2026, 10, 21);
        var source = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("ticks", (IReadOnlyList<Tick>)[.. Enumerable.Range(0, 300_000).Select(i => new Tick(i, i % 40, start.AddSeconds(i), i % 1000 / 10.0))])
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, ct);
        var prepared = await engine.PrepareAsync(Buckets);

        // An arena given only a ceiling: the working set is above the peak, the arena keeps it with its
        // margin and no more, and its repeats rent nothing from the heap.
        using var roomy = new ExecutionArena(new ArenaOptions { RetainBytes = 1L << 30 });
        Assert.Equal(0, await WarmFallbacksAsync(engine, prepared, roomy, ct));
        Assert.True(roomy.WorkingSetBytes > roomy.PeakBytes, $"working set {roomy.WorkingSetBytes}, peak {roomy.PeakBytes}");
        Assert.InRange(roomy.RetainedBytes, roomy.PeakBytes, (long)Math.Ceiling(roomy.WorkingSetBytes * 1.01));

        using var atPeak = new ExecutionArena(new ArenaOptions { RetainBytes = roomy.PeakBytes });
        Assert.True(await WarmFallbacksAsync(engine, prepared, atPeak, ct) > 0, "retaining the peak should fall back");

        using var atWorkingSet = new ExecutionArena(new ArenaOptions { RetainBytes = roomy.WorkingSetBytes });
        Assert.Equal(0, await WarmFallbacksAsync(engine, prepared, atWorkingSet, ct));
    }

    /// <summary>
    /// F332: a host running one statement again and again sees its working set fall. Over 300,000 ticks
    /// and then over 1,000, the arena's largest working set stays the first run's and it keeps that much,
    /// while the last working set falls to the second run's; the host recycles the arena, and the new one,
    /// given the same ceiling, keeps only what the smaller statement needs and rents nothing from the heap.
    /// </summary>
    [Fact]
    public async Task A_host_sees_the_working_set_fall_and_recycles_the_arena()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var start = new DateTime(2026, 10, 21);
        var source = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("ticks", (IReadOnlyList<Tick>)[.. Enumerable.Range(0, 300_000).Select(i => new Tick(i, i % 40, start.AddSeconds(i), i % 1000 / 10.0))])
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, ct);
        var prepared = await engine.PrepareAsync(
            "SELECT inst, FLOOR(ts TO MINUTE) AS b, MAX(px) AS m FROM ticks WHERE seq < ? GROUP BY inst, FLOOR(ts TO MINUTE)");

        var arena = new ExecutionArena(new ArenaOptions { RetainBytes = 1L << 30 });
        await RunAsync(engine, prepared, arena, 300_000L, ct);
        var large = arena.WorkingSetBytes;
        Assert.Equal(large, arena.LastWorkingSetBytes);

        await RunAsync(engine, prepared, arena, 1_000L, ct);
        var small = arena.LastWorkingSetBytes;
        Assert.True(small < large, $"last {small}, largest {large}");
        Assert.Equal(large, arena.WorkingSetBytes);
        var keptBefore = arena.RetainedBytes;
        Assert.True(keptBefore > small * 1.01, $"the arena keeps {keptBefore} bytes for a working set of {small}");

        // The host's attenuation: a new arena, the same ceiling, and only the smaller statement's needs kept.
        arena.Dispose();
        using var recycled = new ExecutionArena(new ArenaOptions { RetainBytes = 1L << 30 });
        await RunAsync(engine, prepared, recycled, 1_000L, ct);
        var fallen = recycled.HeapFallbackBytes;
        await RunAsync(engine, prepared, recycled, 1_000L, ct);
        Assert.Equal(0, recycled.HeapFallbackBytes - fallen);
        Assert.Equal(small, recycled.WorkingSetBytes);
        Assert.Equal(small, recycled.LastWorkingSetBytes);
        Assert.InRange(recycled.RetainedBytes, 0, (long)Math.Ceiling(small * 1.01));
        Assert.True(recycled.RetainedBytes < keptBefore, $"recycled keeps {recycled.RetainedBytes}, the old arena {keptBefore}");
    }

    private static async Task RunAsync(
        ChalkEngine engine, PreparedQuery prepared, ExecutionArena arena, long below, CancellationToken ct)
    {
        await using var execution = await engine.ExecuteAsync(prepared, [below], arena, ct);
        await foreach (var batch in execution.Batches.WithCancellation(ct))
        {
            batch.Dispose();
        }
    }

    /// <summary>The bytes the second and third runs rent from the heap, the first having warmed the arena.</summary>
    private static async Task<long> WarmFallbacksAsync(ChalkEngine engine, PreparedQuery prepared, ExecutionArena arena, CancellationToken ct)
    {
        await RunAsync(engine, prepared, arena, ct);
        var before = arena.HeapFallbackBytes;
        await RunAsync(engine, prepared, arena, ct);
        await RunAsync(engine, prepared, arena, ct);
        return arena.HeapFallbackBytes - before;
    }

    private static async Task RunAsync(ChalkEngine engine, PreparedQuery prepared, ExecutionArena arena, CancellationToken ct)
    {
        await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>?)null, arena, ct);
        await foreach (var batch in execution.Batches.WithCancellation(ct))
        {
            batch.Dispose();
        }
    }
}
