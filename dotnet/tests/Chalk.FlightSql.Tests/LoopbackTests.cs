using Apache.Arrow;
using Grpc.Core;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// The endpoint on a real server: Kestrel and arrow-dotnet's Flight SQL client, each end speaking HTTP/2
/// over a Unix socket. The other tests call an in-memory server, which frames nothing and never makes a
/// writer wait for its reader.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class LoopbackTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_statement_and_a_prepared_one_answer_over_a_socket()
    {
        await using var desk = await SocketDesk.StartAsync(sidecar);

        var (_, all) = await QueryAsync(desk.Host, "SELECT Id, Symbol FROM trades WHERE Live ORDER BY Id");
        var prepared = await desk.Host.Sql().PrepareAsync("SELECT Id FROM trades WHERE Symbol = ? ORDER BY Id", cancellationToken: Ct);
        prepared.SetParameters(new RecordBatch.Builder().Append("p1", false, a => a.String(s => s.Append("EUR"))).Build());
        var (_, bound) = await ReadAsync(desk.Host.Flight(), await prepared.ExecuteAsync(cancellationToken: Ct));

        Assert.Equal([2, 4, 6, 8, 10, 12], Column(all, "Id"));
        Assert.Equal([3, 6, 9, 12], Column(bound, "Id"));
    }

    /// <summary>A result many times the size of HTTP/2's windows, so the endpoint waits for its reader again and again.</summary>
    [Fact]
    public async Task A_result_larger_than_the_connection_holds_arrives_whole()
    {
        await using var desk = await SocketDesk.StartAsync(sidecar, count: 100_000);

        var (_, batches) = await QueryAsync(desk.Host, "SELECT Id, Symbol, Qty, Price, Note FROM trades ORDER BY Id");

        Assert.True(batches.Count > 1);
        Assert.Equal(Enumerable.Range(1, 100_000).Select(i => (object?)i), Column(batches, "Id"));
    }

    [Fact]
    public async Task A_caller_nobody_vouches_for_is_refused_over_a_socket()
    {
        await using var desk = await SocketDesk.StartAsync(sidecar);

        var refused = await FailsAsync(() => desk.Host.Sql(subject: null).ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
    }
}
