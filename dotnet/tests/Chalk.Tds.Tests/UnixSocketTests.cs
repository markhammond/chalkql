using System.Net.Sockets;
using Chalk.Client;
using Chalk.Sessions;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// The endpoint on a Unix socket, which a client reaches with a socket of its own making: Microsoft's JDBC
/// driver takes one from a factory (<c>Jdbc/UnixSocketFactory.java</c>), and its .NET client takes none, so the
/// tests' own client speaks here. The caller has no address, and a rule about addresses is not met.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class UnixSocketTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_statement_runs_over_a_unix_socket_and_the_caller_has_no_address()
    {
        await using var engine = await EngineAsync(sidecar);
        using var folder = new Folder();
        await using var host = await TdsHost.StartOnSocketAsync(engine, folder.Socket);
        await using var client = await ConnectAsync(folder.Socket);
        await client.LoginAsync();

        var answer = await client.BatchAsync("SELECT Id FROM trades WHERE Id = 3");

        Assert.Equal<object?[]>([[3]], answer.Rows);
        Assert.Null(Assert.Single(host.Logins).Address);
    }

    /// <summary>
    /// A person signs in at a page, from an address, and a connection must come from the same one. Over a Unix
    /// socket there is none to compare, so the right key is refused, though its owner is signed in on this machine.
    /// </summary>
    [Fact]
    public async Task A_live_sign_in_is_never_met_over_a_unix_socket()
    {
        await using var engine = await EngineAsync(sidecar);
        using var folder = new Folder();
        await using var host = await TdsHost.StartOnSocketAsync(
            engine,
            folder.Socket,
            new ConnectionAuthentication { Identify = [new ConnectionKeyModule()], Require = [new LiveSignInRequirement()] },
            Services);
        var key = await SignedInKeyAsync(host);
        await using var client = await ConnectAsync(folder.Socket);

        var (_, message) = await client.LoginRefusedAsync(password: key);

        Assert.Contains("Sign in at https://chalk.example/sign-in", message, StringComparison.Ordinal);
        Assert.Contains("no live sign-in from this address", host.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain(key, host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>A host that says the key alone is enough, as for a program on the same machine, lets it in.</summary>
    [Fact]
    public async Task A_key_alone_connects_over_a_unix_socket_when_the_host_says_so()
    {
        await using var engine = await EngineAsync(sidecar);
        using var folder = new Folder();
        await using var host = await TdsHost.StartOnSocketAsync(
            engine, folder.Socket, new ConnectionAuthentication { Identify = [new ConnectionKeyModule()], Require = [], IdentityAlone = true }, Services);
        var key = await SignedInKeyAsync(host);
        await using var client = await ConnectAsync(folder.Socket);

        await client.LoginAsync(key);

        Assert.Equal<object?[]>([[4]], (await client.BatchAsync("SELECT Id FROM trades WHERE Id = 4")).Rows);
    }

    private static void Services(IServiceCollection services)
    {
        services.AddSingleton<IConnectionKeyStore, InMemoryConnectionKeyStore>();
        services.AddSingleton<ISignInStore, InMemorySignInStore>();
        services.AddChalkSessions(new ChalkSessionOptions { SignInUrl = new Uri("https://chalk.example/sign-in") });
    }

    private static async Task<string> SignedInKeyAsync(TdsHost host)
    {
        var sessions = host.Services.GetRequiredService<ChalkSessions>();
        await sessions.SignInAsync(
            new SignInGrant { Subject = "alice", UserName = TdsHost.User, Amr = ["pwd", "mfa"] }, System.Net.IPAddress.Loopback, Ct);
        return (await sessions.CreateKeyAsync("alice", TdsHost.User, "laptop", Ct)).Key;
    }

    private static async Task<RawClient> ConnectAsync(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), Ct);
        return await RawClient.OverAsync(new NetworkStream(socket, ownsSocket: true));
    }

    /// <summary>A folder only its user may enter, with room in its path for a socket's name.</summary>
    private sealed class Folder : IDisposable
    {
        private readonly DirectoryInfo _made = Directory.CreateTempSubdirectory("chalk-tds-");

        public string Socket => Path.Combine(_made.FullName, "s");

        public void Dispose() => _made.Delete(recursive: true);
    }
}
