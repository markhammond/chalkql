namespace Chalk.Data;

/// <summary>
/// ADO.NET's synchronous calls, made by waiting on the asynchronous ones (D379 (f)).
/// </summary>
/// <remarks>
/// A wait on the caller's thread is safe only where nothing the call awaits has to come back to that
/// thread. With no synchronization context and the default scheduler, as in ASP.NET Core or a console
/// host, the call is started and waited on where it is. Under a context, as in a UI host, it is started
/// on the thread pool instead, so a continuation that would resume on the waiting thread cannot
/// deadlock it, whatever the engine underneath does about its own awaits.
/// </remarks>
internal static class Blocking
{
    public static T Run<T>(Func<ValueTask<T>> start)
    {
        if (OnPlainThread)
        {
            var pending = start();
            return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
        }

        return Task.Run(() => start().AsTask()).GetAwaiter().GetResult();
    }

    public static void Run(Func<ValueTask> start)
    {
        if (OnPlainThread)
        {
            var pending = start();
            if (!pending.IsCompletedSuccessfully)
            {
                pending.AsTask().GetAwaiter().GetResult();
            }

            return;
        }

        Task.Run(() => start().AsTask()).GetAwaiter().GetResult();
    }

    private static bool OnPlainThread =>
        SynchronizationContext.Current is null && TaskScheduler.Current == TaskScheduler.Default;
}
