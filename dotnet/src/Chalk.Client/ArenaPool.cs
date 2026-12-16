using System.Collections.Concurrent;
using Chalk.Sources;

namespace Chalk.Client;

/// <summary>
/// A bounded pool of <see cref="ExecutionArena"/>s: one is rented per execution that does not bring
/// its own (<c>docs/design/08-execution-arena.md</c> §2.1). The engine has one, built from
/// <c>ExecutionOptions.Arena</c> and <c>ExecutionOptions.ArenaPoolSize</c> and reachable as
/// <c>ChalkEngine.Arenas</c>; a host may build its own and pass it to an execution, which is how one
/// workload's warm memory is kept apart from another's (D258).
/// </summary>
/// <remarks>
/// <para>
/// An execution beyond <see cref="Capacity"/> gets a transient arena — correct, but cold, so it pays
/// for its scratch once — and that arena is disposed rather than pooled when it finishes. The worst
/// case a pool can retain is therefore <see cref="WorstCaseBytes"/>, which is what the engine's
/// startup line reports for its own.
/// </para>
/// <para>
/// Retention, trimming and <see cref="ArenaOptions.MaxBytes"/> are per pool by construction: every
/// arena a pool hands out is one it made from its own <see cref="Options"/>, and no arena is ever
/// shared between pools.
/// </para>
/// <para>
/// An idle arena keeps its working set for as long as it stays idle. <see cref="TrimIdle"/> releases the
/// ones idle longer than the host chooses; when to call it — a timer, memory pressure, never — is the
/// host's decision, and nothing runs unless it does.
/// </para>
/// <para>
/// A pool is safe to rent from concurrently. <see cref="Dispose"/> releases every idle arena and
/// marks the pool closed; an arena still serving an execution is <em>not</em> torn out from under it
/// — it is disposed when that execution hands it back. Under <c>OutputMemory.Pooled</c> the batches
/// a host holds are arena memory, so a pool must outlive the batches taken from it, exactly as a
/// single arena must.
/// </para>
/// </remarks>
public sealed class ArenaPool : IDisposable
{
    /// <summary>The idle arenas, each with the timestamp of its return, which is what <see cref="TrimIdle"/> ages.</summary>
    private readonly ConcurrentBag<IdleArena> _idle = [];

    /// <summary>
    /// Every arena this pool made and kept — the idle ones and the ones out on an execution — so that
    /// <see cref="RetainedBytes"/> can answer for the pool rather than for the part of it that
    /// happens to be idle. Bounded by <see cref="Capacity"/>; transient arenas are not in it. Changed
    /// only when an arena is made or trimmed, under its own lock, so a warm rent never takes it.
    /// </summary>
    private readonly List<ExecutionArena> _made = [];

    private int _pooled;
    private volatile bool _disposed;

    /// <summary>
    /// A pool of at most <paramref name="capacity"/> arenas, each built with
    /// <paramref name="options"/>.
    /// </summary>
    /// <param name="options">How every arena this pool makes is sized and bounded.</param>
    /// <param name="capacity">
    /// How many arenas to keep warm. Values below one are treated as one; an execution beyond this
    /// many at once gets a transient arena that is disposed when it finishes.
    /// </param>
    /// <param name="name">
    /// What to call this pool in statistics and logs. Null — the default, and what the engine's own
    /// pool uses — leaves <c>ExecutionStats.ArenaPoolName</c> unset. It names nothing else: two pools
    /// with the same name are still two pools.
    /// </param>
    public ArenaPool(ArenaOptions options, int capacity, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        Capacity = Math.Max(1, capacity);
        Name = name;
    }

    /// <summary>What this pool is called in statistics and logs, or null for an unnamed one.</summary>
    public string? Name { get; }

    /// <summary>The options every arena this pool makes is built with.</summary>
    public ArenaOptions Options { get; }

    /// <summary>How many arenas the pool will keep warm.</summary>
    public int Capacity { get; }

    /// <summary>
    /// The clock <see cref="TrimIdle"/> ages idle arenas by. <see cref="TimeProvider.System"/> by
    /// default; the engine's own pool takes <c>ExecutionOptions.TimeProvider</c>.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Arenas currently idle in the pool. For tests and diagnostics.</summary>
    public int IdleCount => _idle.Count;

    /// <summary>
    /// The most this pool can hold between executions: <see cref="Capacity"/> arenas each keeping
    /// <see cref="ArenaOptions.RetainBytes"/>. A ceiling, not a measurement —
    /// <see cref="RetainedBytes"/> is what it is actually holding.
    /// </summary>
    public long WorstCaseBytes => Capacity * Options.RetainBytes;

    /// <summary>
    /// What this pool's arenas are holding right now, idle or out on an execution. Zero for a pool
    /// that has never served one, and never more than <see cref="WorstCaseBytes"/> once every
    /// execution has ended and trimmed.
    /// </summary>
    public long RetainedBytes
    {
        get
        {
            long total = 0;
            lock (_made)
            {
                foreach (var arena in _made)
                {
                    total += arena.RetainedBytes;
                }
            }

            return total;
        }
    }

