using Apache.Arrow;
using Apache.Arrow.Arrays;
using Grpc.Core;

namespace Chalk.FlightSql;

/// <summary>
/// One row of parameter values, as a client binds them to a prepared statement with <c>DoPut</c>, read as
/// the values the ADO.NET provider binds: ChalkQL's one set of binding rules then decides what each binds
/// to, exactly as it does for a host's own command.
/// </summary>
internal static class ParameterValues
{
    /// <summary>Row 0 of <paramref name="batch"/>, one value per column.</summary>
    public static object?[] Of(RecordBatch batch)
    {
        var values = new object?[batch.ColumnCount];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = ValueOf(batch.Column(i), 0, batch.Schema.GetFieldByIndex(i).Name);
        }

        return values;
    }

    private static object? ValueOf(IArrowArray array, int row, string name)
    {
        if (array.IsNull(row))
        {
            return null;
        }

        return array switch
        {
            BooleanArray a => a.GetValue(row),
            Int8Array a => a.GetValue(row),
            Int16Array a => a.GetValue(row),
            Int32Array a => a.GetValue(row),
            Int64Array a => a.GetValue(row),
            UInt8Array a => (short)a.GetValue(row)!.Value,
            UInt16Array a => (int)a.GetValue(row)!.Value,
            UInt32Array a => (long)a.GetValue(row)!.Value,
            FloatArray a => a.GetValue(row),
            DoubleArray a => a.GetValue(row),
            StringArray a => a.GetString(row),
            StringViewArray a => a.GetString(row),
            BinaryArray a => a.GetBytes(row).ToArray(),
            Date32Array a => a.GetDateOnly(row),
            Date64Array a => a.GetDateOnly(row),
            Time32Array a => a.GetTime(row),
            Time64Array a => a.GetTime(row),
            TimestampArray a => Timestamp(a, row),
            Decimal128Array a => a.GetValue(row),
            FixedSizeBinaryArray a when a.GetBytes(row).Length == 16 => new Guid(a.GetBytes(row), bigEndian: true),
            DurationArray a => a.GetTimeSpan(row),
            ListArray a => List(a, row, name),
            _ => throw Errors.Refuse(
                StatusCode.InvalidArgument,
                $"Parameter '{name}' is bound as {array.Data.DataType.Name}, which no ChalkQL parameter takes. "
                + "Bind it as a boolean, an integer, a floating-point or decimal number, a string, binary, a "
                + "date, a time, a timestamp, a UUID (16-byte fixed-size binary), a duration or a list of these."),
        };
    }

    /// <summary>A timestamp with no zone is a local reading; one with a zone an instant.</summary>
    private static object? Timestamp(TimestampArray array, int row)
    {
        var instant = array.GetTimestamp(row)!.Value;
        return string.IsNullOrEmpty(((Apache.Arrow.Types.TimestampType)array.Data.DataType).Timezone)
            ? DateTime.SpecifyKind(instant.UtcDateTime, DateTimeKind.Unspecified)
            : instant.ToUniversalTime();
    }

    private static object?[] List(ListArray array, int row, string name)
    {
        var start = array.ValueOffsets[row];
        var end = array.ValueOffsets[row + 1];
        var values = new object?[end - start];
        for (var i = start; i < end; i++)
        {
            values[i - start] = ValueOf(array.Values, i, name);
        }

        return values;
    }
}
