using System.Globalization;
using System.Text;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Execution.Numeric;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;

namespace Chalk.Execution.Expressions;

/// <summary>
/// Shared shape of the cast nodes: read a lane, convert it, and let
/// <c>CAST_FAILURE_NULL</c> turn a conversion failure into a NULL instead of an error
/// (<c>expr.proto</c>, <c>02-ir.md</c> §6).
/// </summary>
internal abstract class CastExprBase : VectorExprBase
{
    protected CastExprBase(ChalkType type, IVectorExpr operand, CastFailure onFailure)
        : base(type)
    {
        Operand = operand;
        Source = operand.Type;
        OnFailure = onFailure;
    }

    protected IVectorExpr Operand { get; }

    protected ChalkType Source { get; }

    protected CastFailure OnFailure { get; }

    /// <summary>True when the caller should emit NULL rather than rethrow.</summary>
    protected bool Recover(Exception exception) => OnFailure == CastFailure.Null
        && exception is OverflowException or FormatException or ArgumentException;
}

/// <summary>
/// A cast between two fixed-width layouts: every numeric pair, the temporal rescalings, and
/// DATE ↔ TIMESTAMP. The conversion goes through <see cref="decimal"/> when either side is DECIMAL and
/// through <see cref="double"/> when either side is approximate, which keeps the matrix to one method.
/// </summary>
internal sealed class FixedCastExpr : CastExprBase
{
    public FixedCastExpr(ChalkType type, IVectorExpr operand, CastFailure onFailure)
        : base(type, operand, onFailure)
    {
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = Operand.Evaluate(context);
        var length = context.Length;
        var bits = BeginInheritedValidity(length, operand, context.SelectionMask);
        var result = Scratch.RawValues(length);
        for (var i = 0; i < length; i++)
        {
            var lane = result.Slice(i * Width, Width);
            if (!BitUtility.GetBit(bits, i))
            {
                lane.Clear();
                continue;
            }

            try
            {
                Convert(operand, i, lane);
            }
            catch (Exception exception) when (Recover(exception))
            {
                BitUtility.ClearBit(bits, i);
                lane.Clear();
            }
        }

        var nulls = Validity.CountNulls(bits, length);
        if (nulls == 0)
        {
            Scratch.NoValidity();
        }

        return Scratch.Finish(length, nulls);
    }

    private void Convert(in Vector operand, int row, Span<byte> lane)
    {
        if (Source.Kind == TypeKind.Decimal && ColumnKinds.IsFloatingPoint(Type.Kind))
        {
            // F137: the nearest double or float of the exact value, wider than System.Decimal or not.
            var unscaled = Decimals.ReadUnscaled(RawLanes.From(operand, 16)[row]);
            if (Kind == ColumnKind.Double)
            {
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, Decimals.ToDouble(unscaled, Source.Scale));
            }
            else
            {
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, Decimals.ToSingle(unscaled, Source.Scale));
            }

            return;
        }

        if (ColumnKinds.IsFloatingPoint(Source.Kind) && Type.Kind == TypeKind.Decimal)
        {
            // F135: the double's exact value, rounded half away from zero to the declared scale.
            Decimals.WriteUnscaled(
                lane,
                Decimals.FromDouble(NumberLanes.ReadDouble(operand, row, Source), Type.Precision, Type.Scale));
            return;
        }

        if (Source.Kind == TypeKind.Decimal || Type.Kind == TypeKind.Decimal)
        {
            var value = Source.Kind == TypeKind.Decimal
                ? Decimals.Read(RawLanes.From(operand, 16)[row], Source.Scale)
                : NumberLanes.ReadDecimal(operand, row, Source);
            NumberLanes.WriteDecimal(Kind, Type, value, lane);
            return;
        }

        if (ColumnKinds.IsFloatingPoint(Source.Kind) || ColumnKinds.IsFloatingPoint(Type.Kind))
        {
            NumberLanes.WriteDouble(Kind, Type, NumberLanes.ReadDouble(operand, row, Source), lane);
            return;
        }

        NumberLanes.WriteInteger(Kind, Type, ReadInteger(operand, row), lane);
    }

    /// <summary>
    /// Reads an exact lane as an int64. DATE ↔ TIMESTAMP and the timestamp rescalings happen here:
    /// they are integer conversions on the storage, exactly as <c>02-ir.md</c> §6 documents.
    /// </summary>
    private long ReadInteger(in Vector operand, int row)
    {
        var raw = NumberLanes.ReadInteger(operand, row, Source);
        if (!IrTypes.IsTemporal(Source.Kind) && !IrTypes.IsTemporal(Type.Kind))
        {
            return raw;
        }

        return TemporalConversions.Convert(raw, Source, Type);
    }
}

