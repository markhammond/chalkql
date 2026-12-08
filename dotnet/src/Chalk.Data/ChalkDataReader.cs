using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.InteropServices;
using Apache.Arrow;
using Chalk.Arrow;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;
using Chalk.Client;
using Chalk.Sources;
using ArrowSchema = Apache.Arrow.Schema;

namespace Chalk.Data;

/// <summary>A ChalkQL result, read a row at a time through ADO.NET.</summary>
/// <remarks>
/// <para>
/// The reader holds one of the execution's Arrow batches at a time, and disposes it once it moves past
/// it. A typed getter reads the batch's column directly, without boxing.
/// </para>
/// <para>
/// A getter reads what a parameter of the column's type would bind from, as binding is exact: an
/// integer column reads as any integer type its value fits, a <c>DECIMAL</c> as a <c>decimal</c> or at
/// the nearest <c>double</c>, a <c>TIMESTAMP</c> as a <see cref="DateTime"/> of kind
/// <see cref="DateTimeKind.Unspecified"/> and a <c>TIMESTAMP WITH TIME ZONE</c> as a UTC instant. A
/// type with fractions never reads as an integer. Anything else is refused with an
/// <see cref="InvalidCastException"/> naming the column, its type and the getter that reads it.
/// </para>
/// </remarks>
public sealed class ChalkDataReader : DbDataReader, IDbColumnSchemaGenerator
{
    private readonly CommandBehavior _behavior;
    private readonly CommandRun _run;
    private readonly QueryExecution? _execution;
    private readonly ArrowSchema _schema;
    private readonly ChalkType[] _types;
    private IAsyncEnumerator<RecordBatch>? _batches;
    private RecordBatch? _batch;
    private int _row = -1;
    private bool _peeked;
    private bool _ended;
    private bool _closed;
    private long _rowsRead;

    internal ChalkDataReader(
        ChalkCommand command, PreparedQuery statement, QueryExecution? execution, CommandBehavior behavior, CommandRun run)
    {
        _behavior = behavior;
        _run = run;
        _execution = execution;
        _schema = execution?.Schema ?? statement.OutputSchema;
        _types = [.. _schema.FieldsList.Select(f => ArrowTypeMapping.FromArrow(f.DataType, f.IsNullable))];
        _batches = execution?.Batches.GetAsyncEnumerator(run.Token);
        _ended = execution is null;
        run.Connection.Opened(this);
    }

    /// <summary>A reader of the statement's shape and no rows, for <see cref="CommandBehavior.SchemaOnly"/>.</summary>
    internal static ChalkDataReader SchemaOnly(
        ChalkCommand command, PreparedQuery statement, CommandBehavior behavior, CommandRun run) =>
        new(command, statement, execution: null, behavior, run);

    public override int Depth => 0;

    public override int FieldCount => _types.Length;

    public override bool HasRows
    {
        get
        {
            ThrowIfClosed();
            if (_batch is not null)
            {
                return true;
            }

            if (_ended)
            {
                return false;
            }

            _peeked = Blocking.Run(() => NextBatchAsync(CancellationToken.None));
            return _peeked;
        }
    }

    public override bool IsClosed => _closed;

    /// <summary>-1: a query changes no rows.</summary>
    public override int RecordsAffected => -1;

    /// <summary>The execution's statistics: rows scanned, batches, time. Null for a reader of the shape alone.</summary>
    public ExecutionStats? Stats => _execution?.Stats;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read() => Blocking.Run(() => new ValueTask<bool>(ReadAsync(CancellationToken.None)));

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (_ended)
        {
            return false;
        }

        if (_behavior.HasFlag(CommandBehavior.SingleRow) && _rowsRead >= 1)
        {
            End();
            return false;
        }

        if (_peeked)
        {
            _peeked = false;
            _row = 0;
            _rowsRead++;
            return true;
        }

        if (_batch is not null && _row + 1 < _batch.Length)
        {
            _row++;
            _rowsRead++;
            return true;
        }

