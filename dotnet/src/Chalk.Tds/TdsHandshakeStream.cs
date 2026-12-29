using System.Buffers.Binary;

namespace Chalk.Tds;

/// <summary>
/// The stream TLS is negotiated over. For TDS 7.x the TLS handshake travels inside TDS pre-login packets;
/// once it is done, TLS records travel on the socket as they are, with every later TDS packet inside them.
/// So this stream wraps and unwraps while the handshake lasts, and passes bytes through afterwards.
/// </summary>
internal sealed class TdsHandshakeStream(Stream inner) : Stream
{
    private readonly byte[] _header = new byte[TdsTransport.HeaderLength];
    private int _leftInPacket;
    private bool _handshaking = true;

    /// <summary>The handshake is over: from here on bytes pass through untouched.</summary>
    public void Complete() => _handshaking = false;

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_handshaking)
        {
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        if (_leftInPacket == 0)
        {
            var got = 0;
            while (got < _header.Length)
            {
                var read = await inner.ReadAsync(_header.AsMemory(got), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return 0;
                }

                got += read;
            }

            if (_header[0] != TdsMessageType.PreLogin)
            {
                throw new TdsProtocolException("The TLS handshake was interrupted by a packet that does not carry it.");
            }

            _leftInPacket = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(2)) - TdsTransport.HeaderLength;
            if (_leftInPacket <= 0)
            {
                throw new TdsProtocolException("A packet of the TLS handshake carries nothing.");
            }
        }

        var take = Math.Min(buffer.Length, _leftInPacket);
        var count = await inner.ReadAsync(buffer[..take], cancellationToken).ConfigureAwait(false);
        _leftInPacket -= count;
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_handshaking)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }

        const int Room = 4096 - TdsTransport.HeaderLength;
        var packet = new byte[4096];
        while (buffer.Length > 0)
        {
            var take = Math.Min(Room, buffer.Length);
            packet[0] = TdsMessageType.PreLogin;
            packet[1] = 0x01;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)(TdsTransport.HeaderLength + take));
            packet[4] = packet[5] = packet[7] = 0;
            packet[6] = 0;
            buffer[..take].CopyTo(packet.AsMemory(TdsTransport.HeaderLength));
            await inner.WriteAsync(packet.AsMemory(0, TdsTransport.HeaderLength + take), cancellationToken).ConfigureAwait(false);
            buffer = buffer[take..];
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>A stream whose first byte can be looked at before anything reads it.</summary>
internal sealed class PrefixedStream(Stream inner) : Stream
{
    private readonly byte[] _first = new byte[1];
    private bool _held;

    /// <summary>The first byte, which the next read still returns; null when the stream ended before one came.</summary>
    public async ValueTask<byte?> PeekAsync(CancellationToken ct)
    {
        if (!_held)
        {
            if (await inner.ReadAsync(_first, ct).ConfigureAwait(false) == 0)
            {
                return null;
            }

            _held = true;
        }

        return _first[0];
    }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_held && buffer.Length > 0)
        {
            buffer.Span[0] = _first[0];
            _held = false;
            return ValueTask.FromResult(1);
        }

        return inner.ReadAsync(buffer, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
