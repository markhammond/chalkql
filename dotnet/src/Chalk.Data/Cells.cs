using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Apache.Arrow;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Data;

/// <summary>
/// One value a reader reads: a column of the current row, or an element of a list in it. The caller has
/// seen it is not NULL.
/// </summary>
/// <param name="Array">The column, or the list's elements.</param>
/// <param name="Row">The value's index in <paramref name="Array"/>.</param>
/// <param name="Type">The value's ChalkQL type.</param>
/// <param name="Name">The column's name, for a refusal.</param>
/// <param name="Element">The element's index in its list, or -1 for a column.</param>
internal readonly record struct Cell(IArrowArray Array, int Row, ChalkType Type, string Name, int Element = -1);

/// <summary>
/// What a value reads as, one rule for a column and for a list's element (design 83 §2.5, §11.2): a
/// getter reads what a parameter of the value's type would bind from. Nothing here allocates but a
/// string, a byte array or the message of a refusal.
/// </summary>
internal static class Cells
{
    public static bool ReadBoolean(in Cell cell, string getter) => cell.Array switch
    {
        BooleanArray a => a.GetValue(cell.Row)!.Value,
        _ => throw Refused(cell, getter),
    };

    public static long ReadInteger(in Cell cell, string getter) => cell.Array switch
    {
        Int8Array a => a.GetValue(cell.Row)!.Value,
        Int16Array a => a.GetValue(cell.Row)!.Value,
        Int32Array a => a.GetValue(cell.Row)!.Value,
        Int64Array a => a.GetValue(cell.Row)!.Value,
        YearMonthIntervalArray a => Months(a, cell.Row),
        _ => throw Refused(cell, getter),
    };

    public static byte ReadByte(in Cell cell, string getter)
    {
        var value = ReadInteger(cell, getter);
        return value is >= byte.MinValue and <= byte.MaxValue ? (byte)value : throw DoesNotFit(cell, "Byte");
    }

    public static sbyte ReadSByte(in Cell cell, string getter)
    {
        var value = ReadInteger(cell, getter);
        return value is >= sbyte.MinValue and <= sbyte.MaxValue ? (sbyte)value : throw DoesNotFit(cell, "SByte");
    }

    public static short ReadInt16(in Cell cell, string getter)
    {
        var value = ReadInteger(cell, getter);
        return value is >= short.MinValue and <= short.MaxValue ? (short)value : throw DoesNotFit(cell, "Int16");
    }

    public static int ReadInt32(in Cell cell, string getter)
    {
        var value = ReadInteger(cell, getter);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : throw DoesNotFit(cell, "Int32");
    }

    public static float ReadSingle(in Cell cell, string getter)
    {
        switch (cell.Array)
        {
            case FloatArray a:
                return a.GetValue(cell.Row)!.Value;
            case DoubleArray a:
                var d = a.GetValue(cell.Row)!.Value;
                return (float)d == d || double.IsNaN(d) ? (float)d : throw DoesNotFit(cell, "Single");
            default:
                if (IsInteger(cell.Array))
                {
                    var v = ReadInteger(cell, getter);
                    var f = (float)v;
                    return f is >= -9.2233720368547758E18f and < 9.2233720368547758E18f && (long)f == v
                        ? f
                        : throw DoesNotFit(cell, "Single");
                }

                throw Refused(cell, getter);
        }
    }

    public static double ReadDouble(in Cell cell, string getter) => cell.Array switch
    {
        DoubleArray a => a.GetValue(cell.Row)!.Value,
        FloatArray a => a.GetValue(cell.Row)!.Value,
        Decimal128Array a => (double)a.GetValue(cell.Row)!.Value,
        _ when IsInteger(cell.Array) => ReadInteger(cell, getter),
        _ => throw Refused(cell, getter),
    };

    public static decimal ReadDecimal(in Cell cell, string getter) => cell.Array switch
    {
        Decimal128Array a => a.GetValue(cell.Row)!.Value,
        DoubleArray a => RoundTrip(cell, a.GetValue(cell.Row)!.Value),
        FloatArray a => RoundTrip(cell, a.GetValue(cell.Row)!.Value),
        _ when IsInteger(cell.Array) => ReadInteger(cell, getter),
        _ => throw Refused(cell, getter),
    };

    public static string ReadString(in Cell cell, string getter) => cell.Type.Kind == TypeKind.String
        ? (string)RecordBatchExtensions.ValueAt(cell.Array, cell.Row)!
        : throw Refused(cell, getter);

    public static char ReadChar(in Cell cell, string getter)
    {
        var text = ReadString(cell, getter);
        return text.Length == 1
            ? text[0]
            : throw new InvalidCastException(
                $"{Subject(cell)} holds {text.Length} characters in this row, and {getter} reads one.");
    }

