#pragma warning disable CHALK003
using Chalk.Client;
using Chalk.Incremental;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A view's waits and its stream (D381). <see cref="StandingView{TKey, TRow}.WhenMovedAsync"/> completes
/// once the view stands past a stamp, whoever moved it, and updates nothing;
/// <see cref="StandingView{TKey, TRow}.WhenBehindAsync"/> completes once the engine has published a version
/// the view does not hold. <see cref="ViewStreams.UpdatesAsync"/>, an extension built on the two, gives
/// the view's stamp each time it moves, updating it as the reader asks. An update nobody waits on pays
/// nothing for any of it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ViewStreamTests(SharedSidecar sidecar)
{
    private const string BySeq = "SELECT seq AS k, px AS v FROM marks";

    private static readonly DateTime Open = new(2026, 12, 9, 9, 0, 0);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private sealed record Mark(long Seq, long Px, DateTime Ts);

    private sealed record Note(long Id, string Body);

    private struct RowKey
    {
        public long K;
    }

    private struct RowValue
    {
        public long V;
    }

    /// <summary>
    /// The stream gives where the view stands, then each later stamp once, updating the view as the engine
    /// publishes; a drain after each stamp gives the reader each change.
    /// </summary>
    [Theory]
    [InlineData(ViewMaintenance.Recompute)]
    [InlineData(ViewMaintenance.Incremental)]
    public async Task The_stream_gives_each_stamp_once(ViewMaintenance maintenance)
    {
        var (engine, marks, notes) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(maintenance), Ct);
        var sink = new Sink();
        var cursor = ViewCursor.Start;
        await using var stamps = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.True(await stamps.MoveNextAsync());
        Assert.Equal(new ViewStamp(1, 0), stamps.Current);
        view.Drain(ref cursor, sink);

        var next = stamps.MoveNextAsync();
        await Task.Delay(100, Ct);
        Assert.False(next.IsCompleted);
        await engine.RefreshAsync(r => r.Version(10).Append(marks, [new Mark(3, 30, Open)]), Ct);
        Assert.True(await next.AsTask().WaitAsync(Patience, Ct));
        Assert.Equal(new ViewStamp(10, 0), stamps.Current);
        view.Drain(ref cursor, sink);

        // A refresh of a table the view does not read moves its stamp too, and the drain sends a commit alone.
        await engine.RefreshAsync(r => r.Version(11).Append(notes, [new Note(2, "b")]), Ct);
        Assert.True(await stamps.MoveNextAsync().AsTask().WaitAsync(Patience, Ct));
        Assert.Equal(new ViewStamp(11, 0), stamps.Current);
        view.Drain(ref cursor, sink);

        Assert.Equal(["1: +1=1", "1: +2=2", "1", "10: +3=30", "10", "11"], sink.Log);
    }

    /// <summary>
    /// The stream updates the view only as the reader asks, so a reader that falls behind is given the
    /// latest stamp at once, and nothing in between.
    /// </summary>
    [Fact]
    public async Task A_reader_that_falls_behind_is_given_the_latest()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Incremental), Ct);
        await using var stamps = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stamps.MoveNextAsync());

        for (var version = 10; version < 13; version++)
        {
            var seq = version;
            await engine.RefreshAsync(r => r.Version(seq).Append(marks, [new Mark(seq, seq, Open)]), Ct);
        }

        Assert.Equal(1, view.Version);
        Assert.True(await stamps.MoveNextAsync().AsTask().WaitAsync(Patience, Ct));
        Assert.Equal(new ViewStamp(12, 0), stamps.Current);
        Assert.Equal(5, view.Count);
    }

    /// <summary>A view that publishes every version is given each one in turn, one update to a stamp.</summary>
    [Fact]
    public async Task A_view_that_publishes_every_version_gives_each_in_turn()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(
            BySeq, Options(ViewMaintenance.Incremental, ViewVersions.Every), Ct);
        var sink = new Sink();
        var cursor = ViewCursor.Start;
        await using var stamps = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stamps.MoveNextAsync());
        view.Drain(ref cursor, sink);
        sink.Log.Clear();

        for (var version = 10; version < 13; version++)
        {
            var seq = version;
            await engine.RefreshAsync(r => r.Version(seq).Append(marks, [new Mark(seq, seq, Open)]), Ct);
        }

        var given = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(await stamps.MoveNextAsync().AsTask().WaitAsync(Patience, Ct));
            given.Add(stamps.Current.Version);
            view.Drain(ref cursor, sink);
        }

        Assert.Equal([10L, 11L, 12L], given);
        Assert.Equal(["10: +10=10", "10", "11: +11=11", "11", "12: +12=12", "12"], sink.Log);
    }

    /// <summary>
    /// A rebind, or an update another caller made, is given to a waiting stream as soon as it is done,
    /// without waiting for the engine.
    /// </summary>
    [Fact]
    public async Task A_rebind_or_another_callers_update_is_given_at_once()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(
            "SELECT seq AS k, px AS v FROM marks WHERE px > @floor", Options(ViewMaintenance.Incremental, rebindable: true), Ct);
        await using var stamps = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stamps.MoveNextAsync());

        var next = stamps.MoveNextAsync();
        var rebound = await view.RebindAsync(new { floor = 1L }, Ct);
        Assert.True(await next.AsTask().WaitAsync(Patience, Ct));
        Assert.Equal(new ViewStamp(1, 1), rebound);
        Assert.Equal(rebound, stamps.Current);
        Assert.Equal(1, view.Count);

        // Moved by the host's own update: the stream gives it, whichever of the two updates first.
        next = stamps.MoveNextAsync();
        await engine.RefreshAsync(r => r.Version(10).Append(marks, [new Mark(3, 30, Open)]), Ct);
        await view.UpdateAsync(Ct);
        Assert.True(await next.AsTask().WaitAsync(Patience, Ct));
        Assert.Equal(new ViewStamp(10, 1), stamps.Current);
    }

    /// <summary>
    /// <c>WhenMovedAsync</c> updates nothing: after a refresh it waits until someone updates the view, and
    /// <c>WhenBehindAsync</c> says when to. A pump on the one keeps readers of the other current.
    /// </summary>
    [Fact]
    public async Task The_waits_update_nothing_and_a_pump_keeps_readers_current()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Incremental), Ct);
        var start = view.Stamp;

        Assert.Equal(start, await view.WhenMovedAsync(default, Ct));
        var moved = view.WhenMovedAsync(start, Ct);
        var behind = view.WhenBehindAsync(Ct);
        await engine.RefreshAsync(r => r.Version(10).Append(marks, [new Mark(3, 30, Open)]), Ct);
        await behind.WaitAsync(Patience, Ct);
        await Task.Delay(100, Ct);
        Assert.False(moved.IsCompleted);
        Assert.Equal(1, view.Version);

        Assert.True(view.WhenBehindAsync(Ct).IsCompleted);
        await view.UpdateAsync(Ct);
        Assert.Equal(new ViewStamp(10, 0), await moved.WaitAsync(Patience, Ct));
        Assert.False(view.WhenBehindAsync(Ct).IsCompleted);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = Task.Run(
            async () =>
            {
                while (true)
                {
                    await view.WhenBehindAsync(stop.Token);
                    await view.UpdateAsync(stop.Token);
                }
            },
            stop.Token);
        var reader = view.WhenMovedAsync(view.Stamp, Ct);
        await engine.RefreshAsync(r => r.Version(11).Append(marks, [new Mark(4, 40, Open)]), Ct);
        Assert.Equal(new ViewStamp(11, 0), await reader.WaitAsync(Patience, Ct));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump);
    }

    /// <summary>
    /// A view disposed under a waiting stream or wait ends it with <see cref="ObjectDisposedException"/>, as
    /// every call of a disposed view; one already disposed refuses them at once.
    /// </summary>
    [Fact]
    public async Task Disposal_ends_the_waits_and_the_stream()
    {
        var (engine, _, _) = await DeskAsync();
        await using var _ = engine;
        var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Incremental), Ct);
        var stamps = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stamps.MoveNextAsync());
        var next = stamps.MoveNextAsync().AsTask();
        var moved = view.WhenMovedAsync(view.Stamp, Ct);
        var behind = view.WhenBehindAsync(Ct);

        await view.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => next.WaitAsync(Patience, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => moved.WaitAsync(Patience, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => behind.WaitAsync(Patience, Ct));
        await stamps.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => view.WhenMovedAsync(default, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => view.WhenBehindAsync(Ct));
        await using var late = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await late.MoveNextAsync());
    }

    /// <summary>A view faulted under a waiting stream ends it with the view's fault, and its waits after.</summary>
    [Fact]
    public async Task A_fault_ends_a_waiting_stream()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Recompute), Ct);
        await using var stamps = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stamps.MoveNextAsync());
        var next = stamps.MoveNextAsync().AsTask();
        var moved = view.WhenMovedAsync(view.Stamp, Ct);

        await engine.RefreshAsync(r => r.Version(10).Append(marks, [new Mark(2, 20, Open)]), Ct);
        var fault = await Assert.ThrowsAsync<StandingViewException>(() => next.WaitAsync(Patience, Ct));
        Assert.Equal(ChalkErrorCodes.DeclarationNotHeld, fault.Code);
        Assert.Same(fault, await Assert.ThrowsAsync<StandingViewException>(() => moved.WaitAsync(Patience, Ct)));
        Assert.Same(fault, await Assert.ThrowsAsync<StandingViewException>(() => view.WhenBehindAsync(Ct)));
    }

    /// <summary>A stream and a wait are cancelled by their tokens.</summary>
    [Fact]
    public async Task A_token_cancels_the_stream_and_the_waits()
    {
        var (engine, _, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Incremental), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var stamps = view.UpdatesAsync().GetAsyncEnumerator(cancel.Token);
        Assert.True(await stamps.MoveNextAsync());
        var next = stamps.MoveNextAsync().AsTask();
        var moved = view.WhenMovedAsync(view.Stamp, cancel.Token);
        var behind = view.WhenBehindAsync(cancel.Token);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(Patience, Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moved.WaitAsync(Patience, Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => behind.WaitAsync(Patience, Ct));
    }

    /// <summary>Two streams of one view each give each stamp.</summary>
    [Fact]
    public async Task Two_streams_each_give_each_stamp()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Incremental), Ct);
        await using var first = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        await using var second = view.UpdatesAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await first.MoveNextAsync());
        Assert.True(await second.MoveNextAsync());

        for (var version = 10; version < 12; version++)
        {
            var seq = version;
            var both = Task.WhenAll(first.MoveNextAsync().AsTask(), second.MoveNextAsync().AsTask());
            await engine.RefreshAsync(r => r.Version(seq).Append(marks, [new Mark(seq, seq, Open)]), Ct);
            var given = await both.WaitAsync(Patience, Ct);
            Assert.Equal([true, true], given);
            Assert.Equal(new ViewStamp(seq, 0), first.Current);
            Assert.Equal(new ViewStamp(seq, 0), second.Current);
        }
    }

    /// <summary>
    /// An update nobody waits on pays nothing for the waits: one at the epoch the view holds allocates
    /// nothing, before any wait and after one has ended.
    /// </summary>
    [Fact]
    public async Task An_update_nobody_waits_on_allocates_nothing_for_the_waits()
    {
        var (engine, marks, _) = await DeskAsync();
        await using var _ = engine;
        await using var view = await engine.MaterializeAsync(BySeq, Options(ViewMaintenance.Incremental), Ct);
        await view.UpdateAsync(Ct);
        Assert.Equal(0, await AllocatedAsync(view));

        var moved = view.WhenMovedAsync(view.Stamp, Ct);
        await engine.RefreshAsync(r => r.Version(10).Append(marks, [new Mark(3, 30, Open)]), Ct);
        await view.UpdateAsync(Ct);
        await moved.WaitAsync(Patience, Ct);
        Assert.Equal(0, await AllocatedAsync(view));
    }

    /// <summary>The bytes this thread allocated over updates at the epoch the view holds, each completing at once.</summary>
    private static async Task<long> AllocatedAsync(StandingView<RowKey, RowValue> view)
    {
        for (var i = 0; i < 100; i++)
        {
            await view.UpdateAsync(Ct);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            var update = view.UpdateAsync(Ct);
            Assert.True(update.IsCompletedSuccessfully);
            _ = update.Result;
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private async Task<(ChalkEngine Engine, PocoTable<Mark> Marks, PocoTable<Note> Notes)> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("marks", (IReadOnlyList<Mark>)[new Mark(1, 1, Open), new Mark(2, 2, Open)], out var marks)
            .AddTable("notes", (IReadOnlyList<Note>)[new Note(1, "a")], out var notes)
            .Build();
        var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
        await engine.RefreshAsync(r => r.Version(1).AdvanceClock(new DateTimeOffset(Open, TimeSpan.Zero)), Ct);
        return (engine, marks, notes);
    }

    private static ViewOptions<RowKey, RowValue> Options(
        ViewMaintenance maintenance, ViewVersions versions = ViewVersions.Latest, bool rebindable = false) => new()
    {
        Key = ["k"],
        LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
        Maintenance = maintenance,
        Versions = versions,
        Parameters = rebindable ? new { floor = 0L } : null,
        Rebindable = rebindable ? [new RebindableParameter("floor")] : null,
        Map = static (in ViewRow row, out RowKey key, out RowValue value) =>
        {
            key = new RowKey { K = row.GetInt64(0) };
            value = new RowValue { V = row.IsNull(1) ? 0 : row.GetInt64(1) };
        },
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What a reader was sent: "version: +key=value", "version: -key", and each commit's version.</summary>
    private sealed class Sink : IViewSink<RowKey, RowValue>
    {
        private readonly List<string> _pending = [];

        public List<string> Log { get; } = [];

        public void Reset() => _pending.Clear();

        public void Upsert(in RowKey key, in RowValue row) => _pending.Add($"+{key.K}={row.V}");

        public void Delete(in RowKey key) => _pending.Add($"-{key.K}");

        public void Commit(long version, uint checksum)
        {
            Log.AddRange(_pending.Order(StringComparer.Ordinal).Select(change => $"{version}: {change}"));
            Log.Add($"{version}");
            _pending.Clear();
        }
    }
}
