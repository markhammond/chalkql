using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Chalk.Sessions.Tests;

/// <summary>
/// The client's address from a balancer's PROXY protocol header: read from the balancers the host names and
/// from nobody else, and a connection of theirs without one is closed. Over pipes in memory; no port is opened.
/// </summary>
public sealed class ProxyProtocolTests
{
    private const string Balancer = "10.0.0.5";
    private const string Payload = "what the client sent";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("203.0.113.7", 2)]
    [InlineData("2001:db8:1:2::10", 2)]
    [InlineData("203.0.113.7", 1)]
    [InlineData("2001:db8:1:2::10", 1)]
    public async Task A_balancers_header_gives_the_clients_address_and_the_rest_is_left_unread(string client, int version)
    {
        var seen = await ThroughAsync(Balancer, [.. Header(client, version), .. Encoding.ASCII.GetBytes(Payload)]);

        Assert.Equal(new IPEndPoint(IPAddress.Parse(client), 56_324), seen.Address);
        Assert.Equal(Payload, seen.Read);
    }

    /// <summary>A balancer may split its header over packets, down to a byte each.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_header_that_comes_in_pieces_is_read_whole(int version)
    {
        var seen = await ThroughAsync(Balancer, [.. Header("203.0.113.7", version), .. Encoding.ASCII.GetBytes(Payload)], pieces: 1);

        Assert.Equal(IPAddress.Parse("203.0.113.7"), seen.Address!.Address);
        Assert.Equal(Payload, seen.Read);
    }

    /// <summary>Version 2 lets a balancer add notes of its own after the addresses: they are stepped over.</summary>
    [Fact]
    public async Task A_balancers_own_notes_are_not_taken_for_the_clients_bytes()
    {
        byte[] note = [0xEA, 0x00, 0x03, 1, 2, 3];

        var seen = await ThroughAsync(Balancer, [.. Header("203.0.113.7", 2, note), .. Encoding.ASCII.GetBytes(Payload)]);

        Assert.Equal(IPAddress.Parse("203.0.113.7"), seen.Address!.Address);
        Assert.Equal(Payload, seen.Read);
    }

    /// <summary>
    /// Anyone can write a header. From an address the host did not name it is not read, so it claims nothing:
    /// the connection keeps its own address, and the bytes go to a protocol that does not know them.
    /// </summary>
    [Fact]
    public async Task A_header_from_anyone_else_claims_nothing()
    {
        var header = Header("203.0.113.7", 1);

        var seen = await ThroughAsync("198.51.100.23", header);

        Assert.Equal(IPAddress.Parse("198.51.100.23"), seen.Address!.Address);
        Assert.Equal(Encoding.ASCII.GetString(header), seen.Read);
    }

    [Theory]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("10.0.1.77")]
    public async Task A_balancer_is_known_by_its_IPv4_address_however_it_arrives_and_by_its_network(string arrivesAs)
    {
        var seen = await ThroughAsync(arrivesAs, Header("203.0.113.7", 2));

        Assert.Equal(IPAddress.Parse("203.0.113.7"), seen.Address!.Address);
    }

    /// <summary>A balancer asking whether the server is there: it speaks for no client, so the address is its own.</summary>
    [Fact]
    public async Task A_balancers_own_connection_keeps_the_balancers_address()
    {
        var seen = await ThroughAsync(Balancer, [.. Signature, 0x20, 0x00, 0x00, 0x00]);

        Assert.Equal(IPAddress.Parse(Balancer), seen.Address!.Address);
    }

    public static TheoryData<string, byte[], string> NoClient() => new()
    {
        { "no header at all", [0x12, 0x01, 0x00, 0x2F], "turn the header on" },
        { "a version 1 header that knows no client", Encoding.ASCII.GetBytes("PROXY UNKNOWN\r\n"), "names no TCP client" },
        { "a version 2 header of a Unix socket", [.. Signature, 0x21, 0x31, 0x00, 0x00], "names no TCP client" },
        { "a version 2 header that names no family", [.. Signature, 0x21, 0x00, 0x00, 0x00], "names no TCP client" },
        { "too few bytes for its addresses", [.. Signature, 0x21, 0x11, 0x00, 0x04, 1, 2, 3, 4], "too short" },
        { "a version nobody has written", [.. Signature, 0x31, 0x11, 0x00, 0x00], "does not know" },
        { "more than is read", [.. Signature, 0x21, 0x11, 0xFF, 0xFF], "65535 bytes long" },
        { "an address that is not one", Encoding.ASCII.GetBytes("PROXY TCP4 somewhere 10.0.0.9 1 1433\r\n"), "could not be read" },
        { "an address of the other family", Encoding.ASCII.GetBytes("PROXY TCP4 2001:db8::1 10.0.0.9 1 1433\r\n"), "could not be read" },
        { "a line that does not end", Encoding.ASCII.GetBytes("PROXY " + new string('x', 200)), "no line end" },
        { "half a header", [.. Signature[..7]], "closed in the middle" },
    };

    /// <summary>Whose the connection is cannot be known, so it is closed and the log says why.</summary>
    [Theory]
    [MemberData(nameof(NoClient))]
    public async Task A_balancers_connection_without_a_client_is_closed(string sent, byte[] bytes, string logged)
    {
        var seen = await ThroughAsync(Balancer, bytes);

        Assert.False(seen.LetThrough, sent);
        Assert.Contains($"a connection from the balancer at {Balancer} was closed", seen.Log, StringComparison.Ordinal);
        Assert.Contains(logged, seen.Log, StringComparison.Ordinal);
    }

    /// <summary>Balancers check a server by connecting and closing, every few seconds: nothing to log.</summary>
    [Fact]
    public async Task A_connection_that_closes_without_a_byte_is_not_worth_a_line()
    {
        var seen = await ThroughAsync(Balancer, []);

        Assert.False(seen.LetThrough);
        Assert.Empty(seen.Log);
    }

    [Theory]
    [InlineData(null, "No balancer is named")]
    [InlineData("0.0.0.0/0", "every address")]
    [InlineData("::/0", "every address")]
    public void Trusting_nobody_or_everybody_is_refused_when_the_host_starts(string? network, string says)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(
            Path.Combine(Path.GetTempPath(), "never-opened.sock"),
            listen => listen.UseProxyProtocol(network is null ? [] : [IPNetwork.Parse(network)])));

        var refused = Assert.Throws<ArgumentException>(builder.Build);

        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------

    private static readonly byte[] Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    private static byte[] Header(string client, int version, byte[]? notes = null)
    {
        var from = IPAddress.Parse(client);
        var six = from.GetAddressBytes().Length == 16;
        var to = six ? IPAddress.Parse("2001:db8::9") : IPAddress.Parse("10.0.0.9");
        if (version == 1)
        {
            return Encoding.ASCII.GetBytes($"PROXY {(six ? "TCP6" : "TCP4")} {from} {to} 56324 1433\r\n");
        }

        byte[] body = [.. from.GetAddressBytes(), .. to.GetAddressBytes(), 0xDC, 0x04, 0x05, 0x99, .. notes ?? []];
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)body.Length);
        return [.. Signature, 0x21, (byte)(six ? 0x21 : 0x11), .. length, .. body];
    }

    private sealed record Seen(bool LetThrough, IPEndPoint? Address, string Read, string Log);

    /// <summary>One connection from <paramref name="peer"/> that sends <paramref name="bytes"/> and closes, as what comes after the middleware sees it.</summary>
    private static async Task<Seen> ThroughAsync(string peer, byte[] bytes, int? pieces = null)
    {
        var log = new CapturedLog();
        using var loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(log));
        var toServer = new Pipe();
        var toClient = new Pipe();
        var connection = new DefaultConnectionContext("test")
        {
            Transport = new Duplex(toServer.Reader, toClient.Writer),
            RemoteEndPoint = new IPEndPoint(IPAddress.Parse(peer), 40_000),
        };
        var seen = new Seen(false, null, string.Empty, string.Empty);
        var running = new ProxyProtocol([IPNetwork.Parse("10.0.0.5/32"), IPNetwork.Parse("10.0.1.0/24")], loggers).RunAsync(connection, async next =>
        {
            using var reader = new StreamReader(next.Transport.Input.AsStream(), Encoding.ASCII);
            seen = new Seen(true, next.RemoteEndPoint as IPEndPoint, await reader.ReadToEndAsync(Ct), string.Empty);
        });
        foreach (var piece in bytes.Chunk(pieces ?? Math.Max(1, bytes.Length)))
        {
            await toServer.Writer.WriteAsync(piece, Ct);
            await Task.Yield();
        }

        await toServer.Writer.CompleteAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await connection.DisposeAsync();
        return seen with { Log = log.All };
    }

    private sealed class Duplex(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input => input;

        public PipeWriter Output => output;
    }
}
