using System.Buffers;
using System.Buffers.Binary;

namespace Chalk.Tds;

/// <summary>The kinds of TDS message, by the type byte of the packets that carry them.</summary>
internal static class TdsMessageType
{
    public const byte Batch = 0x01;
    public const byte Rpc = 0x03;
    public const byte Response = 0x04;
    public const byte Attention = 0x06;
    public const byte BulkLoad = 0x07;
    public const byte TransactionManager = 0x0E;
    public const byte Login = 0x10;
    public const byte Sspi = 0x11;
    public const byte PreLogin = 0x12;
}

/// <summary>One TDS message: its type, the status bits of its first packet, and its payload with the packet headers removed.</summary>
internal sealed record TdsMessage(byte Type, byte Status, byte[] Payload)
{
    /// <summary>
    /// The client asks for the connection's state to be reset before this request, as a pooled connection
    /// does: with or without keeping its transaction, which here it never has.
    /// </summary>
    public bool ResetsConnection => (Status & 0x18) != 0;
}

/// <summary>
/// Reads and writes TDS messages over a stream. A message travels as one or more packets, each with an
/// eight-byte header: type, status, length, and three fields a server may ignore.
/// </summary>
internal sealed class TdsTransport(Stream stream)
{
    public const int HeaderLength = 8;
    private const byte EndOfMessage = 0x01;

    private readonly byte[] _header = new byte[HeaderLength];
    private byte _packetId;

    /// <summary>The stream packets travel on: the socket at first, then TLS over it.</summary>
    public Stream Stream { get; set; } = stream;

    /// <summary>The most bytes a packet this server writes may hold, header included.</summary>
    public int PacketSize { get; set; } = 4096;

    /// <summary>The next message, or null when the client closed the connection between messages.</summary>
    public async ValueTask<TdsMessage?> ReadMessageAsync(CancellationToken ct)
    {
        var payload = new ArrayBufferWriter<byte>();
        byte type = 0;
        byte status = 0;
        var first = true;
        while (true)
        {
            var read = await ReadUpToAsync(_header, ct).ConfigureAwait(false);
            if (read == 0 && first)
            {
                return null;
            }

            if (read < HeaderLength)
            {
                throw new TdsProtocolException("The connection closed in the middle of a packet header.");
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(2));
            if (length < HeaderLength)
            {
                throw new TdsProtocolException($"A packet says it is {length} bytes long, less than its own header.");
            }

            if (first)
            {
                type = _header[0];
                status = _header[1];
                first = false;
            }
            else if (_header[0] != type)
            {
                throw new TdsProtocolException("A message's packets are of two types.");
            }

            var body = length - HeaderLength;
            if (payload.WrittenCount + body > MaxMessageLength)
            {
                throw new TdsProtocolException($"A message is longer than {MaxMessageLength} bytes.");
            }

            if (body > 0)
            {
                var into = payload.GetMemory(body)[..body];
                if (await ReadUpToAsync(into, ct).ConfigureAwait(false) < body)
                {
                    throw new TdsProtocolException("The connection closed in the middle of a packet.");
                }

                payload.Advance(body);
            }

            if ((_header[1] & EndOfMessage) != 0)
            {
                return new TdsMessage(type, status, payload.WrittenSpan.ToArray());
            }
        }
    }

    /// <summary>
    /// The longest message a client may send. Small until it has logged in, when nothing it sends is long;
    /// then a statement's text and its parameters.
    /// </summary>
    public int MaxMessageLength { get; set; } = BeforeLogin;

    public const int BeforeLogin = 64 * 1024;

    public const int AfterLogin = 16 * 1024 * 1024;

    /// <summary>Writes one whole message, as packets of at most <see cref="PacketSize"/>.</summary>
    public async ValueTask WriteMessageAsync(byte type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var room = PacketSize - HeaderLength;
        var packet = ArrayPool<byte>.Shared.Rent(PacketSize);
        try
        {
            do
            {
                var take = Math.Min(room, payload.Length);
                WriteHeader(packet, type, take == payload.Length, take);
                payload[..take].CopyTo(packet.AsMemory(HeaderLength));
                await Stream.WriteAsync(packet.AsMemory(0, HeaderLength + take), ct).ConfigureAwait(false);
                payload = payload[take..];
            }
            while (payload.Length > 0);
            await Stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    /// <summary>Writes packets from <paramref name="buffered"/> while it holds a whole one, or all of it when <paramref name="final"/>.</summary>
    public async ValueTask WriteResponseAsync(ArrayBufferWriter<byte> buffered, bool final, CancellationToken ct)
    {
        var room = PacketSize - HeaderLength;
        var pending = buffered.WrittenMemory;
        if (!final && pending.Length < room)
        {
            return;
        }

        var packet = ArrayPool<byte>.Shared.Rent(PacketSize);
        try
        {
            if (final && pending.Length == 0)
            {
                // Earlier packets went without the end-of-message mark: an empty one carries it.
                WriteHeader(packet, TdsMessageType.Response, last: true, body: 0);
                await Stream.WriteAsync(packet.AsMemory(0, HeaderLength), ct).ConfigureAwait(false);
            }

            while (pending.Length >= room || (final && pending.Length > 0))
            {
                var take = Math.Min(room, pending.Length);
                var last = final && take == pending.Length;
                WriteHeader(packet, TdsMessageType.Response, last, take);
                pending[..take].CopyTo(packet.AsMemory(HeaderLength));
                await Stream.WriteAsync(packet.AsMemory(0, HeaderLength + take), ct).ConfigureAwait(false);
                pending = pending[take..];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }

        // What is left is less than a packet: keep it at the front for the next call.
        var rest = pending.ToArray();
        buffered.ResetWrittenCount();
        buffered.Write(rest);
        if (final)
        {
            await Stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private void WriteHeader(byte[] packet, byte type, bool last, int body)
    {
        packet[0] = type;
        packet[1] = last ? EndOfMessage : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)(HeaderLength + body));
        packet[4] = 0;
        packet[5] = 0;
        packet[6] = ++_packetId;
        packet[7] = 0;
    }

    private async ValueTask<int> ReadUpToAsync(Memory<byte> into, CancellationToken ct)
    {
        var total = 0;
        while (total < into.Length)
        {
            var read = await Stream.ReadAsync(into[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}

/// <summary>The client sent something that is not TDS as this server reads it: the connection is closed.</summary>
internal sealed class TdsProtocolException(string message) : Exception(message);