        if (!await NextBatchAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _row = 0;
        _rowsRead++;
        return true;
    }

    /// <summary>False: a statement has one result.</summary>
    public override bool NextResult()
    {
        ThrowIfClosed();
        return false;
    }

    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(NextResult());

    public override void Close() => Blocking.Run(CloseCoreAsync);

    public override Task CloseAsync() => CloseCoreAsync().AsTask();

    public override ValueTask DisposeAsync() => CloseCoreAsync();

    public override string GetName(int ordinal) => Field(ordinal).Name;

    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        for (var i = 0; i < _types.Length; i++)
        {
            if (string.Equals(_schema.FieldsList[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        for (var i = 0; i < _types.Length; i++)
        {
            if (string.Equals(_schema.FieldsList[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new IndexOutOfRangeException($"The result has no column named '{name}'.");
    }

    public override Type GetFieldType(int ordinal) => SchemaTableExtensions.ClrType(Type(ordinal));

    public override string GetDataTypeName(int ordinal) => SqlTypeNames.Of(Type(ordinal));

    /// <summary>The column's ChalkQL type, with its nullability.</summary>
    public ChalkType GetChalkType(int ordinal) => Type(ordinal);

    public override bool IsDBNull(int ordinal) => Column(ordinal).IsNull(_row);

    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
        Task.FromResult(IsDBNull(ordinal));

    /// <summary>The value as ChalkQL reads it, or <see cref="DBNull.Value"/> for NULL.</summary>
    public override object GetValue(int ordinal)
    {
        var array = Column(ordinal);
        if (array.IsNull(_row))
        {
            return DBNull.Value;
        }

        return Value(array, _row, Type(ordinal)) ?? DBNull.Value;
    }

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = Math.Min(values.Length, _types.Length);
        for (var i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public override bool GetBoolean(int ordinal) => NotNull(ordinal) switch
    {
        BooleanArray a => a.GetValue(_row)!.Value,
        _ => throw Refused(ordinal, nameof(GetBoolean)),
    };

    public override byte GetByte(int ordinal)
    {
        var value = Integer(ordinal, nameof(GetByte));
        return value is >= byte.MinValue and <= byte.MaxValue ? (byte)value : throw DoesNotFit(ordinal, "Byte");
    }

    public override short GetInt16(int ordinal)
    {
        var value = Integer(ordinal, nameof(GetInt16));
        return value is >= short.MinValue and <= short.MaxValue ? (short)value : throw DoesNotFit(ordinal, "Int16");
    }

    public override int GetInt32(int ordinal)
    {
        var value = Integer(ordinal, nameof(GetInt32));
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : throw DoesNotFit(ordinal, "Int32");
    }

    public override long GetInt64(int ordinal) => Integer(ordinal, nameof(GetInt64));

    public override float GetFloat(int ordinal)
    {
        var array = NotNull(ordinal);
        switch (array)
        {
            case FloatArray a:
                return a.GetValue(_row)!.Value;
            case DoubleArray a:
                var d = a.GetValue(_row)!.Value;
                return (float)d == d || double.IsNaN(d) ? (float)d : throw DoesNotFit(ordinal, "Single");
            default:
                if (IsInteger(array))
                {
                    var v = Integer(ordinal, nameof(GetFloat));
                    var f = (float)v;
                    return f is >= -9.2233720368547758E18f and < 9.2233720368547758E18f && (long)f == v
                        ? f
                        : throw DoesNotFit(ordinal, "Single");
                }

                throw Refused(ordinal, nameof(GetFloat));
        }
    }

    public override double GetDouble(int ordinal)
    {
        var array = NotNull(ordinal);
        return array switch
        {
            DoubleArray a => a.GetValue(_row)!.Value,
            FloatArray a => a.GetValue(_row)!.Value,
            Decimal128Array a => (double)a.GetValue(_row)!.Value,
            _ when IsInteger(array) => Integer(ordinal, nameof(GetDouble)),
            _ => throw Refused(ordinal, nameof(GetDouble)),
        };
    }

    public override decimal GetDecimal(int ordinal)
    {
        var array = NotNull(ordinal);
        return array switch
        {
            Decimal128Array a => a.GetValue(_row)!.Value,
            DoubleArray a => RoundTrip(ordinal, a.GetValue(_row)!.Value),
            FloatArray a => RoundTrip(ordinal, a.GetValue(_row)!.Value),
            _ when IsInteger(array) => Integer(ordinal, nameof(GetDecimal)),
            _ => throw Refused(ordinal, nameof(GetDecimal)),
        };
    }

    public override string GetString(int ordinal) => Type(ordinal).Kind == TypeKind.String
        ? (string)RecordBatchExtensions.ValueAt(NotNull(ordinal), _row)!
        : throw Refused(ordinal, nameof(GetString));

    public override char GetChar(int ordinal)
    {
        var text = GetString(ordinal);
        return text.Length == 1
            ? text[0]
            : throw new InvalidCastException(
                $"Column '{GetName(ordinal)}' holds {text.Length} characters in this row, and GetChar reads one.");
    }

    public override Guid GetGuid(int ordinal) => Type(ordinal).Kind == TypeKind.Uuid
        ? (Guid)RecordBatchExtensions.ValueAt(NotNull(ordinal), _row)!
        : throw Refused(ordinal, nameof(GetGuid));

    /// <summary>
    /// A <c>TIMESTAMP</c> as a <see cref="DateTimeKind.Unspecified"/> wall clock, a <c>TIMESTAMP WITH
    /// TIME ZONE</c> as a <see cref="DateTimeKind.Utc"/> instant, and a <c>DATE</c> at midnight.
    /// </summary>
    public override DateTime GetDateTime(int ordinal)
    {
        var array = NotNull(ordinal);
        return Type(ordinal).Kind switch
        {
            TypeKind.Timestamp => (DateTime)RecordBatchExtensions.ValueAt(array, _row)!,
            TypeKind.TimestampTz => ((DateTimeOffset)RecordBatchExtensions.ValueAt(array, _row)!).UtcDateTime,
            TypeKind.Date => ((Date32Array)array).GetDateOnly(_row)!.Value.ToDateTime(TimeOnly.MinValue),
            _ => throw Refused(ordinal, nameof(GetDateTime)),
        };
    }

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        if (NotNull(ordinal) is not BinaryArray binary || Type(ordinal).Kind != TypeKind.Binary)
        {
            throw Refused(ordinal, nameof(GetBytes));
        }

        var bytes = binary.GetBytes(_row);
        return Copy(bytes, dataOffset, buffer, bufferOffset, length);
    }

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        Copy(GetString(ordinal).AsSpan(), dataOffset, buffer, bufferOffset, length);

    /// <summary>The column's UTF-8 bytes in this row, read from the batch without a string.</summary>
    /// <remarks>The span is valid until the reader moves to another row.</remarks>
    public ReadOnlySpan<byte> GetUtf8(int ordinal) => Type(ordinal).Kind == TypeKind.String
        ? NotNull(ordinal).GetUtf8(_row)
        : throw Refused(ordinal, nameof(GetUtf8));

    public override T GetFieldValue<T>(int ordinal)
    {
        if (typeof(T) == typeof(object))
        {
            return (T)GetValue(ordinal);
        }

        if (Nullable.GetUnderlyingType(typeof(T)) is { } underlying)
        {
            return IsDBNull(ordinal) ? default! : (T)Read(ordinal, underlying);
        }

        return (T)Read(ordinal, typeof(T));
    }

    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
        Task.FromResult(GetFieldValue<T>(ordinal));

    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    public override DataTable GetSchemaTable()
    {
        var table = new DataTable("SchemaTable") { Locale = CultureInfo.InvariantCulture };
        table.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
        table.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
        table.Columns.Add(SchemaTableColumn.ColumnSize, typeof(int));
        table.Columns.Add(SchemaTableColumn.NumericPrecision, typeof(short));
        table.Columns.Add(SchemaTableColumn.NumericScale, typeof(short));
        table.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
        table.Columns.Add(SchemaTableColumn.ProviderType, typeof(int));
        table.Columns.Add(SchemaTableColumn.IsLong, typeof(bool));
        table.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));
        table.Columns.Add(SchemaTableColumn.IsUnique, typeof(bool));
        table.Columns.Add(SchemaTableColumn.IsKey, typeof(bool));
        table.Columns.Add(SchemaTableColumn.IsAliased, typeof(bool));
        table.Columns.Add(SchemaTableColumn.IsExpression, typeof(bool));
        table.Columns.Add(SchemaTableColumn.BaseSchemaName, typeof(string));
        table.Columns.Add(SchemaTableColumn.BaseTableName, typeof(string));
        table.Columns.Add(SchemaTableColumn.BaseColumnName, typeof(string));
        table.Columns.Add(SchemaTableOptionalColumn.IsReadOnly, typeof(bool));
        table.Columns.Add(SchemaTableOptionalColumn.IsRowVersion, typeof(bool));
        table.Columns.Add(SchemaTableOptionalColumn.IsAutoIncrement, typeof(bool));
        table.Columns.Add(SchemaTableOptionalColumn.IsHidden, typeof(bool));
        table.Columns.Add("DataTypeName", typeof(string));
        table.Columns.Add(ChalkDbColumn.DisclosureProperty, typeof(string));
        table.Columns.Add(ChalkDbColumn.FieldsProperty, typeof(object));

        foreach (var column in Columns())
        {
            var row = table.NewRow();
            row[SchemaTableColumn.ColumnName] = column.ColumnName;
            row[SchemaTableColumn.ColumnOrdinal] = column.ColumnOrdinal!.Value;
            row[SchemaTableColumn.ColumnSize] = column.ColumnSize ?? -1;
            row[SchemaTableColumn.NumericPrecision] = column.NumericPrecision is { } p ? (short)p : DBNull.Value;
            row[SchemaTableColumn.NumericScale] = column.NumericScale is { } s ? (short)s : DBNull.Value;
            row[SchemaTableColumn.DataType] = column.DataType;
            row[SchemaTableColumn.ProviderType] = (int)column.ChalkType.Kind;
            row[SchemaTableColumn.IsLong] = false;
            row[SchemaTableColumn.AllowDBNull] = column.AllowDBNull!.Value;
            row[SchemaTableColumn.IsUnique] = false;
            row[SchemaTableColumn.IsKey] = false;
            row[SchemaTableColumn.IsAliased] = false;
            row[SchemaTableColumn.IsExpression] = false;
            row[SchemaTableColumn.BaseSchemaName] = DBNull.Value;
            row[SchemaTableColumn.BaseTableName] = DBNull.Value;
            row[SchemaTableColumn.BaseColumnName] = DBNull.Value;
            row[SchemaTableOptionalColumn.IsReadOnly] = true;
            row[SchemaTableOptionalColumn.IsRowVersion] = false;
            row[SchemaTableOptionalColumn.IsAutoIncrement] = false;
            row[SchemaTableOptionalColumn.IsHidden] = false;
            row["DataTypeName"] = column.DataTypeName;
            row[ChalkDbColumn.DisclosureProperty] = column.Disclosure is { } d ? d : DBNull.Value;
            row[ChalkDbColumn.FieldsProperty] = column.Fields.Count > 0 ? column.Fields : DBNull.Value;
            table.Rows.Add(row);
        }

        return table;
    }

    public ReadOnlyCollection<DbColumn> GetColumnSchema() => new([.. Columns()]);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }

        base.Dispose(disposing);
    }

    private IEnumerable<ChalkDbColumn> Columns()
    {
        for (var i = 0; i < _types.Length; i++)
        {
            yield return new ChalkDbColumn(_schema.FieldsList[i], i, _types[i]);
        }
    }

    private async ValueTask CloseCoreAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _batch?.Dispose();
        _batch = null;
        try
        {
            if (_batches is not null)
            {
                await _batches.DisposeAsync().ConfigureAwait(false);
            }

            if (_execution is not null)
            {
                await _execution.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _batches = null;
            _run.Dispose();
            _run.Connection.Closed(this);
            if (_behavior.HasFlag(CommandBehavior.CloseConnection))
            {
                _run.Connection.Close();
            }
        }
    }

    /// <summary>The next batch with rows, or false at the end. The batch it leaves is disposed.</summary>
    private async ValueTask<bool> NextBatchAsync(CancellationToken ct)
    {
        _batch?.Dispose();
        _batch = null;
        _row = -1;
        if (_batches is null)
        {
            End();
            return false;
        }

        using var cancel = ct.CanBeCanceled ? ct.Register(static run => ((CommandRun)run!).Cancel(), _run) : default;
        try
        {
            while (await _batches.MoveNextAsync().ConfigureAwait(false))
            {
                var batch = _batches.Current;
                if (batch.Length > 0)
                {
                    _batch = batch;
                    return true;
                }

                batch.Dispose();
            }
        }
        catch (OperationCanceledException e) when (_run.TimedOut)
        {
            throw _run.Timeout(e);
        }

        End();
        return false;
    }

    private void End()
    {
        _ended = true;
        _peeked = false;
        _batch?.Dispose();
        _batch = null;
        _row = -1;
    }

    private void ThrowIfClosed()
    {
        if (_closed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }
    }

    private Field Field(int ordinal)
    {
        if ((uint)ordinal >= (uint)_types.Length)
        {
            throw new IndexOutOfRangeException(
                $"The result has {_types.Length} columns, and there is no column {ordinal}.");
        }

        return _schema.FieldsList[ordinal];
    }

    private ChalkType Type(int ordinal)
    {
        Field(ordinal);
        return _types[ordinal];
    }

    private IArrowArray Column(int ordinal)
    {
        ThrowIfClosed();
        Field(ordinal);
        if (_batch is null || _row < 0 || _peeked)
        {
            throw new InvalidOperationException("No row is current. Call Read first, and read while it returns true.");
        }

        return _batch.Column(ordinal);
    }

    private IArrowArray NotNull(int ordinal)
    {
        var array = Column(ordinal);
        return array.IsNull(_row)
            ? throw new InvalidCastException(
                $"Column '{GetName(ordinal)}' is NULL in this row. Check IsDBNull first, or read it with GetValue.")
            : array;
    }

    private long Integer(int ordinal, string getter)
    {
        var array = NotNull(ordinal);
        return array switch
        {
            Int8Array a => a.GetValue(_row)!.Value,
            Int16Array a => a.GetValue(_row)!.Value,
            Int32Array a => a.GetValue(_row)!.Value,
            Int64Array a => a.GetValue(_row)!.Value,
            YearMonthIntervalArray a => Months(a, _row),
            _ => throw Refused(ordinal, getter),
        };
    }

    private static bool IsInteger(IArrowArray array) => array is Int8Array or Int16Array or Int32Array or Int64Array;

    private object Read(int ordinal, Type type)
    {
        if (type == typeof(bool)) return GetBoolean(ordinal);
        if (type == typeof(byte)) return GetByte(ordinal);
        if (type == typeof(short)) return GetInt16(ordinal);
        if (type == typeof(int)) return GetInt32(ordinal);
        if (type == typeof(long)) return GetInt64(ordinal);
        if (type == typeof(float)) return GetFloat(ordinal);
        if (type == typeof(double)) return GetDouble(ordinal);
        if (type == typeof(decimal)) return GetDecimal(ordinal);
        if (type == typeof(string)) return GetString(ordinal);
        if (type == typeof(char)) return GetChar(ordinal);
        if (type == typeof(Guid)) return GetGuid(ordinal);
        if (type == typeof(DateTime)) return GetDateTime(ordinal);

        if (type == typeof(sbyte))
        {
            var number = Integer(ordinal, "GetFieldValue<sbyte>");
            return number is >= sbyte.MinValue and <= sbyte.MaxValue ? (sbyte)number : throw DoesNotFit(ordinal, "SByte");
        }

        var kind = Type(ordinal).Kind;
        var array = NotNull(ordinal);
        if (type == typeof(DateOnly) && kind == TypeKind.Date)
        {
            return ((Date32Array)array).GetDateOnly(_row)!.Value;
        }

        if (type == typeof(TimeOnly) && kind == TypeKind.Time)
        {
            return RecordBatchExtensions.ValueAt(array, _row)!;
        }

        if (type == typeof(TimeSpan))
        {
            if (kind == TypeKind.IntervalDay && array is DurationArray duration)
            {
                return duration.GetTimeSpan(_row)!.Value;
            }

            if (kind == TypeKind.Time)
            {
                return ((TimeOnly)RecordBatchExtensions.ValueAt(array, _row)!).ToTimeSpan();
            }
        }

        if (type == typeof(DateTimeOffset) && kind == TypeKind.TimestampTz)
        {
            return RecordBatchExtensions.ValueAt(array, _row)!;
        }

        if (type == typeof(byte[]) && kind == TypeKind.Binary && array is BinaryArray binary)
        {
            return binary.GetBytes(_row).ToArray();
        }

        if (Value(array, _row, Type(ordinal)) is { } value && type.IsInstanceOfType(value))
        {
            return value;
        }

        throw Refused(ordinal, $"GetFieldValue<{type.Name}>");
    }

    /// <summary>A value as <see cref="GetValue"/> gives it; the caller has seen it is not NULL.</summary>
    private static object? Value(IArrowArray array, int row, ChalkType type) => type.Kind switch
    {
        TypeKind.IntervalYear when array is YearMonthIntervalArray months => Months(months, row),
        TypeKind.IntervalDay when array is DurationArray duration => duration.GetTimeSpan(row),
        TypeKind.List when array is ListArray list => Elements(list, row, type.Element!.Value),
        _ => RecordBatchExtensions.ValueAt(array, row),
    };

    private static object?[] Elements(ListArray list, int row, ChalkType element)
    {
        var values = list.GetSlicedValues(row);
        var elements = new object?[values.Length];
        for (var i = 0; i < elements.Length; i++)
        {
            elements[i] = values.IsNull(i) ? null : Value(values, i, element);
        }

        return elements;
    }

    /// <summary>A year-month interval's count of months: an Arrow <c>INTERVAL(YEAR_MONTH)</c> is one Int32.</summary>
    private static int Months(YearMonthIntervalArray array, int row) =>
        MemoryMarshal.Cast<byte, int>(array.Data.Buffers[1].Span)[array.Offset + row];

    private decimal RoundTrip(int ordinal, double value) =>
        double.IsFinite(value)
            ? decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
            : throw DoesNotFit(ordinal, "Decimal");

    private InvalidCastException Refused(int ordinal, string getter) =>
        new($"Column '{GetName(ordinal)}' is {SqlTypeNames.Of(Type(ordinal))}, which {getter} does not read. "
            + $"Read it with {SqlTypeNames.Getter(Type(ordinal))}.");

    private InvalidCastException DoesNotFit(int ordinal, string type) =>
        new($"Column '{GetName(ordinal)}' holds a value in this row that a {type} cannot hold exactly.");

    private static long Copy<T>(ReadOnlySpan<T> source, long dataOffset, T[]? buffer, int bufferOffset, int length)
    {
        if (buffer is null)
        {
            return source.Length;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset);
        if (dataOffset >= source.Length)
        {
            return 0;
        }

        var count = (int)Math.Min(length, source.Length - dataOffset);
        source.Slice((int)dataOffset, count).CopyTo(buffer.AsSpan(bufferOffset, count));
        return count;
    }
}
