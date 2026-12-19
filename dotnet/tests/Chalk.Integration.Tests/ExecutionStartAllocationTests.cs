using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Chalk.Tests;

namespace Chalk.Integration.Tests;

/// <summary>
/// What starting an execution allocates: the execution and its statistics, and nothing for a listener
/// nobody registered. A statement's access policy may have an observer, and the execution hears it
/// through a closure; that closure is made for a statement that has one, and was made for every
/// execution, 56 bytes each, while it captured a value declared for every execution.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ExecutionStartAllocationTests(SharedSidecar sidecar)
{
    private sealed record Item(int Id, string Name);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A prepared statement over a list, started with nothing listening: the start allocates the
    /// <see cref="QueryExecution"/> and its <see cref="ExecutionStats"/>, to the byte.
    /// </summary>
    [Fact]
    public async Task Starting_an_execution_allocates_the_execution_and_its_statistics_alone()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(
            typeof(ChalkEngine).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true,
            "a Debug build allocates each async method's state machine at every call");

        var items = Enumerable.Range(1, 100).Select(i => new Item(i, $"item {i}")).ToList();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "execution-start",
            Sources =
            [
                new PocoSourceBuilder("shop").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("items", items).Build(),
            ],
            Planner = sidecar.Sidecar.CreatePlanner(),
        });
        var query = await engine.PrepareAsync("SELECT name FROM items WHERE id > 10", ct: Ct);

        // The first run warms the JIT and the engine. Then only the start is inside each window, and
        // the least of several is the start's own: a collection can only add to a reading.
        await DrainAsync(await engine.ExecuteAsync(query, ct: Ct));
        var least = long.MaxValue;
        for (var sample = 0; sample < 8; sample++)
        {
            var window = AllocationWindow.Open();
            var started = engine.ExecuteAsync(query, ct: Ct);
            window.TryClose(out var bytes, out _);
            Assert.True(started.IsCompleted, "the start of an execution over a list waited");
            Assert.Equal(90, await DrainAsync(await started));
            least = Math.Min(least, bytes);
        }

        Assert.Equal(SizeOf(typeof(QueryExecution)) + SizeOf(typeof(ExecutionStats)), least);
    }

    private static async Task<int> DrainAsync(QueryExecution execution)
    {
        await using (execution)
        {
            var rows = 0;
            await foreach (var batch in execution.Batches)
            {
                rows += batch.Length;
                batch.Dispose();
            }

            return rows;
        }
    }

    /// <summary>What one more object of <paramref name="type"/> costs to allocate.</summary>
    private static long SizeOf(Type type)
    {
        var size = long.MaxValue;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            _ = RuntimeHelpers.GetUninitializedObject(type);
            size = Math.Min(size, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return size;
    }
}
