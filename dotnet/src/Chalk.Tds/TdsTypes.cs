using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using Chalk.Shared;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// One column of a result as TDS describes it. <see cref="Kind"/> is the kind it is sent as, which is text
/// for a type TDS has no form for; <see cref="Type"/> is the column's own.
/// </summary>
internal sealed record TdsColumn(string Name, TypeKind Kind, int Precision, int Scale, ChalkType Type)
{
    /// <summary>The column's values are written as text by <see cref="TextValues"/>, not as they are held.</summary>
    public bool Converted => Kind == TypeKind.String && Type.Kind != TypeKind.String;

    /// <summary>For a decimal sent as a whole number, how many bytes that number has.</summary>
    public int? WholeBytes { get; init; }
}

/// <summary>
/// ChalkQL's types as TDS carries them. Every column is sent as a nullable type, since TDS's nullable
/// forms carry NULL in the value itself, and text and bytes go as the unbounded types, since ChalkQL's
/// have no declared length. An interval, a list and a composite go as text, in the forms
/// <see cref="TextValues"/> documents: SQL Server has no type for them.
/// </summary>
internal static class TdsTypes
{
    public const byte IntN = 0x26;
    public const byte BitN = 0x68;
    public const byte FloatN = 0x6D;
    public const byte DecimalN = 0x6A;
    public const byte NVarChar = 0xE7;
    public const byte VarBinary = 0xA5;
    public const byte DateN = 0x28;
    public const byte TimeN = 0x29;
    public const byte DateTime2N = 0x2A;
    public const byte DateTimeOffsetN = 0x2B;
    public const byte Guid = 0x24;

    private const int EpochDay = 719_162;
    private const long TicksPerDay = 864_000_000_000;
    private const ulong PlpNull = 0xFFFF_FFFF_FFFF_FFFF;

    /// <summary>Latin1_General, case-insensitive, accent-sensitive: the collation text columns are declared with.</summary>
    public static ReadOnlySpan<byte> Collation => [0x09, 0x04, 0xD0, 0x00, 0x34];

    /// <summary>The column a ChalkQL type is sent as.</summary>
    public static TdsColumn Column(string name, ChalkType type) => type.Kind switch
    {
        TypeKind.Bool or TypeKind.I8 or TypeKind.I16 or TypeKind.I32 or TypeKind.I64 or TypeKind.Fp32 or TypeKind.Fp64
            or TypeKind.String or TypeKind.Binary or TypeKind.Date or TypeKind.Time or TypeKind.Timestamp
            or TypeKind.TimestampTz or TypeKind.Uuid => new TdsColumn(name, type.Kind, 0, 0, type),
        // A decimal of no stated precision is sent at the widest, so that no digit can fail to fit.
        TypeKind.Decimal => new TdsColumn(
            name, type.Kind, type.Precision is > 0 and <= 38 ? type.Precision : 38, Math.Clamp(type.Scale, 0, 38), type),
        TypeKind.IntervalDay or TypeKind.IntervalYear or TypeKind.List or TypeKind.Composite => new TdsColumn(name, TypeKind.String, 0, 0, type),
        _ => throw new TdsRefusal($"The column '{name}' is {type.Kind}, which this endpoint has no way to send."),
    };

    /// <summary>
    /// The column a type is sent as by a statement that reads SQL Server's own tables. Those hold <c>tinyint</c>, which
    /// ChalkQL has as a decimal of three digits, and a client reads its columns as SQL Server types them: so a decimal
    /// with no fraction is sent as a whole number. Where a <c>tinyint</c> meets a wider whole number, in a <c>UNION</c>,
    /// a <c>CASE</c> or a sum, SQL Server gives the wider type, and the digits say which that was: a <c>smallint</c>
    /// has 5, an <c>int</c> 10 and a <c>bigint</c> 19, and adding a <c>tinyint</c> or multiplying by one adds 4 at most.
    /// </summary>
    public static TdsColumn SystemColumn(string name, ChalkType type) => Column(name, type) with
    {
        WholeBytes = type is { Kind: TypeKind.Decimal, Scale: 0 } ? type.Precision switch { 1 or 2 or 3 => 1, 4 or 5 => 2, > 5 and <= 14 => 4, > 14 and <= 23 => 8, _ => null } : null,
    };

