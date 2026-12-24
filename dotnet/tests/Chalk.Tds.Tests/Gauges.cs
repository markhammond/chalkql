using Chalk.Client;
using Chalk.Sources.Poco;

namespace Chalk.Tds.Tests;

/// <summary>A table whose rows are read through a valve, so that a test can hold a statement part-way.</summary>
public static class Gauges
{
    public const int Total = 4_000;

    /// <summary>An engine over <see cref="Total"/> gauges read through <paramref name="valve"/>, four rows a batch.</summary>
    public static async Task<ChalkEngine> EngineAsync(SharedSidecar sidecar, Valve valve)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var rows = Enumerable.Range(1, Total).Select(i => new Gauge(i, valve)).ToList();
        var source = new PocoSourceBuilder("gauges")
            .AddTable("gauge", rows, t => t.Ignore(g => g.Valve))
            .Build();
        var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { BatchSize = 4 },
            },
            TestContext.Current.CancellationToken);
        valve.Arm();
        return engine;
    }
}

/// <summary>A row whose value is read through the valve.</summary>
public sealed class Gauge(int id, Valve valve)
{
    public int Id { get; } = id;

    public Valve Valve { get; } = valve;

    public int Val => Valve.Pass(Id);
}

/// <summary>Counts the rows read, and holds the reader at one row until opened.</summary>
public sealed class Valve(int pauseAt)
{
    private readonly ManualResetEventSlim _open = new(false);
    private int _read;
    private volatile bool _armed;

    public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Read => Volatile.Read(ref _read);

    public void Open() => _open.Set();

    /// <summary>
    /// Starts counting and pausing. The source reads every row once when it is built, for its statistics,
    /// so the valve is armed only after that.
    /// </summary>
    public void Arm() => _armed = true;

    public int Pass(int id)
    {
        if (!_armed)
        {
            return id * 10;
        }

        if (Interlocked.Increment(ref _read) == pauseAt)
        {
            Paused.TrySetResult();
            _open.Wait(TimeSpan.FromSeconds(30));
        }

        return id * 10;
    }
}
