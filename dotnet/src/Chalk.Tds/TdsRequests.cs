using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Chalk.Catalog;

namespace Chalk.Tds;

/// <summary>One parameter of a procedure call: its name, with its <c>@</c>, and its value as a .NET value.</summary>
/// <param name="Name">Its name, or empty where the client sent none.</param>
/// <param name="Value">Its value.</param>
/// <param name="Output">Whether the client asks for it back.</param>
/// <param name="Scale">For a decimal, how many digits after the point it was sent with.</param>
internal sealed record TdsParameter(string Name, object? Value, bool Output, byte Scale = 0)
{
    /// <summary>
    /// The type it was sent as, where a conversion to a whole number starts from another: a number that can have
    /// a fraction, or text. Its precision is the most there is, so that a statement is not planned again for each
    /// length of number.
    /// </summary>
    public ChalkType? Sent => Value switch
    {
        decimal => ChalkType.Decimal(38, Scale, nullable: true),
        double => ChalkType.Float64(nullable: true),
        float => ChalkType.Float32(nullable: true),
        string => ChalkType.String(nullable: true),
        _ => null,
    };
}

/// <summary>A procedure call: the procedure, by name or by SQL Server's number for it, and its parameters.</summary>
internal sealed record TdsRpc(string? Name, ushort? Number, IReadOnlyList<TdsParameter> Parameters)
{
    public const ushort ExecuteSql = 10;
    public const ushort Prepare = 11;
    public const ushort Execute = 12;
    public const ushort PrepareAndExecute = 13;
    public const ushort Unprepare = 15;

    /// <summary>The procedure's number, also for a client that calls it by name.</summary>
    public ushort? Procedure => Number ?? Name?.ToLowerInvariant() switch
    {
        "sp_executesql" => ExecuteSql,
        "sp_prepare" => Prepare,
        "sp_execute" => Execute,
        "sp_prepexec" => PrepareAndExecute,
        "sp_unprepare" => Unprepare,
        _ => null,
    };
}

/// <summary>Reads the requests a client sends once it has logged in.</summary>
internal static class TdsRequests
{
    /// <summary>The text of a SQL batch.</summary>
    public static string Batch(ReadOnlySpan<byte> payload) =>
        Encoding.Unicode.GetString(SkipHeaders(payload));

    public static TdsRpc Rpc(ReadOnlySpan<byte> payload)
    {
        var reader = new Reader(SkipHeaders(payload));
        string? name = null;
        ushort? number = null;
        var length = reader.UInt16();
        if (length == 0xFFFF)
        {
            number = reader.UInt16();
        }
        else
        {
            name = reader.Chars(length);
        }

        reader.UInt16();
        var parameters = new List<TdsParameter>();
        while (!reader.AtEnd)
        {
            var next = reader.Peek();
            if (next is 0x80 or 0xFF or 0xFE)
            {
                throw new TdsRefusal("Several procedure calls in one request are not supported: send them one at a time.");
            }

            var parameterName = reader.Chars(reader.Byte());
            var status = reader.Byte();
            parameters.Add(new TdsParameter(parameterName, Value(ref reader, out var scale), (status & 0x01) != 0, scale));
        }

        return new TdsRpc(name, number, parameters);
    }

    /// <summary>
    /// The names in a statement's parameter declarations, in order: <c>@P0</c> and <c>@P1</c> of
    /// <c>@P0 decimal(38,2),@P1 nvarchar(4000)</c>. The types are not read: a value carries its own.
    /// </summary>
    public static IReadOnlyList<string> DeclaredNames(string? declarations)
    {
        var names = new List<string>();
        var text = declarations ?? string.Empty;
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && (text[i] != ',' || depth > 0))
            {
                depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
                continue;
            }

            var one = text[start..i].Trim();
            if (one.Length > 0)
            {
                var end = one.IndexOfAny([' ', '\t', '\r', '\n']);
                names.Add(end < 0 ? one : one[..end]);
            }