    /// <summary>
    /// Refuses rows with a value its column cannot be sent as, before any of them is written: a <c>tinyint</c> is 0 to
    /// 255, and three digits are more. SQL Server refuses such a value too, as an overflow.
    /// </summary>
    public static void Check(IReadOnlyList<TdsColumn> columns, RecordBatch rows)
    {
        for (var c = 0; c < columns.Count; c++)
        {
            if (columns[c].WholeBytes is not { } size)
            {
                continue;
            }

            (string Type, Int128 Least, Int128 Most) holds = size switch
            {
                1 => ("a tinyint", byte.MinValue, byte.MaxValue),
                2 => ("a smallint", short.MinValue, short.MaxValue),
                4 => ("an int", int.MinValue, int.MaxValue),
                _ => ("a bigint", long.MinValue, long.MaxValue),
            };
            var values = (Decimal128Array)rows.Column(c);
            for (var row = 0; row < rows.Length; row++)
            {
                if (!values.IsNull(row) && Unscaled(values, row) is var value && (value < holds.Least || value > holds.Most))
                {
                    throw new TdsRefusal(string.Create(
                        CultureInfo.InvariantCulture,
                        $"A value of the column '{columns[c].Name}' is not from {holds.Least} to {holds.Most}, which is all {holds.Type} holds."));
                }
            }
        }
    }

    /// <summary>The result's columns, as the token that precedes its rows.</summary>
    public static void WriteColumns(TdsWriter writer, IReadOnlyList<TdsColumn> columns)
    {
        writer.Byte(0x81);
        writer.UInt16((ushort)columns.Count);
        foreach (var column in columns)
        {
            writer.UInt32(0);
            // Nullable, and not updatable: nothing here is.
            writer.UInt16(0x0001);
            switch (column.Kind)
            {
                case TypeKind.Bool:
                    writer.Byte(BitN);
                    writer.Byte(1);
                    break;
                case TypeKind.I8 or TypeKind.I16:
                    writer.Byte(IntN);
                    writer.Byte(2);
                    break;
                case TypeKind.I32:
                    writer.Byte(IntN);
                    writer.Byte(4);
                    break;
                case TypeKind.I64:
                    writer.Byte(IntN);
                    writer.Byte(8);
                    break;
                case TypeKind.Fp32:
                    writer.Byte(FloatN);
                    writer.Byte(4);
                    break;
                case TypeKind.Fp64:
                    writer.Byte(FloatN);
                    writer.Byte(8);
                    break;
                case TypeKind.Decimal when column.WholeBytes is { } bytes:
                    writer.Byte(IntN);
                    writer.Byte((byte)bytes);
                    break;
                case TypeKind.Decimal:
                    writer.Byte(DecimalN);
                    writer.Byte((byte)(1 + MagnitudeBytes(column.Precision)));
                    writer.Byte((byte)column.Precision);
                    writer.Byte((byte)column.Scale);
                    break;
                case TypeKind.String:
                    writer.Byte(NVarChar);
                    writer.UInt16(0xFFFF);
                    writer.Bytes(Collation);
                    break;
                case TypeKind.Binary:
                    writer.Byte(VarBinary);
                    writer.UInt16(0xFFFF);
                    break;
                case TypeKind.Date:
                    writer.Byte(DateN);
                    break;
                case TypeKind.Time:
                    writer.Byte(TimeN);
                    writer.Byte(7);
                    break;
                case TypeKind.Timestamp:
                    writer.Byte(DateTime2N);
                    writer.Byte(7);
                    break;
                case TypeKind.TimestampTz:
                    writer.Byte(DateTimeOffsetN);
                    writer.Byte(7);
                    break;
                case TypeKind.Uuid:
                    writer.Byte(Guid);
                    writer.Byte(16);
                    break;
                default:
                    throw new NotSupportedException(column.Kind.ToString());
            }

            writer.ShortText(column.Name);
        }
    }

