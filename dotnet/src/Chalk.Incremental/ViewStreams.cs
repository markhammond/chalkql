using System.Runtime.CompilerServices;

namespace Chalk.Incremental;

/// <summary>
/// A standing view's stamps as a stream (D381): <c>view.UpdatesAsync(ct)</c>. Built on the view's public
/// waits, <see cref="StandingView{TKey, TRow}.WhenMovedAsync"/> and
/// <see cref="StandingView{TKey, TRow}.WhenBehindAsync"/>, so a view nobody streams pays nothing for it.
/// </summary>
public static class ViewStreams
{
    /// <summary>
    /// The view's stamp each time it moves (D381): first where it stands once brought to the engine's
    /// latest epoch, then each later stamp, once. Whenever the engine has published a version the view does
    /// not hold, the stream updates the view, and only as the reader asks for the next stamp: a reader that
    /// falls behind is given the latest, and a view that publishes every version gives each in turn. A
    /// rebind, or an update another caller made, is given as soon as it is done.
    /// </summary>
    /// <remarks>
    /// A stamp says where the view stands, not what changed, so a reader drains after each one:
    /// <c>await foreach (var stamp in view.UpdatesAsync(ct)) view.Drain(ref cursor, sink);</c>. A refresh
    /// that writes nothing the view reads moves its stamp too, and that drain sends only a commit. Each wait
    /// allocates a little; a drain still allocates nothing. The stream throws what the view's own calls
    /// throw: <see cref="ObjectDisposedException"/> once it is disposed, and its fault once it has one.
    /// </remarks>
    public static IAsyncEnumerable<ViewStamp> UpdatesAsync<TKey, TRow>(
        this StandingView<TKey, TRow> view, CancellationToken ct = default)
        where TKey : unmanaged
        where TRow : unmanaged
    {
        ArgumentNullException.ThrowIfNull(view);
        return Updates(view, ct);
    }

    private static async IAsyncEnumerable<ViewStamp> Updates<TKey, TRow>(
        StandingView<TKey, TRow> view, [EnumeratorCancellation] CancellationToken ct)
        where TKey : unmanaged
        where TRow : unmanaged
    {
        // A wait still pending when the reader stops is cancelled, not left for the view's next move.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<ViewStamp>? moved = null;
        Task? behind = null;
        try
        {
            await view.UpdateAsync(ct).ConfigureAwait(false);
            var given = view.Stamp;
            yield return given;

            while (true)
            {
                // Each wait is kept until it completes: one the other beat goes on waiting into the next turn.
                moved ??= view.WhenMovedAsync(given, stop.Token);
                if (!moved.IsCompleted)
                {
                    behind ??= view.WhenBehindAsync(stop.Token);
                    if (await Task.WhenAny(moved, behind).ConfigureAwait(false) == behind)
                    {
                        var due = behind;
                        behind = null;
                        await due.ConfigureAwait(false);
                        await view.UpdateAsync(ct).ConfigureAwait(false);

                        // Read at once rather than through the wait, which hears of the move a moment later:
                        // the next update waits for the reader, so a view that publishes every version
                        // gives each.
                        var stamp = view.Stamp;
                        if (stamp > given)
                        {
                            Observe(moved);
                            moved = null;
                            given = stamp;
                            yield return given;
                        }

                        continue;
                    }
                }

                var next = moved;
                moved = null;
                given = await next.ConfigureAwait(false);
                yield return given;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            Observe(moved);
            Observe(behind);
        }
    }

    /// <summary>Observes a wait left behind, so that what it threw is not reported as unobserved.</summary>
    private static void Observe(Task? left) =>
        left?.ContinueWith(
            static wait => _ = wait.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
