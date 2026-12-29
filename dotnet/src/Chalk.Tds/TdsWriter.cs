using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Chalk.Tds;

/// <summary>Writes the tokens of a TDS response into a buffer, which the transport sends as packets.</summary>
internal sealed class TdsWriter
{
    public const ushort DoneFinal = 0x0000;
    public const ushort DoneMore = 0x0001;
    public const ushort DoneError = 0x0002;
    public const ushort DoneCount = 0x0010;
    public const ushort DoneAttention = 0x0020;

    /// <summary>What a done token says the statement was: a SELECT, the only kind ChalkQL runs.</summary>
    public const ushort Select = 0x00C1;

    public ArrayBufferWriter<byte> Buffer { get; } = new();

    public void Byte(byte value)
    {
        Buffer.GetSpan(1)[0] = value;
        Buffer.Advance(1);
    }

    public void UInt16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Buffer.GetSpan(2), value);
        Buffer.Advance(2);
    }

    public void Int32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(Buffer.GetSpan(4), value);
        Buffer.Advance(4);
    }

    public void UInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Buffer.GetSpan(4), value);
        Buffer.Advance(4);
    }

    public void Int64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(Buffer.GetSpan(8), value);
        Buffer.Advance(8);
    }

    public void UInt64(ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(Buffer.GetSpan(8), value);
        Buffer.Advance(8);
    }

    public void Bytes(ReadOnlySpan<byte> value) => Buffer.Write(value);

    /// <summary>Text with a one-byte count of its characters before it.</summary>
    public void ShortText(string value)
    {
        if (value.Length > 255)
        {
            value = value[..255];
        }

        Byte((byte)value.Length);
        Chars(value);
    }

    /// <summary>Text with a two-byte count of its characters before it.</summary>
    public void LongText(string value)
    {
        if (value.Length > 30_000)
        {
            value = value[..30_000];
        }

        UInt16((ushort)value.Length);
        Chars(value);
    }

    public void Chars(string value)
    {
        var bytes = value.Length * 2;
        Encoding.Unicode.GetBytes(value, Buffer.GetSpan(bytes));
        Buffer.Advance(bytes);
    }

    /// <summary>An environment change whose old and new values are text: the database, the language, the packet size.</summary>
    public void EnvironmentChange(byte kind, string now, string before)
    {
        Byte(0xE3);
        UInt16((ushort)(1 + 1 + (now.Length * 2) + 1 + (before.Length * 2)));
        Byte(kind);
        ShortText(now);
        ShortText(before);
    }

    /// <summary>The collation text is compared and sorted by, as the client is told at login.</summary>
    public void CollationChange()
    {
        Byte(0xE3);
        UInt16(1 + 1 + 5 + 1);
        Byte(7);
        Byte(5);
        Bytes(TdsTypes.Collation);
        Byte(0);
    }

    /// <summary>The acknowledgement a pooled connection's reset gets.</summary>
    public void ResetAcknowledged()
    {
        Byte(0xE3);
        UInt16(3);
        Byte(18);
        Byte(0);
        Byte(0);
    }

    public void LoginAcknowledged(uint tdsVersion, string product, Version version)
    {
        Byte(0xAD);
        UInt16((ushort)(1 + 4 + 1 + (product.Length * 2) + 4));
        Byte(1);
        // The version goes back in the order SQL Server writes it, which is not the order LOGIN7 carries it in.
        Byte((byte)(tdsVersion >> 24));
        Byte((byte)(tdsVersion >> 16));
        Byte((byte)(tdsVersion >> 8));
        Byte((byte)tdsVersion);
        ShortText(product);
        Byte((byte)version.Major);
        Byte((byte)version.Minor);
        Byte((byte)(Math.Max(0, version.Build) >> 8));
        Byte((byte)Math.Max(0, version.Build));
    }

    /// <summary>A token of an operating system sign-in, for the client to go on with or to know the server by.</summary>
    public void SignInToken(ReadOnlySpan<byte> token)
    {
        if (token.Length > ushort.MaxValue)
        {
            throw new TdsProtocolException("A sign-in token is longer than the protocol can carry.");
        }

        Byte(0xED);
        UInt16((ushort)token.Length);
        Bytes(token);
    }

    /// <summary>An acknowledgement of the login's extension block that grants none of what it asked for.</summary>
    public void NoFeatures()
    {
        Byte(0xAE);
        Byte(0xFF);
    }

    public void Error(int number, byte state, byte severity, string message, string server) =>
        Message(0xAA, number, state, severity, message, server);

    public void Info(int number, byte state, byte severity, string message, string server) =>
        Message(0xAB, number, state, severity, message, server);

    public void Done(ushort status, long rows = 0, byte token = 0xFD)
    {
        Byte(token);
        UInt16(status);
        UInt16(Select);
        Int64(rows);
    }

    /// <summary>The status a procedure call returns: always zero here.</summary>
    public void ReturnStatus(int value)
    {
        Byte(0x79);
        Int32(value);
    }

    /// <summary>An integer a procedure call hands back through an output parameter: a prepared statement's handle.</summary>
    public void ReturnedInt(string name, int value)
    {
        Byte(0xAC);
        UInt16(0);
        ShortText(name);
        Byte(0x01);
        UInt32(0);
        UInt16(0);
        Byte(TdsTypes.IntN);
        Byte(4);
        Byte(4);
        Int32(value);
    }

    private void Message(byte token, int number, byte state, byte severity, string message, string server)
    {
        if (message.Length > 30_000)
        {
            message = message[..30_000];
        }

        Byte(token);
        UInt16((ushort)(4 + 1 + 1 + 2 + (message.Length * 2) + 1 + (Math.Min(server.Length, 255) * 2) + 1 + 4));
        Int32(number);
        Byte(state);
        Byte(severity);
        LongText(message);
        ShortText(server);
        ShortText(string.Empty);
        Int32(1);
    }
}