    /// <summary>One row of <paramref name="batch"/>, as a row token.</summary>
    public static void WriteRow(TdsWriter writer, IReadOnlyList<TdsColumn> columns, RecordBatch batch, int row)
    {
        writer.Byte(0xD1);
        for (var c = 0; c < columns.Count; c++)
        {
            WriteValue(writer, columns[c], batch.Column(c), row);
        }
    }

    private static void WriteValue(TdsWriter writer, TdsColumn column, IArrowArray array, int row)
    {
        var isNull = array.IsNull(row);
        switch (column.Kind)
        {
            case TypeKind.Bool:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(1);
                writer.Byte(((BooleanArray)array).GetValue(row)!.Value ? (byte)1 : (byte)0);
                return;

            case TypeKind.I8 or TypeKind.I16:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(2);
                writer.UInt16((ushort)(array is Int8Array tiny ? tiny.GetValue(row)!.Value : ((Int16Array)array).GetValue(row)!.Value));
                return;

            case TypeKind.I32:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(4);
                writer.Int32(((Int32Array)array).GetValue(row)!.Value);
                return;

            case TypeKind.I64:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(8);
                writer.Int64(((Int64Array)array).GetValue(row)!.Value);
                return;

            case TypeKind.Fp32:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(4);
                writer.Int32(BitConverter.SingleToInt32Bits(((FloatArray)array).GetValue(row)!.Value));
                return;

            case TypeKind.Fp64:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(8);
                writer.Int64(BitConverter.DoubleToInt64Bits(((DoubleArray)array).GetValue(row)!.Value));
                return;

            case TypeKind.Decimal when column.WholeBytes is { } size:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                var whole = (long)Unscaled((Decimal128Array)array, row);
                writer.Byte((byte)size);
                switch (size)
                {
                    case 1:
                        writer.Byte((byte)whole);
                        return;
                    case 2:
                        writer.UInt16((ushort)(short)whole);
                        return;
                    case 4:
                        writer.Int32((int)whole);
                        return;
                    default:
                        writer.Int64(whole);
                        return;
                }

            case TypeKind.Decimal:
                WriteDecimal(writer, column, (Decimal128Array)array, row, isNull);
                return;

            case TypeKind.String:
                if (isNull)
                {
                    writer.UInt64(PlpNull);
                    return;
                }

                var text = array switch
                {
                    _ when column.Converted => TextValues.Of(array, row, column.Type),
                    StringArray s => s.GetString(row),
                    StringViewArray v => v.GetString(row),
                    _ => throw new NotSupportedException($"Text arrived as {array.GetType().Name}."),
                };
                var encoded = Encoding.Unicode.GetBytes(text);
                WriteLong(writer, encoded);
                return;

            case TypeKind.Binary:
                if (isNull)
                {
                    writer.UInt64(PlpNull);
                    return;
                }

                WriteLong(writer, array switch
                {
                    BinaryArray b => b.GetBytes(row),
                    BinaryViewArray v => v.GetBytes(row),
                    _ => throw new NotSupportedException($"Bytes arrived as {array.GetType().Name}."),
                });
                return;

            case TypeKind.Date:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                writer.Byte(3);
                WriteDay(writer, ((Date32Array)array).GetValue(row)!.Value + EpochDay);
                return;

            case TypeKind.Time:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                var time = (Time64Array)array;
                var unit = ((Time64Type)time.Data.DataType).Unit;
                writer.Byte(5);
                WriteTimeOfDay(writer, ToTicks(time.GetValue(row)!.Value, unit));
                return;

            case TypeKind.Timestamp or TypeKind.TimestampTz:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                var stamps = (TimestampArray)array;
                var ticks = ToTicks(stamps.GetValue(row)!.Value, ((TimestampType)stamps.Data.DataType).Unit);
                var day = Math.DivRem(ticks, TicksPerDay, out var ofDay);
                if (ofDay < 0)
                {
                    ofDay += TicksPerDay;
                    day--;
                }

                writer.Byte(column.Kind == TypeKind.Timestamp ? (byte)8 : (byte)10);
                WriteTimeOfDay(writer, ofDay);
                WriteDay(writer, (int)day + EpochDay);
                if (column.Kind == TypeKind.TimestampTz)
                {
                    // An instant, sent as its UTC wall-clock time at offset zero.
                    writer.UInt16(0);
                }

                return;

            case TypeKind.Uuid:
                if (isNull)
                {
                    writer.Byte(0);
                    return;
                }

                // ChalkQL keeps a UUID's bytes in the order it is written; SQL Server's wire order is .NET's.
                writer.Byte(16);
                Span<byte> bytes = stackalloc byte[16];
                new System.Guid(((Apache.Arrow.Arrays.FixedSizeBinaryArray)array).GetBytes(row), bigEndian: true).TryWriteBytes(bytes);
                writer.Bytes(bytes);
                return;

            default:
                throw new NotSupportedException(column.Kind.ToString());
        }
    }