/// <summary>
/// A cast whose target is STRING: the numeric and boolean spellings of <c>02-ir.md</c> §6, and a date,
/// a time or a timestamp, with a time zone or without, as <see cref="TemporalText"/> writes one (F193). A UUID
/// is its 36 characters in lower case.
/// </summary>
internal sealed class CastToStringExpr : CastExprBase
{
    private byte[] _buffer = new byte[64];

    public CastToStringExpr(ChalkType type, IVectorExpr operand, CastFailure onFailure)
        : base(type, operand, onFailure)
    {
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = Operand.Evaluate(context);
        var length = context.Length;
        Scratch.BeginVarLen(length, nullable: true);
        for (var i = 0; i < length; i++)
        {
            if (!IsValidAt(operand, i))
            {
                Scratch.AppendNull();
                continue;
            }

            int written;
            try
            {
                written = Format(operand, i);
            }
            catch (Exception exception) when (Recover(exception))
            {
                Scratch.AppendNull();
                continue;
            }

            Scratch.AppendValue(_buffer.AsSpan(0, written));
        }

        return Scratch.FinishVarLen();
    }

    private int Format(in Vector operand, int row)
    {
        switch (Source.Kind)
        {
            // A buffer of 64 holds the longest of these, so none is written twice.
            case TypeKind.Date:
                return TemporalText.WriteDate(_buffer, NumberLanes.ReadInteger(operand, row, Source));
            case TypeKind.Time:
                return TemporalText.WriteTime(_buffer, NumberLanes.ReadInteger(operand, row, Source));
            case TypeKind.Timestamp:
                return TemporalText.WriteTimestamp(_buffer, NumberLanes.ReadInteger(operand, row, Source), Source.Precision);
            case TypeKind.TimestampTz:
                return TemporalText.WriteInstant(_buffer, NumberLanes.ReadInteger(operand, row, Source), Source.Precision);
            case TypeKind.Uuid:
                ClrStorage.UuidOf(RawLanes.From(operand, 16)[row]).TryFormat(_buffer, out var characters);
                return characters;
        }

        while (true)
        {
            var span = _buffer.AsSpan();
            int written;
            var formatted = Source.Kind switch
            {
                TypeKind.Bool => TryLiteral(span, Lanes<byte>.From(operand)[row] != 0, out written),
                TypeKind.Fp32 => Lanes<float>.From(operand)[row]
                    .TryFormat(span, out written, default, CultureInfo.InvariantCulture),
                TypeKind.Fp64 => Lanes<double>.From(operand)[row]
                    .TryFormat(span, out written, default, CultureInfo.InvariantCulture),
                TypeKind.Decimal => Decimals.Read(RawLanes.From(operand, 16)[row], Source.Scale)
                    .TryFormat(span, out written, default, CultureInfo.InvariantCulture),
                _ => NumberLanes.ReadInteger(operand, row, Source)
                    .TryFormat(span, out written, default, CultureInfo.InvariantCulture),
            };

            if (formatted)
            {
                return written;
            }

            _buffer = new byte[_buffer.Length * 2];
        }
    }

    private static bool TryLiteral(Span<byte> span, bool value, out int written)
    {
        var text = value ? "true"u8 : "false"u8;
        written = text.Length;
        if (span.Length < written)
        {
            return false;
        }

        text.CopyTo(span);
        return true;
    }
}

/// <summary>
/// A cast whose source is STRING: SQL literal syntax with leading and trailing spaces allowed, and
/// ISO 8601 / SQL forms for the temporal targets (<c>02-ir.md</c> §6).
/// </summary>
internal sealed class CastFromStringExpr : CastExprBase
{
    private char[] _chars = new char[64];

