using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// What the endpoint writes to the host's log (design 92 §3.3): a statement only redacted, by the guide's
/// "Logging a statement safely", and never a ticket or a handle.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class LogTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_statement_is_logged_redacted()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        await QueryAsync(host, "SELECT Id FROM trades WHERE Symbol = 'GBP' AND Qty > 4242");

        var statements = host.Log.Lines.Where(l => l.Category == "Chalk.FlightSql" && l.Text.Contains("trades", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(statements);
        Assert.All(statements, l =>
        {
            Assert.Contains("REDACTED", l.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("GBP", l.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("4242", l.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task No_ticket_or_handle_reaches_the_log()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var info = await host.Sql().ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct);
        await ReadAsync(host.Flight(), info);
        var handle = await PreparedStatementTests.HandleAsync(host, "alice", "SELECT Id FROM trades");
        await FailsAsync(() => host.Flight("mallory").GetInfo(PreparedStatementTests.Prepared(handle)).ResponseAsync);

        var ticket = System.Text.Encoding.ASCII.GetString(Assert.Single(info.Endpoints).Ticket.Ticket.ToByteArray());
        Assert.DoesNotContain(ticket, host.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain(handle.ToStringUtf8(), host.Log.All, StringComparison.Ordinal);
    }
}
