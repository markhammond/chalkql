using Apache.Arrow;
using Chalk.Client;
using Chalk.Sources;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A host's own <see cref="ArenaPool"/> (D258, <c>docs/design/08-execution-arena.md</c> §2.1): an
/// execution may run on it instead of on the engine's, which is how one workload's warm memory is
/// kept apart from another's.
/// </summary>
public sealed class ArenaPoolTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    private const string Statement =
        "SELECT symbol, ts, \"close\" FROM bars WHERE volume > 5000 ORDER BY symbol, ts";

    /// <summary>
    /// A bare <c>null</c> would be ambiguous between the list and the dictionary overload, exactly as
    /// it is for the arena ones; the statement takes no parameters either way.
    /// </summary>
    private static readonly IReadOnlyList<object?> NoParameters = [];

    [Fact]
    public async Task An_execution_over_a_host_pool_rents_from_it_and_gives_the_arena_back()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 2, name: "reports");

        Assert.Equal(0, pool.IdleCount);
        Assert.Equal(0, pool.RetainedBytes);
        Assert.Equal(2 * (64L << 20), pool.WorstCaseBytes);

        var rows = await DrainAsync(engine, prepared, pool);

        Assert.True(rows > 0);

        // The arena came back: idle again, nothing outstanding, and warm.
        Assert.Equal(1, pool.IdleCount);
        Assert.True(
            pool.RetainedBytes > 0,
            "an arena that has served an execution should be holding something warm.");
        Assert.True(
            pool.RetainedBytes <= pool.WorstCaseBytes,
            $"the pool holds {pool.RetainedBytes} bytes against a worst case of {pool.WorstCaseBytes}.");
    }

    /// <summary>The pool's name travels into the execution's counters, and the engine's own has none.</summary>
    [Fact]
    public async Task The_pool_s_name_is_in_the_execution_s_statistics()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 1, name: "reports");

        Assert.Equal("reports", await PoolNameAsync(engine, prepared, pool));
        Assert.Null(await PoolNameAsync(engine, prepared, pool: null));

        // The engine's own pool is the one an execution without a pool runs on, and it is unnamed.
        Assert.Null(engine.Arenas.Name);
        Assert.Equal(engine.Arenas.Capacity * engine.Arenas.Options.RetainBytes, engine.Arenas.WorstCaseBytes);
    }

    /// <summary>
    /// Capacity is a count of arenas kept warm, not a limit on concurrency: the execution beyond it
    /// gets a transient arena of its own, which is disposed rather than pooled when it finishes.
    /// </summary>
    [Fact]
    public async Task A_second_execution_over_a_pool_of_capacity_one_gets_a_transient_arena()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 1, name: "one");

        var first = await engine.ExecuteAsync(prepared, NoParameters, pool);
        var second = await engine.ExecuteAsync(prepared, NoParameters, pool);
        try
        {
            var a = DrainAsync(first);
            var b = DrainAsync(second);
            var counts = await Task.WhenAll(a, b);

            Assert.Equal(counts[0], counts[1]);
            Assert.True(counts[0] > 0);
        }
        finally
        {
            await second.DisposeAsync();
            await first.DisposeAsync();
        }

        // Only the pooled one comes back; the transient one was disposed where it was used.
        Assert.Equal(1, pool.IdleCount);
    }

    /// <summary>
    /// The isolation claim: what a host's pool keeps warm is the host's pool's, and the engine's own
    /// is untouched by an execution that ran on the host's.
    /// </summary>
    [Fact]
    public async Task A_host_pool_keeps_its_own_memory_warm_and_leaves_the_engine_s_alone()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 1, name: "isolated");

        Assert.Equal(0, engine.Arenas.RetainedBytes);

        await DrainAsync(engine, prepared, pool);
        var afterFirst = pool.RetainedBytes;
        await DrainAsync(engine, prepared, pool);

        Assert.True(afterFirst > 0, "the first execution should have left the pool warm.");
        Assert.True(
            pool.RetainedBytes > 0,
            "a second execution of the same statement should leave the pool warm too.");

        // Nothing of this ran on the engine's pool, so the engine's pool holds nothing.
        Assert.Equal(0, engine.Arenas.IdleCount);
        Assert.Equal(0, engine.Arenas.RetainedBytes);
    }

    /// <summary>
    /// Disposing a pool while an execution is running on one of its arenas is deferred, not refused:
    /// the execution keeps its arena to the end and the pool releases it when it comes back, so a
    /// host can never pull memory out from under a running query.
    /// </summary>
    [Fact]
    public async Task A_pool_disposed_mid_execution_releases_the_arena_when_the_execution_ends()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        var pool = new ArenaPool(new ArenaOptions(), capacity: 1, name: "closing");

        await using var execution = await engine.ExecuteAsync(prepared, NoParameters, pool);
        long rows = 0;
        var disposed = false;
        await foreach (var batch in execution.Batches)
        {
            rows += batch.Length;
            batch.Dispose();
            if (!disposed)
            {
                // Mid-flight: the arena serving this execution is not taken away.
                pool.Dispose();
                disposed = true;
            }
        }

        Assert.True(rows > 0);
        Assert.Equal(0, pool.IdleCount);
        Assert.Equal(0, pool.RetainedBytes);
    }

    /// <summary>
    /// F333: an arena idle for less than the host's threshold is kept, and once idle for longer it is
    /// released, with the bytes it was keeping. Its place in the pool goes with it: the next execution
    /// gets a new pooled arena, cold, which comes back to the pool rather than being disposed as a
    /// transient one would be.
    /// </summary>
    [Fact]
    public async Task An_arena_idle_long_enough_is_released_and_its_place_is_reused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        var clock = new ManualClock();
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 1, name: "ageing") { TimeProvider = clock };

        var rows = await DrainAsync(engine, prepared, pool);
        var kept = pool.RetainedBytes;
        Assert.True(kept > 0, "the arena should come back warm.");

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(0, pool.TrimIdle(TimeSpan.FromMinutes(5)));
        Assert.Equal(1, pool.IdleCount);
        Assert.Equal(kept, pool.RetainedBytes);

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(kept, pool.TrimIdle(TimeSpan.FromMinutes(5)));
        Assert.Equal(0, pool.IdleCount);
        Assert.Equal(0, pool.RetainedBytes);

        Assert.Equal(rows, await DrainAsync(engine, prepared, pool));
        Assert.Equal(1, pool.IdleCount);
        Assert.True(pool.RetainedBytes > 0, "the new arena should keep its working set again.");
    }

    /// <summary>
    /// An arena out on an execution is never trimmed, however old the threshold allows: trimming takes
    /// only idle arenas, so the execution finishes on the arena it started with, and the arena is
    /// trimmed once it has come back.
    /// </summary>
    [Fact]
    public async Task An_arena_serving_an_execution_is_never_trimmed()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 1, name: "busy");
        var expected = await DrainAsync(engine, prepared, pool: null);

        long rows = 0;
        var trimmed = -1L;
        await using (var execution = await engine.ExecuteAsync(prepared, NoParameters, pool))
        {
            await foreach (var batch in execution.Batches)
            {
                rows += batch.Length;
                batch.Dispose();
                if (trimmed < 0)
                {
                    trimmed = pool.TrimIdle(TimeSpan.Zero);
                }
            }
        }

        Assert.Equal(0, trimmed);
        Assert.Equal(expected, rows);
        Assert.Equal(1, pool.IdleCount);
        Assert.True(pool.TrimIdle(TimeSpan.Zero) > 0, "the arena should be trimmed once it is idle.");
    }

    /// <summary>
    /// The engine's own pool, <c>ChalkEngine.Arenas</c>, ages its arenas by the engine's
    /// <c>ExecutionOptions.TimeProvider</c>, so a host trims the default arenas exactly as its own.
    /// </summary>
    [Fact]
    public async Task The_engine_s_own_pool_ages_its_arenas_by_the_engine_s_clock()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        var clock = new ManualClock();
        await using var engine = await CreateEngineAsync(clock);
        var prepared = await engine.PrepareAsync(Statement);

        var rows = await DrainAsync(engine, prepared, pool: null);
        var kept = engine.Arenas.RetainedBytes;
        Assert.True(kept > 0, "the engine's arena should come back warm.");
        Assert.Equal(0, engine.Arenas.TrimIdle(TimeSpan.FromMinutes(5)));

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(kept, engine.Arenas.TrimIdle(TimeSpan.FromMinutes(5)));
        Assert.Equal(0, engine.Arenas.RetainedBytes);

        Assert.Equal(rows, await DrainAsync(engine, prepared, pool: null));
        Assert.True(engine.Arenas.RetainedBytes > 0);
    }

    /// <summary>
    /// Trimming every idle arena in a loop while executions run concurrently over the same pool: every
    /// execution still reads every row, since none ever loses the arena it is running on.
    /// </summary>
    [Fact]
    public async Task Trimming_while_executions_run_never_disturbs_one()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(Statement);
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 2, name: "churn");
        var expected = await DrainAsync(engine, prepared, pool);

        using var stop = new CancellationTokenSource();
        var trimming = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                pool.TrimIdle(TimeSpan.Zero);
                await Task.Yield();
            }
        });

        var runs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            var counts = new List<long>();
            for (var i = 0; i < 3; i++)
            {
                counts.Add(await DrainAsync(engine, prepared, pool));
            }

            return counts;
        })));
        await stop.CancelAsync();
        await trimming;

        Assert.All(runs.SelectMany(r => r), count => Assert.Equal(expected, count));
    }

    /// <summary>
    /// What keeping an arena's age costs an execution that never trims: a timestamp on return, and
    /// no allocation. A warm rent and return allocate nothing at all.
    /// </summary>
    [Fact]
    public void A_warm_rent_and_return_allocate_nothing()
    {
        using var pool = new ArenaPool(new ArenaOptions(), capacity: 1);
        for (var i = 0; i < 16; i++)
        {
            var (arena, transient) = pool.Rent();
            pool.Return(arena, transient);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            var (arena, transient) = pool.Rent();
            pool.Return(arena, transient);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Trimming_refuses_a_negative_age_and_a_disposed_pool_releases_nothing()
    {
        var pool = new ArenaPool(new ArenaOptions(), capacity: 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.TrimIdle(TimeSpan.FromSeconds(-1)));
        pool.Dispose();
        Assert.Equal(0, pool.TrimIdle(TimeSpan.Zero));
    }

    /// <summary>A clock that moves only when told, so an arena's age is exact.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// An execution handing its arena back as the pool is disposed: whichever comes first, the arena is
    /// released, never left idle in a closed pool where nothing would ever dispose it.
    /// </summary>
    [Fact]
    public void A_return_racing_the_pool_s_dispose_leaves_no_arena_idle()
    {
        var leftIdle = LeftIdleAfterDispose(20_000, () =>
        {
            var pool = new ArenaPool(new ArenaOptions(), capacity: 1);
            var (arena, transient) = pool.Rent();
            return (pool, () => pool.Return(arena, transient));
        });

        Assert.Equal(0, leftIdle);
    }

    /// <summary>
    /// A trim putting back an arena too young to release, as the pool is disposed: the arena is
    /// released, not put back into a closed pool.
    /// </summary>
    [Fact]
    public void A_trim_racing_the_pool_s_dispose_leaves_no_arena_idle()
    {
        var leftIdle = LeftIdleAfterDispose(20_000, () =>
        {
            var pool = new ArenaPool(new ArenaOptions(), capacity: 1) { TimeProvider = new ManualClock() };
            var (arena, transient) = pool.Rent();
            pool.Return(arena, transient);
            return (pool, () => pool.TrimIdle(TimeSpan.FromMinutes(1)));
        });

        Assert.Equal(0, leftIdle);
    }

    /// <summary>
    /// Runs <paramref name="rounds"/> races, each between disposing a new pool and the operation
    /// <paramref name="arrange"/> sets up on it, released together on two threads; counts the rounds
    /// that left an arena idle in the disposed pool.
    /// </summary>
    private static int LeftIdleAfterDispose(int rounds, Func<(ArenaPool Pool, Action Race)> arrange)
    {
        using var start = new Barrier(2);
        using var done = new Barrier(2);
        Action? race = null;
        var racer = new Thread(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                start.SignalAndWait();
                race!();
                done.SignalAndWait();
            }
        });
        racer.Start();

        var leftIdle = 0;
        for (var i = 0; i < rounds; i++)
        {
            var (pool, next) = arrange();
            race = next;
            start.SignalAndWait();
            pool.Dispose();
            done.SignalAndWait();
            if (pool.IdleCount != 0)
            {
                leftIdle++;
            }
        }

        racer.Join();
        return leftIdle;
    }

    [Fact]
    public void A_pool_of_zero_capacity_still_keeps_one_arena()
    {
        using var pool = new ArenaPool(new ArenaOptions { RetainBytes = 1024 }, capacity: 0);

        Assert.Equal(1, pool.Capacity);
        Assert.Equal(1024, pool.WorstCaseBytes);
        Assert.Null(pool.Name);
    }

    private async Task<ChalkEngine> CreateEngineAsync(TimeProvider? clock = null) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = CorpusFixture.ContextId,
            Functions = CorpusFunctions.Register,
            Sources = CorpusFixture.Shared.Sources,
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { BatchSize = 4096, TimeProvider = clock ?? TimeProvider.System },
        });

    private static async Task<long> DrainAsync(
        ChalkEngine engine, PreparedQuery prepared, ArenaPool? pool)
    {
        await using var execution = pool is null
            ? await engine.ExecuteAsync(prepared)
            : await engine.ExecuteAsync(prepared, NoParameters, pool);
        return await DrainAsync(execution);
    }

    private static async Task<string?> PoolNameAsync(
        ChalkEngine engine, PreparedQuery prepared, ArenaPool? pool)
    {
        await using var execution = pool is null
            ? await engine.ExecuteAsync(prepared)
            : await engine.ExecuteAsync(prepared, NoParameters, pool);
        await DrainAsync(execution);
        return execution.Stats.ArenaPoolName;
    }

    private static async Task<long> DrainAsync(QueryExecution execution)
    {
        long rows = 0;
        await foreach (var batch in execution.Batches)
        {
            rows += batch.Length;
            batch.Dispose();
        }

        return rows;
    }
}