    public static Guid ReadGuid(in Cell cell, string getter) =>
        cell.Type.Kind == TypeKind.Uuid && cell.Array is Apache.Arrow.Arrays.FixedSizeBinaryArray uuid
            ? RecordBatchExtensions.UuidAt(uuid, cell.Row)
            : throw Refused(cell, getter);

    /// <summary>
    /// A <c>TIMESTAMP</c> as a <see cref="DateTimeKind.Unspecified"/> wall clock, a <c>TIMESTAMP WITH TIME
    /// ZONE</c> as a <see cref="DateTimeKind.Utc"/> instant, and a <c>DATE</c> at midnight.
    /// </summary>
    public static DateTime ReadDateTime(in Cell cell, string getter) => cell.Type.Kind switch
    {
        TypeKind.Timestamp => RecordBatchExtensions.WallClockAt((TimestampArray)cell.Array, cell.Row),
        TypeKind.TimestampTz => RecordBatchExtensions.InstantAt((TimestampArray)cell.Array, cell.Row).UtcDateTime,
        TypeKind.Date => ((Date32Array)cell.Array).GetDateOnly(cell.Row)!.Value.ToDateTime(TimeOnly.MinValue),
        _ => throw Refused(cell, getter),
    };

    public static DateOnly ReadDateOnly(in Cell cell, string getter) => cell.Type.Kind == TypeKind.Date
        ? ((Date32Array)cell.Array).GetDateOnly(cell.Row)!.Value
        : throw Refused(cell, getter);

    public static TimeOnly ReadTimeOnly(in Cell cell, string getter) => cell.Type.Kind == TypeKind.Time
        ? RecordBatchExtensions.TimeAt((Time64Array)cell.Array, cell.Row)
        : throw Refused(cell, getter);

    public static TimeSpan ReadTimeSpan(in Cell cell, string getter) => cell.Type.Kind switch
    {
        TypeKind.IntervalDay when cell.Array is DurationArray duration => duration.GetTimeSpan(cell.Row)!.Value,
        TypeKind.Time => RecordBatchExtensions.TimeAt((Time64Array)cell.Array, cell.Row).ToTimeSpan(),
        _ => throw Refused(cell, getter),
    };

    public static DateTimeOffset ReadDateTimeOffset(in Cell cell, string getter) => cell.Type.Kind == TypeKind.TimestampTz
        ? RecordBatchExtensions.InstantAt((TimestampArray)cell.Array, cell.Row)
        : throw Refused(cell, getter);

    public static byte[] ReadBytes(in Cell cell, string getter) => cell.Type.Kind == TypeKind.Binary && cell.Array is BinaryArray binary
        ? binary.GetBytes(cell.Row).ToArray()
        : throw Refused(cell, getter);

    /// <summary>The value as <typeparamref name="T"/>, boxing nothing for the types a getter reads.</summary>
    public static T Read<T>(in Cell cell, string getter)
    {
        if (typeof(T) == typeof(bool)) return As<bool, T>(ReadBoolean(cell, getter));
        if (typeof(T) == typeof(byte)) return As<byte, T>(ReadByte(cell, getter));
        if (typeof(T) == typeof(sbyte)) return As<sbyte, T>(ReadSByte(cell, getter));
        if (typeof(T) == typeof(short)) return As<short, T>(ReadInt16(cell, getter));
        if (typeof(T) == typeof(int)) return As<int, T>(ReadInt32(cell, getter));
        if (typeof(T) == typeof(long)) return As<long, T>(ReadInteger(cell, getter));
        if (typeof(T) == typeof(float)) return As<float, T>(ReadSingle(cell, getter));
        if (typeof(T) == typeof(double)) return As<double, T>(ReadDouble(cell, getter));
        if (typeof(T) == typeof(decimal)) return As<decimal, T>(ReadDecimal(cell, getter));
        if (typeof(T) == typeof(char)) return As<char, T>(ReadChar(cell, getter));
        if (typeof(T) == typeof(Guid)) return As<Guid, T>(ReadGuid(cell, getter));
        if (typeof(T) == typeof(DateTime)) return As<DateTime, T>(ReadDateTime(cell, getter));
        if (typeof(T) == typeof(DateOnly)) return As<DateOnly, T>(ReadDateOnly(cell, getter));
        if (typeof(T) == typeof(TimeOnly)) return As<TimeOnly, T>(ReadTimeOnly(cell, getter));
        if (typeof(T) == typeof(TimeSpan)) return As<TimeSpan, T>(ReadTimeSpan(cell, getter));
        if (typeof(T) == typeof(DateTimeOffset)) return As<DateTimeOffset, T>(ReadDateTimeOffset(cell, getter));
        if (typeof(T) == typeof(string)) return (T)(object)ReadString(cell, getter);
        if (typeof(T) == typeof(byte[])) return (T)(object)ReadBytes(cell, getter);
        if (cell.Type.Kind == TypeKind.Composite && typeof(T) != typeof(object?[]))
        {
            return Composite<T>(cell);
        }

        return RecordBatchExtensions.ValueAt(cell.Array, cell.Row) is T value ? value : throw Refused(cell, getter);
    }

