using System.Buffers.Binary;
using System.Text;

namespace Chalk.Tds;

/// <summary>What a client says before it logs in: above all, whether it will encrypt.</summary>
internal sealed class PreLogin
{
    public const byte EncryptOff = 0x00;
    public const byte EncryptOn = 0x01;
    public const byte EncryptNotSupported = 0x02;
    public const byte EncryptRequired = 0x03;

    /// <summary>The client's encryption option; <see cref="EncryptOff"/> when it sent none.</summary>
    public byte Encryption { get; private init; }

    public static PreLogin Parse(ReadOnlySpan<byte> payload)
    {
        byte encryption = EncryptOff;
        var at = 0;
        while (at < payload.Length && payload[at] != 0xFF)
        {
            if (at + 5 > payload.Length)
            {
                throw new TdsProtocolException("The pre-login message's option list is cut short.");
            }

            var token = payload[at];
            var offset = BinaryPrimitives.ReadUInt16BigEndian(payload[(at + 1)..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(payload[(at + 3)..]);
            if (offset + length > payload.Length)
            {
                throw new TdsProtocolException("A pre-login option points past the end of its message.");
            }

            if (token == 0x01 && length >= 1)
            {
                encryption = payload[offset];
            }

            at += 5;
        }

        return new PreLogin { Encryption = encryption };
    }

    /// <summary>The server's answer: its version, the encryption it will use, and no instance, thread or MARS.</summary>
    public static byte[] Response(byte encryption, Version version)
    {
        // Five options of five bytes each, and the terminator: the data starts at 26.
        ReadOnlySpan<(byte Token, byte Length)> options = [(0x00, 6), (0x01, 1), (0x02, 1), (0x03, 0), (0x04, 1)];
        var message = new byte[26 + 9];
        var header = 0;
        var data = 26;
        foreach (var (token, length) in options)
        {
            message[header] = token;
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(header + 1), (ushort)data);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(header + 3), length);
            header += 5;
            data += length;
        }

        message[header] = 0xFF;
        message[26] = (byte)version.Major;
        message[27] = (byte)version.Minor;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(28), (ushort)Math.Max(0, version.Build));
        message[32] = encryption;
        message[33] = 0x00;
        message[34] = 0x00;
        return message;
    }
}

/// <summary>A client's login record (LOGIN7): who it says it is and what it asks for.</summary>
internal sealed class Login7
{
    public uint TdsVersion { get; private init; }

    public int PacketSize { get; private init; }

    public string HostName { get; private init; } = string.Empty;

    public string UserName { get; private init; } = string.Empty;

    /// <summary>The password, as the client typed it. Never logged, and never kept after the login.</summary>
    public string Password { get; private init; } = string.Empty;

    public string AppName { get; private init; } = string.Empty;

    /// <summary>The server name the client was given: what its user typed as the server.</summary>
    public string ServerName { get; private init; } = string.Empty;

    public string InterfaceName { get; private init; } = string.Empty;

    public string Database { get; private init; } = string.Empty;

    /// <summary>The client asks to log in with the operating system's identity, not a user name and password.</summary>
    public bool Integrated { get; private init; }

    /// <summary>The first token of that sign-in; empty when the client asks for none.</summary>
    public byte[] Sspi { get; private init; } = [];

    /// <summary>The client sent an extension block, so it expects the server's acknowledgement of one.</summary>
    public bool HasExtension { get; private init; }

    /// <summary>The client offers a federated (Microsoft account) login.</summary>
    public bool Federated { get; private init; }

    public static Login7 Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 94)
        {
            throw new TdsProtocolException("The login record is shorter than its fixed part.");
        }

        string Text(ReadOnlySpan<byte> payload, int at)
        {
            var offset = BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
            var chars = BinaryPrimitives.ReadUInt16LittleEndian(payload[(at + 2)..]);
            if (chars == 0)
            {
                return string.Empty;
            }

            if (offset + (chars * 2) > payload.Length)
            {
                throw new TdsProtocolException("A field of the login record points past its end.");
            }

            return Encoding.Unicode.GetString(payload.Slice(offset, chars * 2));
        }

        string Secret(ReadOnlySpan<byte> payload, int at)
        {
            var offset = BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
            var chars = BinaryPrimitives.ReadUInt16LittleEndian(payload[(at + 2)..]);
            if (chars == 0)
            {
                return string.Empty;
            }

            if (offset + (chars * 2) > payload.Length)
            {
                throw new TdsProtocolException("A field of the login record points past its end.");
            }

            // The password is not encrypted by TDS, only scrambled: TLS is what protects it.
            var clear = new byte[chars * 2];
            for (var i = 0; i < clear.Length; i++)
            {
                var b = (byte)(payload[offset + i] ^ 0xA5);
                clear[i] = (byte)((b << 4) | (b >> 4));
            }

            var text = Encoding.Unicode.GetString(clear);
            Array.Clear(clear);
            return text;
        }

        var flags2 = payload[25];
        var flags3 = payload[27];
        var hasExtension = (flags3 & 0x10) != 0;
        var federated = false;
        if (hasExtension)
        {
            // The extension field holds the offset of a four-byte offset to the feature list.
            var pointer = BinaryPrimitives.ReadUInt16LittleEndian(payload[56..]);
            if (pointer + 4 <= payload.Length)
            {
                var at = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[pointer..]);
                while (at < payload.Length && payload[at] != 0xFF)
                {
                    if (at + 5 > payload.Length)
                    {
                        break;
                    }

                    if (payload[at] == 0x02)
                    {
                        federated = true;
                    }

                    at += 5 + (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[(at + 1)..]);
                }
            }
        }

        // The first token of an operating system sign-in. A length of 65,535 means the longer field has it.
        var sspiAt = BinaryPrimitives.ReadUInt16LittleEndian(payload[78..]);
        int sspiLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[80..]);
        if (sspiLength == ushort.MaxValue && BinaryPrimitives.ReadUInt32LittleEndian(payload[90..]) is > 0 and <= int.MaxValue and var longer)
        {
            sspiLength = (int)longer;
        }

        if (sspiLength > payload.Length - sspiAt)
        {
            throw new TdsProtocolException("The sign-in token of the login record points past its end.");
        }

        return new Login7
        {
            Sspi = sspiLength == 0 ? [] : payload.Slice(sspiAt, sspiLength).ToArray(),
            TdsVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]),
            PacketSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]),
            HostName = Text(payload, 36),
            UserName = Text(payload, 40),
            Password = Secret(payload, 44),
            AppName = Text(payload, 48),
            ServerName = Text(payload, 52),
            InterfaceName = Text(payload, 60),
            Database = Text(payload, 68),
            Integrated = (flags2 & 0x80) != 0,
            HasExtension = hasExtension,
            Federated = federated,
        };
    }
}