    private static void WriteDecimal(TdsWriter writer, TdsColumn column, Decimal128Array array, int row, bool isNull)
    {
        if (isNull)
        {
            writer.Byte(0);
            return;
        }

        var value = Unscaled(array, row);
        var negative = value < 0;
        var magnitude = (UInt128)(negative ? -value : value);
        var length = MagnitudeBytes(column.Precision);
        if (length < 16 && magnitude >> (length * 8) != 0)
        {
            throw new InvalidOperationException($"A value of '{column.Name}' has more digits than its declared precision of {column.Precision}.");
        }

        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(bytes, magnitude);
        writer.Byte((byte)(1 + length));
        writer.Byte(negative ? (byte)0 : (byte)1);
        writer.Bytes(bytes[..length]);
    }

    /// <summary>A decimal's digits, as the whole number they are without the point.</summary>
    private static Int128 Unscaled(Decimal128Array array, int row)
    {
        var raw = array.ValueBuffer.Span.Slice((array.Offset + row) * 16, 16);
        return new Int128(BinaryPrimitives.ReadUInt64LittleEndian(raw[8..]), BinaryPrimitives.ReadUInt64LittleEndian(raw));
    }

    /// <summary>How many bytes a decimal's digits take on the wire, by its precision.</summary>
    internal static int MagnitudeBytes(int precision) => precision switch
    {
        <= 9 => 4,
        <= 19 => 8,
        <= 28 => 12,
        _ => 16,
    };

    private static void WriteLong(TdsWriter writer, ReadOnlySpan<byte> value)
    {
        writer.UInt64((ulong)value.Length);
        if (value.Length > 0)
        {
            writer.UInt32((uint)value.Length);
            writer.Bytes(value);
        }

        writer.UInt32(0);
    }

    private static void WriteDay(TdsWriter writer, int daysSinceYearOne)
    {
        writer.Byte((byte)daysSinceYearOne);
        writer.Byte((byte)(daysSinceYearOne >> 8));
        writer.Byte((byte)(daysSinceYearOne >> 16));
    }

    private static void WriteTimeOfDay(TdsWriter writer, long ticks)
    {
        for (var i = 0; i < 5; i++)
        {
            writer.Byte((byte)(ticks >> (8 * i)));
        }
    }

    /// <summary>A count of seconds, milliseconds, microseconds or nanoseconds as 100-nanosecond ticks, the finest TDS carries.</summary>
    private static long ToTicks(long value, TimeUnit unit) => unit switch
    {
        TimeUnit.Second => value * 10_000_000,
        TimeUnit.Millisecond => value * 10_000,
        TimeUnit.Microsecond => value * 10,
        _ => (value / 100) - (value % 100 < 0 ? 1 : 0),
    };
}