    /// <summary>
    /// Whether <typeparamref name="T"/> is a nullable value type, worked out once: asked of the runtime on each call,
    /// <see cref="Nullable.GetUnderlyingType"/> allocates its generic arguments, 32 bytes a call.
    /// </summary>
    public static class IsNullable<T>
    {
        public static readonly bool Value = Nullable.GetUnderlyingType(typeof(T)) is not null;
    }

    /// <summary>
    /// The value as <typeparamref name="T"/>, a nullable value type, for a row where it is not NULL: by the same
    /// getters as <see cref="Read{T}"/>, boxing nothing.
    /// </summary>
    public static T ReadNullable<T>(in Cell cell, string getter)
    {
        if (typeof(T) == typeof(bool?)) return As<bool?, T>(ReadBoolean(cell, getter));
        if (typeof(T) == typeof(byte?)) return As<byte?, T>(ReadByte(cell, getter));
        if (typeof(T) == typeof(sbyte?)) return As<sbyte?, T>(ReadSByte(cell, getter));
        if (typeof(T) == typeof(short?)) return As<short?, T>(ReadInt16(cell, getter));
        if (typeof(T) == typeof(int?)) return As<int?, T>(ReadInt32(cell, getter));
        if (typeof(T) == typeof(long?)) return As<long?, T>(ReadInteger(cell, getter));
        if (typeof(T) == typeof(float?)) return As<float?, T>(ReadSingle(cell, getter));
        if (typeof(T) == typeof(double?)) return As<double?, T>(ReadDouble(cell, getter));
        if (typeof(T) == typeof(decimal?)) return As<decimal?, T>(ReadDecimal(cell, getter));
        if (typeof(T) == typeof(char?)) return As<char?, T>(ReadChar(cell, getter));
        if (typeof(T) == typeof(Guid?)) return As<Guid?, T>(ReadGuid(cell, getter));
        if (typeof(T) == typeof(DateTime?)) return As<DateTime?, T>(ReadDateTime(cell, getter));
        if (typeof(T) == typeof(DateOnly?)) return As<DateOnly?, T>(ReadDateOnly(cell, getter));
        if (typeof(T) == typeof(TimeOnly?)) return As<TimeOnly?, T>(ReadTimeOnly(cell, getter));
        if (typeof(T) == typeof(TimeSpan?)) return As<TimeSpan?, T>(ReadTimeSpan(cell, getter));
        if (typeof(T) == typeof(DateTimeOffset?)) return As<DateTimeOffset?, T>(ReadDateTimeOffset(cell, getter));
        return RecordBatchExtensions.ValueAt(cell.Array, cell.Row) is T value ? value : throw Refused(cell, getter);
    }

    /// <summary>
    /// A composite as <typeparamref name="T"/>, through <see cref="RecordBatchExtensions.GetComposite{T}"/>:
    /// its fields matched to <typeparamref name="T"/>'s members by name, value fields read from the
    /// batch's buffers.
    /// </summary>
    public static T Composite<T>(in Cell cell)
    {
        try
        {
            return cell.Array.GetComposite<T>(cell.Row);
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidCastException(
                $"{Subject(cell)} is a composite that a {typeof(T).Name} cannot be read from: {e.Message}", e);
        }
    }

    public static InvalidCastException Refused(in Cell cell, string getter) =>
        new($"{Subject(cell)} is {SqlTypeNames.Of(cell.Type)}, which {getter} does not read. "
            + (cell.Element < 0
                ? $"Read it with {SqlTypeNames.Getter(cell.Type)}."
                : $"Read the list's elements as {SchemaTableExtensions.ClrType(cell.Type).Name}."));

    public static InvalidCastException DoesNotFit(in Cell cell, string type) =>
        new($"{Subject(cell)} holds a value in this row that a {type} cannot hold exactly.");

    public static string Subject(in Cell cell) =>
        cell.Element < 0
            ? $"Column '{cell.Name}'"
            : string.Create(CultureInfo.InvariantCulture, $"Element {cell.Element} of column '{cell.Name}'");

    private static bool IsInteger(IArrowArray array) => array is Int8Array or Int16Array or Int32Array or Int64Array;

    /// <summary>A year-month interval's count of months: an Arrow <c>INTERVAL(YEAR_MONTH)</c> is one Int32.</summary>
    private static int Months(YearMonthIntervalArray array, int row) =>
        MemoryMarshal.Cast<byte, int>(array.Data.Buffers[1].Span)[array.Offset + row];

    private static decimal RoundTrip(in Cell cell, double value) =>
        double.IsFinite(value)
            ? decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
            : throw DoesNotFit(cell, "Decimal");

    private static TTo As<TFrom, TTo>(TFrom value) => Unsafe.As<TFrom, TTo>(ref value);
}
