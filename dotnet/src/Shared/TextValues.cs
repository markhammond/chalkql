using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Arrays;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Shared;

/// <summary>
/// The text a value is sent as when the client's protocol, or its driver, has no reader for its type.
/// </summary>
/// <remarks>
/// One source file, compiled into each endpoint that sends such values, so that every endpoint writes the
/// same text: neither endpoint's package depends on the other.
/// <list type="bullet">
/// <item>A UUID in its canonical form, lower case: <c>0123abcd-0000-0000-0000-0000000000ff</c>.</item>
/// <item>
/// An interval as SQL writes the value of its literal, signed: <c>+1 01:01:01.500000</c> for a day-to-second
/// interval, to the microsecond ChalkQL keeps, and <c>+1-02</c> for fourteen months.
/// </item>
/// <item>
/// A list or a composite as JSON: an array, or an object keyed by field name. Inside it a number is a
/// number (a decimal exactly, as written), a date, time or timestamp an ISO 8601 string, a binary value
/// base64, and a UUID or an interval the text above.
/// </item>
/// </list>
/// </remarks>
internal static class TextValues
{
    private static readonly JsonWriterOptions JsonOptions = new() { Indented = false, SkipValidation = false };

    public static string Of(IArrowArray array, int row, ChalkType type) => type.Kind switch
    {
        TypeKind.Uuid => Uuid(array, row),
        TypeKind.IntervalDay => DaySecond(array, row),
        TypeKind.IntervalYear => YearMonth(array, row),
        _ => Json(array, row, type),
    };

    private static string Json(IArrowArray array, int row, ChalkType type)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, JsonOptions))
        {
            WriteJson(writer, array, row, type);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteJson(Utf8JsonWriter writer, IArrowArray array, int row, ChalkType type)
    {
        if (array.IsNull(row))
        {
            writer.WriteNullValue();
            return;
        }

        switch (array)
        {
            case ListArray list:
                var element = type.Element!.Value;
                var values = list.Values;
                var start = list.ValueOffsets[row];
                var end = list.ValueOffsets[row + 1];
                writer.WriteStartArray();
                for (var i = start; i < end; i++)
                {
                    WriteJson(writer, values, i, element);
                }

                writer.WriteEndArray();
                return;

            case StructArray composite:
                writer.WriteStartObject();
                for (var f = 0; f < type.Fields.Count; f++)
                {
                    writer.WritePropertyName(type.Fields[f].Name);
                    // A struct's children are not sliced: the parent's offset applies to them.
                    WriteJson(writer, composite.Fields[f], row + composite.Offset - composite.Fields[f].Offset, type.Fields[f].Type);
                }

                writer.WriteEndObject();
                return;
        }

        switch (type.Kind)
        {
            case TypeKind.Bool:
                writer.WriteBooleanValue(((BooleanArray)array).GetValue(row)!.Value);
                return;
            case TypeKind.I8:
                writer.WriteNumberValue(((Int8Array)array).GetValue(row)!.Value);
                return;
            case TypeKind.I16:
                writer.WriteNumberValue(((Int16Array)array).GetValue(row)!.Value);
                return;
            case TypeKind.I32:
                writer.WriteNumberValue(((Int32Array)array).GetValue(row)!.Value);
                return;
            case TypeKind.I64:
                writer.WriteNumberValue(((Int64Array)array).GetValue(row)!.Value);
                return;
            case TypeKind.Fp32:
                WriteFloating(writer, ((FloatArray)array).GetValue(row)!.Value);
                return;
            case TypeKind.Fp64:
                WriteFloating(writer, ((DoubleArray)array).GetValue(row)!.Value);
                return;
            case TypeKind.Decimal:
                // The exact digits, as a JSON number: a double would round a wide decimal.
                writer.WriteRawValue(((Decimal128Array)array).GetString(row)!, skipInputValidation: true);
                return;
            case TypeKind.String:
                writer.WriteStringValue(array is StringViewArray view ? view.GetString(row) : ((StringArray)array).GetString(row));
                return;
            case TypeKind.Binary:
                writer.WriteBase64StringValue(((BinaryArray)array).GetBytes(row));
                return;
            case TypeKind.Date:
                writer.WriteStringValue(((Date32Array)array).GetDateOnly(row)!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return;
            case TypeKind.Time:
                writer.WriteStringValue(((Time64Array)array).GetTime(row)!.Value.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                return;
            case TypeKind.Timestamp:
                writer.WriteStringValue(((TimestampArray)array).GetTimestamp(row)!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                return;
            case TypeKind.TimestampTz:
                writer.WriteStringValue(((TimestampArray)array).GetTimestamp(row)!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));
                return;
            case TypeKind.Uuid:
                writer.WriteStringValue(Uuid(array, row));
                return;
            case TypeKind.IntervalDay:
                writer.WriteStringValue(DaySecond(array, row));
                return;
            case TypeKind.IntervalYear:
                writer.WriteStringValue(YearMonth(array, row));
                return;
            default:
                throw new NotSupportedException($"A {type.Kind} value has no text form for this endpoint to send.");
        }
    }

    private static void WriteFloating(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            // JSON has no number for these; the text SQL reads them back from.
            writer.WriteStringValue(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
        }
    }

    private static string Uuid(IArrowArray array, int row) =>
        new Guid(((FixedSizeBinaryArray)array).GetBytes(row), bigEndian: true).ToString("D", CultureInfo.InvariantCulture);

    /// <summary>A day-to-second interval held as Arrow microseconds: <c>+D HH:MM:SS.ffffff</c>.</summary>
    private static string DaySecond(IArrowArray array, int row)
    {
        var micros = ((DurationArray)array).GetValue(row)!.Value;
        var sign = micros < 0 ? '-' : '+';
        var magnitude = micros == long.MinValue ? (ulong)long.MaxValue + 1 : (ulong)Math.Abs(micros);
        var days = magnitude / 86_400_000_000UL;
        var rest = magnitude % 86_400_000_000UL;
        var hours = rest / 3_600_000_000UL;
        rest %= 3_600_000_000UL;
        var minutes = rest / 60_000_000UL;
        rest %= 60_000_000UL;
        var seconds = rest / 1_000_000UL;
        var fraction = rest % 1_000_000UL;
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{days} {hours:00}:{minutes:00}:{seconds:00}.{fraction:000000}");
    }

    /// <summary>A year-to-month interval held as a count of months: <c>+Y-MM</c>.</summary>
    private static string YearMonth(IArrowArray array, int row)
    {
        var months = (long)((YearMonthIntervalArray)array).GetValue(row)!.Value.Months;
        var sign = months < 0 ? '-' : '+';
        var magnitude = Math.Abs(months);
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{magnitude / 12}-{magnitude % 12:00}");
    }
}