            start = i + 1;
        }

        return names;
    }

    /// <summary>The message without the headers a request begins with: a transaction descriptor, and the like.</summary>
    private static ReadOnlySpan<byte> SkipHeaders(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
        {
            return payload;
        }

        var total = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        return total >= 4 && total <= payload.Length ? payload[(int)total..] : payload;
    }

    private static object? Value(ref Reader reader, out byte decimals)
    {
        decimals = 0;
        var type = reader.Byte();
        switch (type)
        {
            case 0x1F:
                return null;
            case 0x30:
                return (short)reader.Byte();
            case 0x32:
                return reader.Byte() != 0;
            case 0x34:
                return reader.Int16();
            case 0x38:
                return reader.Int32();
            case 0x7F:
                return reader.Int64();
            case 0x3B:
                return BitConverter.Int32BitsToSingle(reader.Int32());
            case 0x3E:
                return BitConverter.Int64BitsToDouble(reader.Int64());
            case 0x3D:
                return OldDateTime(reader.Bytes(8));

            case 0x26:
            {
                reader.Byte();
                return reader.Byte() switch
                {
                    0 => null,
                    1 => (short)reader.Byte(),
                    2 => reader.Int16(),
                    4 => reader.Int32(),
                    8 => reader.Int64(),
                    var n => throw new TdsProtocolException($"An integer parameter is {n} bytes long."),
                };
            }

            case 0x68:
                reader.Byte();
                return reader.Byte() == 0 ? null : reader.Byte() != 0;

            case 0x6D:
            {
                reader.Byte();
                return reader.Byte() switch
                {
                    0 => null,
                    4 => BitConverter.Int32BitsToSingle(reader.Int32()),
                    8 => BitConverter.Int64BitsToDouble(reader.Int64()),
                    var n => throw new TdsProtocolException($"A float parameter is {n} bytes long."),
                };
            }

            case 0x6F:
            {
                reader.Byte();
                var n = reader.Byte();
                return n switch
                {
                    0 => null,
                    8 => OldDateTime(reader.Bytes(8)),
                    _ => throw new TdsRefusal("A smalldatetime parameter is not supported: send datetime2."),
                };
            }

            case 0x24:
            {
                reader.Byte();
                var n = reader.Byte();
                return n == 0 ? null : new Guid(reader.Bytes(n));
            }

            case 0x6A or 0x6C:
            {
                reader.Byte();
                reader.Byte();
                var scale = decimals = reader.Byte();
                var n = reader.Byte();
                if (n == 0)
                {
                    return null;
                }

                var positive = reader.Byte() != 0;
                var magnitude = new BigInteger(reader.Bytes(n - 1), isUnsigned: true, isBigEndian: false);
                try
                {
                    var whole = (decimal)(positive ? magnitude : -magnitude);
                    for (var i = 0; i < scale; i++)
                    {
                        whole /= 10m;
                    }

                    return whole;
                }
                catch (OverflowException)
                {
                    throw new TdsRefusal(
                        "A decimal parameter past 28 digits is not supported yet: write the value in the statement.");
                }
            }

            case 0x28:
            {
                var n = reader.Byte();
                return n == 0 ? null : DateOnly.FromDayNumber(Day(reader.Bytes(3)));
            }

            case 0x29:
            {
                var scale = reader.Byte();
                var n = reader.Byte();
                return n == 0 ? null : new TimeOnly(TimeTicks(reader.Bytes(n), scale));
            }

            case 0x2A:
            {
                var scale = reader.Byte();
                var n = reader.Byte();
                if (n == 0)
                {
                    return null;
                }

                var time = TimeTicks(reader.Bytes(n - 3), scale);
                return DateOnly.FromDayNumber(Day(reader.Bytes(3))).ToDateTime(new TimeOnly(time));
            }

            case 0x2B:
            {
                var scale = reader.Byte();
                var n = reader.Byte();
                if (n == 0)
                {
                    return null;
                }

                var time = TimeTicks(reader.Bytes(n - 5), scale);
                var utc = DateOnly.FromDayNumber(Day(reader.Bytes(3))).ToDateTime(new TimeOnly(time), DateTimeKind.Utc);
                var offset = TimeSpan.FromMinutes(reader.Int16());
                return new DateTimeOffset(utc).ToOffset(offset);
            }

            case 0xE7 or 0xEF:
            {
                var max = reader.UInt16();
                reader.Bytes(5);
                var bytes = Long(ref reader, max);
                return bytes is null ? null : Encoding.Unicode.GetString(bytes);
            }

            case 0xA7 or 0xAF:
            {
                var max = reader.UInt16();
                reader.Bytes(5);
                var bytes = Long(ref reader, max);
                return bytes is null ? null : Encoding.Latin1.GetString(bytes);
            }

            case 0xA5 or 0xAD:
            {
                var max = reader.UInt16();
                return Long(ref reader, max);
            }

            default:
                throw new TdsRefusal($"A parameter of TDS type 0x{type:X2} is not supported.");
        }
    }

    /// <summary>A value with a two-byte length before it, or in chunks when its type is unbounded.</summary>
    private static byte[]? Long(ref Reader reader, ushort max)
    {
        if (max != 0xFFFF)
        {
            var length = reader.UInt16();
            return length == 0xFFFF ? null : reader.Bytes(length).ToArray();
        }

        var total = reader.UInt64();
        if (total == 0xFFFF_FFFF_FFFF_FFFF)
        {
            return null;
        }

        using var value = new MemoryStream();
        while (true)
        {
            var chunk = reader.Int32();
            if (chunk == 0)
            {
                return value.ToArray();
            }

            value.Write(reader.Bytes(chunk));
        }
    }

    private static int Day(ReadOnlySpan<byte> bytes) => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);

    private static long TimeTicks(ReadOnlySpan<byte> bytes, int scale)
    {
        long value = 0;
        for (var i = bytes.Length - 1; i >= 0; i--)
        {
            value = (value << 8) | bytes[i];
        }

        for (var i = scale; i < 7; i++)
        {
            value *= 10;
        }

        return value;
    }

    /// <summary>SQL Server's older datetime: days since 1900, and three-hundredths of a second.</summary>
    private static DateTime OldDateTime(ReadOnlySpan<byte> bytes)
    {
        var days = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        var ticks = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        return new DateTime(1900, 1, 1).AddDays(days).AddTicks((long)Math.Round(ticks * (10_000_000 / 300.0)));
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _at;

        public readonly bool AtEnd => _at >= _data.Length;

        public readonly byte Peek() => _data[_at];

        public byte Byte() => Bytes(1)[0];

        public short Int16() => BinaryPrimitives.ReadInt16LittleEndian(Bytes(2));

        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2));

        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));

        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));

        public ulong UInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Bytes(8));

        public string Chars(int count) => Encoding.Unicode.GetString(Bytes(count * 2));

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count < 0 || _at + count > _data.Length)
            {
                throw new TdsProtocolException("A request ends in the middle of a value.");
            }

            var slice = _data.Slice(_at, count);
            _at += count;
            return slice;
        }
    }
}