    public CastFromStringExpr(ChalkType type, IVectorExpr operand, CastFailure onFailure)
        : base(type, operand, onFailure)
    {
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = Operand.Evaluate(context);
        var length = context.Length;
        var bits = BeginInheritedValidity(length, operand, context.SelectionMask);
        var result = Scratch.RawValues(length);
        var lanes = VarOperand.From(operand);
        for (var i = 0; i < length; i++)
        {
            var lane = result.Slice(i * Width, Width);
            if (!BitUtility.GetBit(bits, i))
            {
                lane.Clear();
                continue;
            }

            try
            {
                Parse(Decode(lanes[i]), lane);
            }
            catch (Exception exception) when (Recover(exception))
            {
                BitUtility.ClearBit(bits, i);
                lane.Clear();
            }
        }

        var nulls = Validity.CountNulls(bits, length);
        if (nulls == 0)
        {
            Scratch.NoValidity();
        }

        return Scratch.Finish(length, nulls);
    }

    private ReadOnlySpan<char> Decode(ReadOnlySpan<byte> utf8)
    {
        var count = Encoding.UTF8.GetCharCount(utf8);
        if (_chars.Length < count)
        {
            _chars = new char[count];
        }

        return _chars.AsSpan(0, Encoding.UTF8.GetChars(utf8, _chars));
    }

    private void Parse(ReadOnlySpan<char> text, Span<byte> lane)
    {
        var trimmed = text.Trim();
        switch (Type.Kind)
        {
            case TypeKind.Bool:
                lane[0] = trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ? (byte)1
                    : trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) ? (byte)0
                    : throw new FormatException($"'{new string(trimmed)}' is not a BOOL literal.");
                return;

            case TypeKind.Fp32:
            case TypeKind.Fp64:
                NumberLanes.WriteDouble(
                    Kind,
                    Type,
                    double.Parse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture),
                    lane);
                return;

            case TypeKind.Decimal:
                // A SQL number literal, as for a double (F353): a sign, digits with a point, an exponent;
                // no group separator and no trailing sign, which NumberStyles.Number would read.
                NumberLanes.WriteDecimal(
                    Kind,
                    Type,
                    decimal.Parse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture),
                    lane);
                return;

            case TypeKind.Date:
                NumberLanes.WriteInteger(
                    Kind, Type, DateOnly.Parse(trimmed, CultureInfo.InvariantCulture).DayNumber - 719_162, lane);
                return;

            case TypeKind.Time:
                NumberLanes.WriteInteger(
                    Kind,
                    Type,
                    TimeOnly.Parse(trimmed, CultureInfo.InvariantCulture).Ticks / TimeSpan.TicksPerMicrosecond,
                    lane);
                return;

            case TypeKind.Timestamp:
            case TypeKind.TimestampTz:
            {
                var parsed = Timestamp(trimmed, instant: Type.Kind == TypeKind.TimestampTz);
                var days = CivilTime.FromCivil(parsed.Year, parsed.Month, parsed.Day);
                var secondOfDay = (parsed.Hour * 3600L) + (parsed.Minute * 60L) + parsed.Second;
                var unitsPerSecond = IrTypes.TimestampUnitsPerSecond((uint)Type.Precision);
                var subSecond = parsed.Ticks % TimeSpan.TicksPerSecond * unitsPerSecond / TimeSpan.TicksPerSecond;
                NumberLanes.WriteInteger(
                    Kind,
                    Type,
                    (((days * CivilTime.SecondsPerDay) + secondOfDay) * unitsPerSecond) + subSecond,
                    lane);
                return;
            }

            default:
                NumberLanes.WriteInteger(
                    Kind, Type, long.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture), lane);
                return;
        }
    }

    /// <summary>
    /// The timestamp <paramref name="text"/> writes, read in no machine's time zone (F240), as DuckDB
    /// and PostgreSQL read it. A zone written in the text, an offset or a <c>Z</c>, names an instant.
    /// A timestamp with a time zone is that instant, so <c>12:00+02:00</c> is 10:00 UTC. A timestamp
    /// without one is the wall clock as written, the zone dropped, so the same text is 12:00. Text
    /// that writes no zone is read as written, which for an instant is UTC.
    /// </summary>
    private static DateTime Timestamp(ReadOnlySpan<char> text, bool instant)
    {
        // Adjusting to UTC applies the offset the text writes, and never the machine's: a parse is
        // UTC exactly when the text writes a zone.
        var utc = DateTime.Parse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault | DateTimeStyles.AdjustToUniversal);
        if (instant || utc.Kind != DateTimeKind.Utc)
        {
            return utc;
        }

        return utc + DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).Offset;
    }
}

