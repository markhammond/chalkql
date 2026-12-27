using Chalk.Client;

namespace Chalk.Integration.Tests;

/// <summary>
/// A search ended while it runs, against a real sidecar: a host's stop takes the best complete plan
/// there is, and a cancelled prepare takes none (D236).
/// </summary>
/// <remarks>
/// The search takes under 100 ms, and the stop has to arrive within it. Both calls answer on the thread
/// pool, so beside other test classes, which can hold every thread in it, the stop came too late. A
/// thread of the test's own does not help with that. These run alone instead, and plan again where the
/// search still ended first: that says nothing of what a stop does.
/// </remarks>
[Collection(TimingCollection.Name)]
public sealed class PlanningStopTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    private const int Attempts = 20;

    /// <summary>A stop delivered while a search is in flight ends it with the best complete plan it has.</summary>
    [Fact]
    public async Task A_stop_delivered_mid_search_returns_a_plan()
    {
        await using var engine = await FederationCorpusTests.CreateEngineAsync(sidecar, ExecutionEngine.Vectorised);
        await using var planner = sidecar.CreatePlanner();
        await using var stopper = sidecar.CreatePlanner();
        await planner.RegisterCatalogAsync(engine.Catalog, TestContext.Current.CancellationToken);

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var request = Request(engine);
            var planning = Task.Run(
                async () => await planner.PlanAsync(request, TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);
            var found = await StopAsync(stopper, request.PlanningRequestId!, planning);
            var result = await planning;
            if (!found)
            {
                continue;
            }

            Assert.Equal(PlanningTerminationReason.StoppedByHost, result.PlanningState.TerminationReason);
            Assert.NotEqual(0UL, result.PlanDigest);

            // And an id nothing is in flight under is not found, which a client reads as "already
            // finished" rather than as an error.
            Assert.False(
                await stopper.StopPlanningAsync(request.PlanningRequestId!, TestContext.Current.CancellationToken));
            return;
        }

        Assert.Fail($"each of {Attempts} searches finished before a stop could reach it");
    }

    /// <summary>
    /// A cancelled prepare throws <see cref="OperationCanceledException"/> carrying
    /// <c>CancelledByHost</c> and no plan, and the sidecar stops planning for that id: it is no
    /// longer in flight, and the evaluation count it ended on does not move again.
    /// </summary>
    [Fact]
    public async Task A_cancelled_prepare_throws_and_the_sidecar_stops_counting()
    {
        await using var engine = await FederationCorpusTests.CreateEngineAsync(sidecar, ExecutionEngine.Vectorised);
        await using var planner = sidecar.CreatePlanner();
        await using var observer = sidecar.CreatePlanner();
        await planner.RegisterCatalogAsync(engine.Catalog, TestContext.Current.CancellationToken);

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var request = Request(engine);
            using var cancel = new CancellationTokenSource();
            var planning = Task.Run(
                async () => await planner.PlanAsync(request, cancel.Token),
                TestContext.Current.CancellationToken);

            // Cancel only once the sidecar has the planning, so the call is cancelled in flight rather
            // than before it was sent. The stop this issues ends the search too, so the cancel has only
            // until its plan is on the way back.
            await StopAsync(observer, request.PlanningRequestId!, planning);
            await cancel.CancelAsync();

            var thrown = await Record.ExceptionAsync(async () => await planning);
            if (thrown is null)
            {
                continue;
            }

            var cancelled = Assert.IsType<PlanningCancelledException>(thrown);
            Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
            Assert.Equal(PlanningTerminationReason.CancelledByHost, cancelled.PlanningState.TerminationReason);
            Assert.Equal(ChalkErrorCodes.PlanningCancelled, cancelled.Code);
            Assert.EndsWith(" [PlanningCancelled]", cancelled.Message, StringComparison.Ordinal);

            // The diagnostic: the sidecar unwinds the cancelled planning and takes it out of flight.
            // Polled rather than timed — the deadline is a backstop that fails the test, not an
            // assertion about how long anything took.
            using var backstop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            backstop.CancelAfter(TimeSpan.FromSeconds(30));
            while (await observer.StopPlanningAsync(request.PlanningRequestId!, backstop.Token))
            {
                // Still in flight; the cancellation has not reached the next rule boundary yet.
            }

            // And the count it ended on is settled: two reads of the same number.
            var grpc = Assert.IsType<GrpcQueryPlanner>(observer);
            var first = await grpc.PlanningEvaluationsAsync(request.PlanningRequestId!, TestContext.Current.CancellationToken);
            var second = await grpc.PlanningEvaluationsAsync(request.PlanningRequestId!, TestContext.Current.CancellationToken);
            Assert.Equal(first, second);
            return;
        }

        Assert.Fail($"each of {Attempts} searches finished before it could be cancelled");
    }

    /// <summary>
    /// Asks the sidecar to stop the planning until it says it has it, or the planning is over. True
    /// where the stop reached it.
    /// </summary>
    private static async Task<bool> StopAsync(IQueryPlanner stopper, string requestId, Task planning)
    {
        while (!planning.IsCompleted)
        {
            if (await stopper.StopPlanningAsync(requestId, TestContext.Current.CancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static PlanRequest Request(ChalkEngine engine) => new()
    {
        Sql = PlanningOptionsTests.LongStatement,
        ContextId = engine.Catalog.ContextId,
        CatalogEpoch = engine.Catalog.Epoch,
        PlanningRequestId = Guid.NewGuid().ToString("n"),
        Planning = new PlanningOptions { ConvergenceEvaluationInterval = 1 },
    };
}
