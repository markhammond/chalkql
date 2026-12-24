using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chalk.Sessions;

/// <summary>
/// The client's own address, behind a load balancer that passes TCP through:
/// <c>kestrel.Listen(address, listen =&gt; { listen.UseProxyProtocol(balancers); listen.UseChalkTds(); })</c>.
/// </summary>
/// <remarks>
/// <para>
/// Such a balancer opens a connection of its own to the server, so the address the server sees is the
/// balancer's, and everyone behind it looks like one person. The PROXY protocol has the balancer write the
/// client's address first on each connection. Versions 1 and 2 are read.
/// </para>
/// <para>
/// Anyone can write such a header, so it is believed from the balancers named here and from nobody else. A
/// connection from one of them that does not begin with it is closed, since whose it is cannot be known. A
/// connection from any other address is judged by its own.
/// </para>
/// </remarks>
public static class ProxyProtocolExtensions
{
    /// <summary>How long a balancer has to send the header, which it writes before anything else.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads the PROXY protocol header of each connection from <paramref name="balancers"/>, and gives the
    /// connection the client's address. Call it before anything else on the endpoint, <c>UseHttps</c> included.
    /// </summary>
    /// <param name="listen">The endpoint the balancer connects to.</param>
    /// <param name="balancers">The balancers' addresses: <c>10.0.0.5/32</c> for one, or a network that holds nothing else.</param>
    /// <exception cref="ArgumentException">No balancer is named, or a network holds every address.</exception>
    public static ListenOptions UseProxyProtocol(this ListenOptions listen, params IReadOnlyList<IPNetwork> balancers)
    {
        ArgumentNullException.ThrowIfNull(listen);
        ArgumentNullException.ThrowIfNull(balancers);
        if (balancers.Count == 0)
        {
            throw new ArgumentException("No balancer is named, so no header would be read.", nameof(balancers));
        }

        if (balancers.Any(network => network.PrefixLength == 0))
        {
            throw new ArgumentException(
                "A network of every address is named, so any client could claim to be at any address. Name the balancers' own.",
                nameof(balancers));
        }

        var middleware = new ProxyProtocol(balancers, listen.ApplicationServices.GetRequiredService<ILoggerFactory>());
        listen.Use(next => connection => middleware.RunAsync(connection, next));
        return listen;
    }
}

/// <summary>Gives each connection of a balancer's the address its header names, or closes it.</summary>
internal sealed partial class ProxyProtocol(IReadOnlyList<IPNetwork> balancers, ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("Chalk.Sessions.ProxyProtocol");

    public async Task RunAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        if (connection.RemoteEndPoint is not IPEndPoint peer || !IsBalancer(peer.Address))
        {
            await next(connection).ConfigureAwait(false);
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
            limit.CancelAfter(ProxyProtocolExtensions.Limit);
            var header = await ReadAsync(connection.Transport.Input, limit.Token).ConfigureAwait(false);
            if (header is null)
            {
                // A balancer's health check: it connects, and closes.
                return;
            }

            if (header.Value.Client is { } client)
            {
                Through(_log, client.Address, peer.Address);
                connection.RemoteEndPoint = client;
            }
        }
        catch (ProxyHeaderException e)
        {
            Refused(_log, peer.Address, e.Message);
            return;
        }
        catch (OperationCanceledException) when (!connection.ConnectionClosed.IsCancellationRequested)
        {
            Refused(_log, peer.Address, "it sent no PROXY protocol header in time");
            return;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            return;
        }

        await next(connection).ConfigureAwait(false);
    }

    private bool IsBalancer(IPAddress peer)
    {
        var address = AddressRule.Normal(peer);
        return balancers.Any(network => network.Contains(address));
    }

    /// <summary>Reads the header and nothing after it. Null when the connection closed without a byte.</summary>
    private static async ValueTask<ProxyHeader?> ReadAsync(PipeReader input, CancellationToken ct)
    {
        while (true)
        {
            var read = await input.ReadAsync(ct).ConfigureAwait(false);
            var buffer = read.Buffer;
            if (ProxyHeader.TryRead(buffer, out var header, out var after))
            {
                input.AdvanceTo(after);
                return header;
            }

            input.AdvanceTo(buffer.Start, buffer.End);
            if (read.IsCompleted)
            {
                return buffer.IsEmpty ? null : throw new ProxyHeaderException("it closed in the middle of the PROXY protocol header");
            }
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "connection from {Client} through the balancer at {Balancer}")]
    private static partial void Through(ILogger logger, IPAddress client, IPAddress balancer);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "a connection from the balancer at {Balancer} was closed: {Reason}")]
    private static partial void Refused(ILogger logger, IPAddress balancer, string reason);
}

/// <summary>What a balancer sent that is not a header this server takes, in words for the log.</summary>
internal sealed class ProxyHeaderException(string message) : Exception(message);

