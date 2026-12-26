using Chalk.Client;
using Chalk.Sources.Poco;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// Results run at the reader's pace and stop with the call (design 92 §3.2), and a connection reads at most
/// <c>MaxConcurrentResults</c> at once (§3.1). The source here pauses at a row until the test lets it go,
/// so nothing waits on a clock.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class LimitTests(SharedSidecar sidecar)
{
    internal const int Total = 4_000;

    [Fact]
    public async Task A_connection_reads_at_most_MaxConcurrentResults_at_once()
    {
        var valve = new Valve(pauseAt: 8);
        await using var engine = await EngineAsync(valve);
        await using var host = await EndpointHost.StartAsync(engine, new ChalkFlightSqlOptions { MaxConcurrentResults = 1 });
        var ended = Ended(host);
        var info = await host.Sql().ExecuteAsync("SELECT Id, Value FROM gauge", cancellationToken: Ct);
        var first = host.Flight().GetStream(Assert.Single(info.Endpoints).Ticket);
        Assert.True(await first.ResponseStream.MoveNext(Ct));
        await valve.Paused.Task.WaitAsync(Ct);

        var refused = await FailsAsync(() => ReadAsync(host.Flight(), info));
        var otherConnection = await host.Sql("bob").ExecuteAsync("SELECT Id FROM gauge WHERE Id = 1", cancellationToken: Ct);
        var (_, other) = await ReadAsync(host.Flight("bob"), otherConnection);

        Assert.Equal(StatusCode.ResourceExhausted, refused.StatusCode);
        Assert.Contains("MaxConcurrentResults", refused.Status.Detail, StringComparison.Ordinal);
        Assert.Equal(1, Rows(other));

        valve.Open();
        while (await first.ResponseStream.MoveNext(Ct))
        {
        }

        await ended.Task.WaitAsync(Ct);
        await ReadAsync(host.Flight(), info);
    }

    /// <summary>
    /// A client that cancels stops the work in the source: the call's cancellation is the execution's, so
    /// once the paused row is let go the scan reads no further than the batch it was in.
    /// </summary>
    [Fact]
    public async Task A_cancelled_call_stops_the_work_in_the_source()
    {
        var valve = new Valve(pauseAt: 8);
        await using var engine = await EngineAsync(valve);
        await using var host = await EndpointHost.StartAsync(engine);
        var state = host.Services.GetRequiredService<EndpointState>();
        var ended = Ended(host);
        var info = await host.Sql().ExecuteAsync("SELECT Id, Value FROM gauge", cancellationToken: Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = host.Flight().GetStream(Assert.Single(info.Endpoints).Ticket, null, null, cancel.Token);
        Assert.True(await call.ResponseStream.MoveNext(Ct));
        await valve.Paused.Task.WaitAsync(Ct);

        cancel.Cancel();
        valve.Open();
        await ended.Task.WaitAsync(Ct);

        Assert.True(valve.Read < Total / 2, $"the source read {valve.Read} of {Total} rows after the call was cancelled");
        Assert.Equal(0, state.Results.RunningFor("alice"));
    }

    private Task<ChalkEngine> EngineAsync(Valve valve) => GaugeEngineAsync(sidecar, valve);

    /// <summary>An engine over <see cref="Total"/> gauges read through <paramref name="valve"/>, four rows a batch.</summary>
    internal static async Task<ChalkEngine> GaugeEngineAsync(SharedSidecar sidecar, Valve valve)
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
            Ct);
        valve.Arm();
        return engine;
    }

    private static TaskCompletionSource Ended(EndpointHost host)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<EndpointState>().Results.Released += _ => ended.TrySetResult();
        return ended;
    }

    /// <summary>A row whose value is read through the valve.</summary>
    public sealed class Gauge(int id, Valve valve)
    {
        public int Id { get; } = id;

        public Valve Valve { get; } = valve;

        public int Value => Valve.Pass(Id);
    }

    /// <summary>Counts the rows read, and holds the reader at one row until opened.</summary>
    public sealed class Valve(int pauseAt)
    {
        private readonly ManualResetEventSlim _open = new(false);
        private int _read;

        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Read => Volatile.Read(ref _read);

        public void Open() => _open.Set();

        private volatile bool _armed;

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

            Interlocked.Increment(ref _read);
            if (id == pauseAt)
            {
                Paused.TrySetResult();
                _open.Wait(TestContext.Current.CancellationToken);
            }

            return id * 10;
        }
    }
}
