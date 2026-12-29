using System.Net;
using System.Net.Sockets;
using System.Text;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sessions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The endpoint behind a load balancer that passes TCP through and writes the client's address first, in a PROXY
/// protocol header: Microsoft's SQL Server client connects to the balancer, and the login is judged by the
/// client's address and not the balancer's.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class BalancerTests(SharedSidecar sidecar)
{
    private static readonly IPAddress Office = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress Elsewhere = IPAddress.Parse("198.51.100.23");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_works_from_the_address_its_owner_signed_in_from_and_no_other_through_one_balancer()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, IPNetwork.Parse("127.0.0.1/32"));
        await using var balancer = new Balancer(host.Port) { Client = Office };
        var key = await KeyAsync(host);

        await using var connection = await host.OpenAsync(password: key, more: balancer.Address);
        var rows = await TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Id] = 1");
        balancer.Client = Elsewhere;
        var refused = await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: key, more: balancer.Address));

        Assert.Equal([1], Assert.Single(rows));
        Assert.Contains("Sign in at", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"login accepted for subject alice from {Office}", host.Log.All, StringComparison.Ordinal);
        Assert.Contains($"login refused for {Elsewhere}", host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>From a balancer's address without the header, whose the connection is cannot be known: it is closed before a login is read.</summary>
    [Fact]
    public async Task A_balancer_that_sends_no_header_reaches_no_login()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, IPNetwork.Parse("127.0.0.1/32"));
        await using var balancer = new Balancer(host.Port) { Client = null };
        var key = await KeyAsync(host);

        await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: key, more: balancer.Address));

        await host.LoggedAsync("turn the header on in the balancer");
        Assert.Empty(host.Requests);
    }

    /// <summary>A header from an address the host did not name is not believed, and the log says what to name.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("10.0.0.5/32")]
    public async Task A_balancer_the_host_did_not_name_is_not_believed(string? named)
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, named is null ? [] : [IPNetwork.Parse(named)]);
        await using var balancer = new Balancer(host.Port) { Client = Office };
        var key = await KeyAsync(host);

        await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: key, more: balancer.Address));

        await host.LoggedAsync("connection from 127.0.0.1 closed: It began with a PROXY protocol header");
        await host.LoggedAsync("UseProxyProtocol");
        Assert.Empty(host.Requests);
    }

    private static Task<TdsHost> HostAsync(ChalkEngine engine, params IPNetwork[] balancers) =>
        TdsHost.StartWithAsync(
            (services, options) => services.AddChalkTds(engine, options),
            new ConnectionAuthentication { Identify = [new ConnectionKeyModule()], Require = [new LiveSignInRequirement()] },
            services => services
                .AddSingleton<IConnectionKeyStore, InMemoryConnectionKeyStore>()
                .AddSingleton<ISignInStore, InMemorySignInStore>()
                .AddChalkSessions(new ChalkSessionOptions { SignInUrl = new Uri("https://chalk.example/sign-in") }),
            balancers: balancers);

    /// <summary>A key of a person who is signed in at the office.</summary>
    private static async Task<string> KeyAsync(TdsHost host)
    {
        var sessions = host.Services.GetRequiredService<ChalkSessions>();
        await sessions.SignInAsync(new SignInGrant { Subject = "alice", UserName = TdsHost.User, Amr = ["mfa"] }, Office, Ct);
        return (await sessions.CreateKeyAsync("alice", TdsHost.User, "laptop", Ct)).Key;
    }

    /// <summary>A load balancer on 127.0.0.1: it opens a connection of its own to the server, writes the header, and passes the bytes both ways.</summary>
    private sealed class Balancer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly int _server;
        private readonly Task _running;

        public Balancer(int server)
        {
            _server = server;
            _listener.Start();
            _running = AcceptAsync();
        }

        /// <summary>Where it says its clients are; null to write no header.</summary>
        public IPAddress? Client { get; set; }

        /// <summary>Points a connection string at the balancer.</summary>
        public void Address(SqlConnectionStringBuilder connection) =>
            connection.DataSource = $"127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}";

        private async Task AcceptAsync()
        {
            var passing = new List<Task>();
            try
            {
                while (true)
                {
                    passing.Add(PassAsync(await _listener.AcceptTcpClientAsync(_stopping.Token)));
                }
            }
            catch (OperationCanceledException)
            {
            }

            await Task.WhenAll(passing);
        }

        private async Task PassAsync(TcpClient client)
        {
            using var server = new TcpClient();
            using (client)
            {
                try
                {
                    await server.ConnectAsync(IPAddress.Loopback, _server, _stopping.Token);
                    if (Client is { } address)
                    {
                        await server.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"PROXY TCP4 {address} 10.0.0.9 56324 1433\r\n"), _stopping.Token);
                    }

                    await Task.WhenAny(
                        client.GetStream().CopyToAsync(server.GetStream(), _stopping.Token),
                        server.GetStream().CopyToAsync(client.GetStream(), _stopping.Token));
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _running;
            _listener.Dispose();
            _stopping.Dispose();
        }
    }
}