/// <summary>
/// A PROXY protocol header, as HAProxy's specification gives it: a line of text in version 1, a signature and
/// a block of bytes in version 2.
/// </summary>
/// <param name="Client">The client's address and port. Null when the connection is the balancer's own, as a health check is.</param>
internal readonly record struct ProxyHeader(IPEndPoint? Client)
{
    /// <summary>The longest line version 1 allows, its line end included.</summary>
    private const int LongestLine = 107;

    /// <summary>The signature, the version and command, the family, and the length of what follows.</summary>
    private const int FixedLength = 16;

    /// <summary>The most that may follow: the addresses, and the balancer's own notes, which are not read.</summary>
    private const int MostAfter = 4096;

    private static ReadOnlySpan<byte> Signature => [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    private static ReadOnlySpan<byte> Line => "PROXY "u8;

    /// <summary>
    /// Whether <paramref name="start"/>, the first bytes of a connection, could begin a header: for telling a
    /// host that a balancer it did not name sends one.
    /// </summary>
    public static bool Begins(ReadOnlySpan<byte> start) => Agrees(start, Signature) || Agrees(start, Line);

    /// <summary>Reads a header from the start of <paramref name="buffer"/>. False when more bytes are needed.</summary>
    /// <exception cref="ProxyHeaderException">The bytes are not a header, or not one this server takes.</exception>
    public static bool TryRead(ReadOnlySequence<byte> buffer, out ProxyHeader header, out SequencePosition after)
    {
        header = default;
        after = buffer.Start;
        if (buffer.IsEmpty)
        {
            return false;
        }

        Span<byte> start = stackalloc byte[(int)Math.Min(buffer.Length, LongestLine)];
        buffer.Slice(0, start.Length).CopyTo(start);
        if (Agrees(start, Signature))
        {
            return TryReadBlock(buffer, start, out header, out after);
        }

        return Agrees(start, Line)
            ? TryReadLine(buffer, start, out header, out after)
            : throw new ProxyHeaderException("it did not begin with a PROXY protocol header: turn the header on in the balancer");
    }

    /// <summary>Whether two runs of bytes agree as far as the shorter goes.</summary>
    private static bool Agrees(ReadOnlySpan<byte> start, ReadOnlySpan<byte> expected)
    {
        var length = Math.Min(start.Length, expected.Length);
        return length > 0 && start[..length].SequenceEqual(expected[..length]);
    }

    /// <summary>Version 2.</summary>
    private static bool TryReadBlock(ReadOnlySequence<byte> buffer, ReadOnlySpan<byte> start, out ProxyHeader header, out SequencePosition after)
    {
        header = default;
        after = buffer.Start;
        if (start.Length < FixedLength)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(start[14..]);
        if (length > MostAfter)
        {
            throw new ProxyHeaderException($"its PROXY protocol header is {length} bytes long, and at most {MostAfter} are read");
        }

        if (buffer.Length < FixedLength + length)
        {
            return false;
        }

        var body = buffer.Slice(FixedLength, length).ToArray();
        header = (start[12], start[13]) switch
        {
            // The balancer's own connection: a health check. It says nothing of any client.
            (0x20, _) => new ProxyHeader(null),
            (0x21, 0x11) when length >= 12 => new ProxyHeader(new IPEndPoint(new IPAddress(body.AsSpan(0, 4)), BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(8)))),
            (0x21, 0x21) when length >= 36 => new ProxyHeader(new IPEndPoint(new IPAddress(body.AsSpan(0, 16)), BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(32)))),
            (0x21, 0x11 or 0x21) => throw new ProxyHeaderException("its PROXY protocol header is too short for the addresses it says it holds"),
            (0x21, _) => throw new ProxyHeaderException("its PROXY protocol header names no TCP client"),
            _ => throw new ProxyHeaderException("its PROXY protocol header is of a version or a command this server does not know"),
        };
        after = buffer.GetPosition(FixedLength + length);
        return true;
    }

    /// <summary>Version 1: <c>PROXY TCP4 198.51.100.7 10.0.0.9 56324 1433</c>, and a line end.</summary>
    private static bool TryReadLine(ReadOnlySequence<byte> buffer, ReadOnlySpan<byte> start, out ProxyHeader header, out SequencePosition after)
    {
        header = default;
        after = buffer.Start;
        var end = start.IndexOf("\r\n"u8);
        if (end < 0)
        {
            return start.Length < LongestLine
                ? false
                : throw new ProxyHeaderException("its PROXY protocol header has no line end where one must be");
        }

        var words = Encoding.ASCII.GetString(start[..end]).Split(' ');
        header = words switch
        {
            ["PROXY", "TCP4" or "TCP6", var client, _, var port, _] when Endpoint(words[1], client, port) is { } endpoint => new ProxyHeader(endpoint),
            ["PROXY", "UNKNOWN", ..] => throw new ProxyHeaderException("its PROXY protocol header names no TCP client"),
            _ => throw new ProxyHeaderException("its PROXY protocol header could not be read"),
        };
        after = buffer.GetPosition(end + 2);
        return true;
    }

    private static IPEndPoint? Endpoint(string family, string address, string port)
    {
        // A dotted address is written with four numbers: .NET also reads "1" as 0.0.0.1.
        var written = family == "TCP4"
            ? address.Count(c => c == '.') == 3 && !address.Contains(':', StringComparison.Ordinal)
            : address.Contains(':', StringComparison.Ordinal);
        return written && IPAddress.TryParse(address, out var client) && ushort.TryParse(port, out var number)
            ? new IPEndPoint(client, number)
            : null;
    }
}
