using System.Data;
using Chalk.Data;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// F329: a synchronous read under a synchronization context — a WinForms or WPF app, classic ASP.NET,
/// a test runner — waits once a batch, not once a row. <c>Read()</c> used to wait on the asynchronous
/// call for every row, and under a context that call is started on the thread pool: a round trip per
/// row, which in a busy process queues behind everything else.
/// </summary>
/// <remarks>
/// In the timing collection, alone: the thread pool's count of completed work items is the process's,
/// and other test classes running beside these would add to it.
/// </remarks>
[Collection(TimingCollection.Name)]
public sealed class AdoNetSynchronousReadTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    private const int Rows = 50_000;

    /// <summary>
    /// 50,000 rows in 13 batches of 4,096, read with <c>Read()</c> under a context: every row once, in
    /// order, for a few thread-pool work items a batch rather than one a row.
    /// </summary>
    [Fact]
    public async Task A_synchronous_read_under_a_context_waits_once_a_batch_not_once_a_row()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, AdoNetDesk.Trades(Rows));

        var (ids, workItems) = await UnderContext(() =>
        {
            using var connection = desk.DataSource.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id FROM trades ORDER BY Id";
            using var reader = command.ExecuteReader();

            var before = ThreadPool.CompletedWorkItemCount;
            var read = new List<int>(Rows);
            while (reader.Read())
            {
                read.Add(reader.GetInt32(0));
            }

            return (read, ThreadPool.CompletedWorkItemCount - before);
        });

        Assert.Equal(Enumerable.Range(1, Rows), ids);
        Assert.True(workItems < 2_000, $"{workItems} thread-pool work items for {Rows} rows");
    }

    /// <summary>
    /// The reader's contract is the same on the path that answers a held row: one row under
    /// <see cref="CommandBehavior.SingleRow"/>, none from an empty result, and a closed reader refused —
    /// by <c>Read()</c> as a throw, and by <c>ReadAsync</c> as a faulted task, as an asynchronous method
    /// reports it.
    /// </summary>
    [Fact]
    public async Task A_held_row_is_read_under_the_readers_own_rules()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, AdoNetDesk.Trades(100), batchSize: 8);

        await UnderContext(() =>
        {
            using var connection = desk.DataSource.OpenConnection();
            using (var single = connection.CreateCommand())
            {
                single.CommandText = "SELECT Id FROM trades ORDER BY Id";
                using var reader = single.ExecuteReader(CommandBehavior.SingleRow);
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.False(reader.Read());
            }

            using (var none = connection.CreateCommand())
            {
                none.CommandText = "SELECT Id FROM trades WHERE Id < 0";
                using var reader = none.ExecuteReader();
                Assert.False(reader.Read());
                Assert.False(reader.Read());
            }

            using (var closed = connection.CreateCommand())
            {
                closed.CommandText = "SELECT Id FROM trades ORDER BY Id";
                var reader = closed.ExecuteReader();
                Assert.True(reader.Read());
                reader.Close();
                Assert.Throws<InvalidOperationException>(() => reader.Read());
                var pending = reader.ReadAsync(CancellationToken.None);
                Assert.True(pending.IsFaulted);
                Assert.IsType<InvalidOperationException>(pending.Exception!.InnerException);
            }

            return 0;
        });
    }

    /// <summary>On a pool thread with a context installed, as a UI host or a test runner has one.</summary>
    private static Task<T> UnderContext<T>(Func<T> work) => Task.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try
        {
            return work();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
        }
    });
}