/// <summary>
/// A cast that changes nothing but the declared nullability, which lives on the type rather than in
/// the data. Forwarding the operand's array keeps a redundant CAST free.
/// </summary>
internal sealed class IdentityCastExpr : IVectorExpr
{
    private readonly IVectorExpr _operand;

    public IdentityCastExpr(ChalkType type, IVectorExpr operand)
    {
        Type = type;
        _operand = operand;
    }

    public ChalkType Type { get; }

    public Vector Evaluate(EvalContext context) => _operand.Evaluate(context);
}

/// <summary>
/// A cast between bytes and text (D416): the bytes are the text's UTF-8, both ways, so no byte
/// changes. Bytes that are not UTF-8 have no text, and are refused before they enter a STRING column.
/// </summary>
internal sealed class Utf8CastExpr : CastExprBase
{
    public Utf8CastExpr(ChalkType type, IVectorExpr operand, CastFailure onFailure)
        : base(type, operand, onFailure)
    {
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = Operand.Evaluate(context);
        var length = context.Length;
        var decodes = Type.Kind == TypeKind.String;
        Scratch.BeginVarLen(length, nullable: true);
        var lanes = VarOperand.From(operand);
        for (var i = 0; i < length; i++)
        {
            if (!IsValidAt(operand, i))
            {
                Scratch.AppendNull();
                continue;
            }

            var bytes = lanes[i];
            if (!decodes || System.Text.Unicode.Utf8.IsValid(bytes))
            {
                Scratch.AppendValue(bytes);
            }
            else if (OnFailure == CastFailure.Null)
            {
                Scratch.AppendNull();
            }
            else
            {
                throw Chalk.Sources.InvalidUtf8Exception.OfCast(i);
            }
        }

        return Scratch.FinishVarLen();
    }
}

/// <summary>Reading and writing the numeric lanes a cast moves between.</summary>
internal static class NumberLanes
{
    public static long ReadInteger(in Vector vector, int row, ChalkType type) => ColumnKinds.Of(type) switch
    {
        ColumnKind.Boolean => Lanes<byte>.From(vector)[row],
        ColumnKind.Int8 => Lanes<sbyte>.From(vector)[row],
        ColumnKind.Int16 => Lanes<short>.From(vector)[row],
        ColumnKind.Int32 => Lanes<int>.From(vector)[row],
        _ => Lanes<long>.From(vector)[row],
    };

    public static double ReadDouble(in Vector vector, int row, ChalkType type) => ColumnKinds.Of(type) switch
    {
        ColumnKind.Float => Lanes<float>.From(vector)[row],
        ColumnKind.Double => Lanes<double>.From(vector)[row],
        _ => ReadInteger(vector, row, type),
    };

    public static decimal ReadDecimal(in Vector vector, int row, ChalkType type) => ColumnKinds.Of(type) switch
    {
        ColumnKind.Float => (decimal)Lanes<float>.From(vector)[row],
        ColumnKind.Double => (decimal)Lanes<double>.From(vector)[row],
        _ => ReadInteger(vector, row, type),
    };