    /// <summary>An arena for one execution, plus whether the caller must dispose it when finished.</summary>
    internal (ExecutionArena Arena, bool Transient) Rent()
    {
        if (_idle.TryTake(out var warm))
        {
            return (warm.Arena, false);
        }

        // A pool that has never been full still creates pooled arenas; past that, transient ones,
        // so a burst of concurrency costs memory only while it lasts.
        if (Interlocked.Increment(ref _pooled) <= Capacity)
        {
            var arena = new ExecutionArena(Options);
            lock (_made)
            {
                _made.Add(arena);
            }

            return (arena, false);
        }

        Interlocked.Decrement(ref _pooled);
        return (new ExecutionArena(Options), true);
    }

    /// <summary>Offers a finished arena back. Trimming has already happened in <c>EndExecution</c>.</summary>
    internal void Return(ExecutionArena arena, bool transient)
    {
        if (transient || _disposed)
        {
            // A pool disposed while this execution was running does not take its arena back: the
            // execution kept it alive to the end, and it is released here rather than refused there.
            arena.Dispose();
            return;
        }

        Keep(new IdleArena(arena, TimeProvider.GetTimestamp()));
    }

    /// <summary>
    /// Releases every idle arena that has been idle for at least <paramref name="olderThan"/>, and
    /// returns the bytes they were keeping. An arena serving an execution is never touched: only idle
    /// arenas are considered, and each is taken out of the pool before it is looked at, so no execution
    /// can rent it meanwhile. The next execution after a trim gets a new arena, cold, which keeps its
    /// working set again from then on.
    /// </summary>
    /// <param name="olderThan">
    /// How long an arena must have been idle to be released. <see cref="TimeSpan.Zero"/> releases every
    /// idle arena.
    /// </param>
    /// <returns>The bytes the released arenas were keeping; zero when none were old enough.</returns>
    /// <remarks>
    /// The pool runs nothing by itself: a host calls this when it chooses — from a timer, when memory
    /// is short, or never — so a pool that is never trimmed pays one timestamp per execution and
    /// allocates nothing. While a trim looks at the idle arenas, an execution that starts finds none idle
    /// and gets a new one, as if the pool were busy.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="olderThan"/> is negative.</exception>
    public long TrimIdle(TimeSpan olderThan)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(olderThan, TimeSpan.Zero);
        var now = TimeProvider.GetTimestamp();
        long released = 0;
        List<IdleArena>? kept = null;
        while (_idle.TryTake(out var idle))
        {
            if (TimeProvider.GetElapsedTime(idle.ReturnedAt, now) < olderThan)
            {
                (kept ??= []).Add(idle);
                continue;
            }

            released += idle.Arena.RetainedBytes;
            lock (_made)
            {
                _made.Remove(idle.Arena);
            }

            Interlocked.Decrement(ref _pooled);
            idle.Arena.Dispose();
        }

        if (kept is not null)
        {
            foreach (var idle in kept)
            {
                Keep(idle);
            }
        }

        return released;
    }

    /// <summary>
    /// Releases every idle arena and closes the pool. An arena still serving an execution is left
    /// alone and disposed when that execution returns it, so disposing a pool never pulls memory out
    /// from under a running query; a host that holds pooled output batches must still dispose those
    /// before the pool that backs them.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;

        // The other half of Keep's handshake: the flag is set before the pool is emptied, with a full
        // fence between, so an arena put back concurrently is released by one side or the other.
        Interlocked.MemoryBarrier();
        ReleaseIdle();
    }

    /// <summary>
    /// Puts an idle arena back, or releases it if the pool has been disposed meanwhile. A plain check
    /// of the flag before the add is not enough: <see cref="Dispose"/> could set it and empty the pool
    /// between the check and the add, leaving the arena idle in a closed pool, never disposed. So the
    /// arena goes in first and the flag is read after, with a full fence between; <see cref="Dispose"/>
    /// does the opposite, also fenced. Whichever comes second sees the other: either
    /// <see cref="Dispose"/> empties the pool after this arena is in it, or this reads the flag set and
    /// empties the pool itself. Each arena is taken out once, so none is disposed twice.
    /// </summary>
    private void Keep(IdleArena idle)
    {
        _idle.Add(idle);
        Interlocked.MemoryBarrier();
        if (_disposed)
        {
            ReleaseIdle();
        }
    }

    /// <summary>Disposes every arena idle in the pool.</summary>
    private void ReleaseIdle()
    {
        while (_idle.TryTake(out var idle))
        {
            idle.Arena.Dispose();
        }
    }

    /// <summary>An idle arena and when it came back.</summary>
    private readonly record struct IdleArena(ExecutionArena Arena, long ReturnedAt);
}