    public static void WriteInteger(ColumnKind kind, ChalkType type, long value, Span<byte> lane)
    {
        switch (kind)
        {
            case ColumnKind.Boolean:
                lane[0] = (byte)(value != 0 ? 1 : 0);
                return;
            case ColumnKind.Int8:
                lane[0] = (byte)checked((sbyte)value);
                return;
            case ColumnKind.Int16:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, checked((short)value));
                return;
            case ColumnKind.Int32:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, checked((int)value));
                return;
            case ColumnKind.Int64:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, value);
                return;
            case ColumnKind.Float:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, (float)value);
                return;
            case ColumnKind.Double:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, (double)value);
                return;
            default:
                Decimals.Write(lane, value, type.Precision, type.Scale);
                return;
        }
    }

    /// <summary>FP → integer truncates towards zero, and out of range is an overflow (§6).</summary>
    public static void WriteDouble(ColumnKind kind, ChalkType type, double value, Span<byte> lane)
    {
        switch (kind)
        {
            case ColumnKind.Float:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, (float)value);
                return;
            case ColumnKind.Double:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, value);
                return;
            case ColumnKind.Decimal128:
                Decimals.Write(lane, (decimal)value, type.Precision, type.Scale);
                return;
            default:
                // D388: a double's or a float's cast to an integer rounds half to even, as its ROUND
                // does, on its exact value.
                WriteInteger(kind, type, checked((long)Math.Round(value, MidpointRounding.ToEven)), lane);
                return;
        }
    }

    public static void WriteDecimal(ColumnKind kind, ChalkType type, decimal value, Span<byte> lane)
    {
        switch (kind)
        {
            case ColumnKind.Decimal128:
                Decimals.Write(lane, value, type.Precision, type.Scale);
                return;
            case ColumnKind.Float:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, (float)value);
                return;
            case ColumnKind.Double:
                System.Runtime.InteropServices.MemoryMarshal.Write(lane, (double)value);
                return;
            default:
                // D388: a decimal's cast to an integer rounds half away from zero, as its ROUND and a
                // cast to a DECIMAL do.
                WriteInteger(kind, type, checked((long)decimal.Round(value, 0, MidpointRounding.AwayFromZero)), lane);
                return;
        }
    }
}

/// <summary>
/// DATE ↔ TIMESTAMP and the timestamp rescalings. TIMESTAMP ↔ TIMESTAMP_TZ is the identity on the
/// integer — the wall clock is taken as UTC, documented rather than clever (<c>02-ir.md</c> §6).
/// </summary>
internal static class TemporalConversions
{
    public static long Convert(long raw, ChalkType source, ChalkType target)
    {
        if (target.Kind == TypeKind.Time)
        {
            // TIME is microseconds since midnight at every precision (02-ir.md §3): a timestamp's time
            // of day, or a time, cut to the target's digits (F191).
            var micros = source.Kind == TypeKind.Time
                ? raw
                : MicrosOfDay(raw, IrTypes.TimestampUnitsPerSecond((uint)source.Precision));
            return target.Precision >= 6 ? micros : micros - (micros % Cut(target.Precision));
        }

        if (source.Kind == TypeKind.Date && target.Kind != TypeKind.Date)
        {
            return raw * CivilTime.SecondsPerDay * IrTypes.TimestampUnitsPerSecond((uint)target.Precision);
        }

        if (source.Kind != TypeKind.Date && target.Kind == TypeKind.Date)
        {
            var seconds = CivilTime.FloorDiv(raw, IrTypes.TimestampUnitsPerSecond((uint)source.Precision));
            return CivilTime.FloorDiv(seconds, CivilTime.SecondsPerDay);
        }

        if (source.Kind == TypeKind.Date)
        {
            return raw;
        }

        var from = IrTypes.TimestampUnitsPerSecond((uint)source.Precision);
        var to = IrTypes.TimestampUnitsPerSecond((uint)target.Precision);

        // Rescaling truncates, which for a negative instant means towards the past, not towards zero,
        // and so does the cut to the target's digits: TIMESTAMP(0) counts milliseconds, and keeps whole
        // seconds of them.
        var rescaled = from == to ? raw : to > from ? raw * (to / from) : CivilTime.FloorDiv(raw, from / to);
        return target.Precision < source.Precision
            ? IrTypes.TruncateTimestamp(rescaled, (uint)target.Precision)
            : rescaled;
    }

    /// <summary>A timestamp's microseconds since its midnight, before 1970 as after.</summary>
    private static long MicrosOfDay(long raw, long unitsPerSecond)
    {
        var ofDay = CivilTime.FloorMod(raw, CivilTime.SecondsPerDay * unitsPerSecond);
        return unitsPerSecond >= 1_000_000L ? ofDay / (unitsPerSecond / 1_000_000L) : ofDay * (1_000_000L / unitsPerSecond);
    }

    /// <summary>The microseconds below a TIME's last digit at <paramref name="precision"/>.</summary>
    private static long Cut(int precision)
    {
        var cut = 1L;
        for (var digit = Math.Max(0, precision); digit < 6; digit++)
        {
            cut *= 10;
        }

        return cut;
    }
}
