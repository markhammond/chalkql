using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json;
using System.Reflection;
using System.Diagnostics.CodeAnalysis;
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
    private Reading _reading;

    private const string JsonByReflection =
        "JSON read by reflection may need types that trimming removes, or code made at run time. Pass a "
        + "JsonTypeInfo<T> from a JsonSerializerContext instead.";

    /// <summary>What a reader reads, once it has begun: rows or batches, not both (D380).</summary>
    private enum Reading
    {
        NotYet,
        Rows,
        Batches,
    }

    /// <summary>The statement with its values replaced by pseudonyms, when it was prepared with that asked for.</summary>
    internal string? RedactedSql { get; }

    internal ChalkDataReader(
        ChalkCommand command, PreparedQuery statement, QueryExecution? execution, CommandBehavior behavior, CommandRun run)
    {
        RedactedSql = statement.RedactedSql;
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

    /// <remarks>
    /// Waits only for a row the reader does not yet hold (F329). A row already in its batch is
    /// answered here: waiting on the asynchronous call for it starts that call on the thread pool
    /// under a synchronization context, as a UI host or a test runner has one, and a row at a time
    /// that was a thread-pool round trip per row — 177,870 of them for one statement's 44 batches.
    /// </remarks>
    public override bool Read() =>
        RowAlreadyHeld() ?? Blocking.Run(() => new ValueTask<bool>(ReadFromNextBatchAsync(CancellationToken.None)));

    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        bool? held;
        try
        {
            held = RowAlreadyHeld();
        }
        catch (Exception failure)
        {
            // As an asynchronous method reports it: in the task, not thrown by the call.
            return Task.FromException<bool>(failure);
        }

        return held switch
        {
            true => RowRead,
            false => NoMoreRows,
            null => ReadFromNextBatchAsync(cancellationToken),
        };
    }

    private static readonly Task<bool> RowRead = Task.FromResult(true);

    private static readonly Task<bool> NoMoreRows = Task.FromResult(false);

    /// <summary>
    /// The next row where the reader can answer without waiting: true for a row it already holds,
    /// false for an end it already knows of, and null when the next row is in a batch the execution
    /// has still to produce.
    /// </summary>
    private bool? RowAlreadyHeld()
    {
        ThrowIfClosed();
        Begin(Reading.Rows);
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

        return null;
    }

    /// <summary>The first row of the next batch, waiting for the execution to produce it.</summary>
    private async Task<bool> ReadFromNextBatchAsync(CancellationToken cancellationToken)
    {
        if (!await NextBatchAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _row = 0;
        _rowsRead++;
        return true;
    }

    /// <summary>
    /// The next of the result's Arrow batches, or null at the end: the batches the execution yields,
    /// neither copied nor boxed, the caller's to keep and to dispose (D380).
    /// </summary>
    /// <remarks>
    /// A reader reads rows or batches: once <see cref="Read"/> has been called this is refused, and
    /// <see cref="Read"/> is refused once this has. The command's timeout, <c>Cancel</c> and the
    /// connection's context hold as they do for rows. <see cref="CommandBehavior.SingleRow"/> asks for
    /// one row, so a reader opened with it reads rows.
    /// </remarks>
    public RecordBatch? ReadBatch() => Blocking.Run(() => ReadBatchAsync(CancellationToken.None));

    /// <inheritdoc cref="ReadBatch"/>
    public async ValueTask<RecordBatch?> ReadBatchAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        if (_behavior.HasFlag(CommandBehavior.SingleRow))
        {
            throw new InvalidOperationException(
                "This reader was opened with CommandBehavior.SingleRow, which asks for one row. Read it with "
                + "Read, or open the reader without SingleRow to read batches.");
        }

        Begin(Reading.Batches);
        if (_peeked)
        {
            var peeked = _batch!;
            _batch = null;
            _peeked = false;
            return peeked;
        }

        if (_ended || _batches is null)
        {
            return null;
        }

        using var cancel = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static run => ((CommandRun)run!).Cancel(), _run)
            : default;
        try
        {
            while (await _batches.MoveNextAsync().ConfigureAwait(false))
            {
                var batch = _batches.Current;
                if (batch.Length > 0)
                {
                    return batch;
                }

                batch.Dispose();
            }
        }
        catch (OperationCanceledException e) when (_run.TimedOut)
        {
            throw _run.Timeout(e);
        }

        End();
        return null;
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

        return Value(array, _row) ?? DBNull.Value;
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

    public override bool GetBoolean(int ordinal) => Cells.ReadBoolean(Cell(ordinal), nameof(GetBoolean));

    public override byte GetByte(int ordinal) => Cells.ReadByte(Cell(ordinal), nameof(GetByte));

    public override short GetInt16(int ordinal) => Cells.ReadInt16(Cell(ordinal), nameof(GetInt16));

    public override int GetInt32(int ordinal) => Cells.ReadInt32(Cell(ordinal), nameof(GetInt32));

    public override long GetInt64(int ordinal) => Cells.ReadInteger(Cell(ordinal), nameof(GetInt64));

    public override float GetFloat(int ordinal) => Cells.ReadSingle(Cell(ordinal), nameof(GetFloat));

    public override double GetDouble(int ordinal) => Cells.ReadDouble(Cell(ordinal), nameof(GetDouble));

    public override decimal GetDecimal(int ordinal) => Cells.ReadDecimal(Cell(ordinal), nameof(GetDecimal));

    public override string GetString(int ordinal) => Cells.ReadString(Cell(ordinal), nameof(GetString));

    public override char GetChar(int ordinal) => Cells.ReadChar(Cell(ordinal), nameof(GetChar));

    public override Guid GetGuid(int ordinal) => Cells.ReadGuid(Cell(ordinal), nameof(GetGuid));

    /// <summary>
    /// A <c>TIMESTAMP</c> as a <see cref="DateTimeKind.Unspecified"/> wall clock, a <c>TIMESTAMP WITH
    /// TIME ZONE</c> as a <see cref="DateTimeKind.Utc"/> instant, and a <c>DATE</c> at midnight.
    /// </summary>
    public override DateTime GetDateTime(int ordinal) => Cells.ReadDateTime(Cell(ordinal), nameof(GetDateTime));

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        var cell = Cell(ordinal);
        if (cell.Array is not BinaryArray binary || cell.Type.Kind != TypeKind.Binary)
        {
            throw Cells.Refused(cell, nameof(GetBytes));
        }

        return Copy(binary.GetBytes(_row), dataOffset, buffer, bufferOffset, length);
    }

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        Copy(GetString(ordinal).AsSpan(), dataOffset, buffer, bufferOffset, length);

    /// <summary>The column's UTF-8 bytes in this row, read from the batch without a string.</summary>
    /// <remarks>The span is valid until the reader moves to another row.</remarks>
    public ReadOnlySpan<byte> GetUtf8(int ordinal) => Utf8(ordinal, nameof(GetUtf8));

    /// <summary>
    /// The column's text, as JSON, deserialised into <typeparamref name="T"/> from its UTF-8 bytes, with
    /// no string between the batch and the object (D380). The default of <typeparamref name="T"/> for
    /// NULL. A column that is not <c>VARCHAR</c> is refused; text that is not JSON throws
    /// <see cref="JsonException"/>.
    /// </summary>
    [RequiresUnreferencedCode(JsonByReflection)]
    [RequiresDynamicCode(JsonByReflection)]
    public T? GetFromJson<T>(int ordinal) => GetFromJson<T>(ordinal, (JsonSerializerOptions?)null);

    /// <summary>The same, with the serializer's options.</summary>
    [RequiresUnreferencedCode(JsonByReflection)]
    [RequiresDynamicCode(JsonByReflection)]
    public T? GetFromJson<T>(int ordinal, JsonSerializerOptions? options) =>
        IsDBNull(ordinal) ? default : JsonSerializer.Deserialize<T>(Utf8(ordinal, nameof(GetFromJson)), options);

    /// <summary>
    /// The same, with the metadata <c>System.Text.Json</c>'s source generator writes, so nothing is found
    /// by reflection: safe to trim and to compile ahead of time.
    /// </summary>
    public T? GetFromJson<T>(int ordinal, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return IsDBNull(ordinal) ? default : JsonSerializer.Deserialize(Utf8(ordinal, nameof(GetFromJson)), typeInfo);
    }

    /// <summary>
    /// The value as <typeparamref name="T"/>, by the getters' rules. A <c>LIST</c> reads as
    /// <c>T[]</c> or <c>List&lt;T&gt;</c>, each element by the same rules and none boxed, a NULL element
    /// only into a nullable <c>T</c>; a composite as a record, through
    /// <see cref="RecordBatchExtensions.GetComposite{T}"/>; <see cref="object"/> as
    /// <see cref="GetValue"/> gives it.
    /// </summary>
    public override T GetFieldValue<T>(int ordinal)
    {
        if (typeof(T) == typeof(object))
        {
            return (T)GetValue(ordinal);
        }

        if (Type(ordinal).Kind == TypeKind.List && Lists<T>.Read is { } list)
        {
            return list(this, ordinal);
        }

        if (Cells.IsNullable<T>.Value)
        {
            return IsDBNull(ordinal) ? default! : Cells.ReadNullable<T>(Cell(ordinal), Getter<T>.Name);
        }

        return Cells.Read<T>(Cell(ordinal), Getter<T>.Name);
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

    public ReadOnlyCollection<DbColumn> GetColumnSchema() => new(Columns());

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// The result's columns, built once per statement's schema and shared, since a column cannot change
    /// (D380). The schema table itself is built per call: measured, a copy of a kept table costs as much
    /// as building one.
    /// </summary>
    private ChalkDbColumn[] Columns() =>
        ColumnsBySchema.GetValue(_schema, static schema =>
            [.. schema.FieldsList.Select((field, i) =>
                new ChalkDbColumn(field, i, ArrowTypeMapping.FromArrow(field.DataType, field.IsNullable)))]);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ArrowSchema, ChalkDbColumn[]> ColumnsBySchema = new();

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

    private void Begin(Reading reading)
    {
        if (_reading == Reading.NotYet)
        {
            _reading = reading;
        }
        else if (_reading != reading)
        {
            throw new InvalidOperationException(_reading == Reading.Rows
                ? "This reader is reading rows, so it cannot read batches. A reader reads rows or batches, not both."
                : "This reader is reading batches, so it cannot read rows. A reader reads rows or batches, not both.");
        }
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

    /// <summary>The current row's value in a column, which is not NULL.</summary>
    private Cell Cell(int ordinal) => new(NotNull(ordinal), _row, _types[ordinal], _schema.FieldsList[ordinal].Name);

    private ReadOnlySpan<byte> Utf8(int ordinal, string getter)
    {
        var cell = Cell(ordinal);
        return cell.Type.Kind == TypeKind.String ? cell.Array.GetUtf8(cell.Row) : throw Cells.Refused(cell, getter);
    }

    /// <summary>A value as <see cref="GetValue"/> gives it; the caller has seen it is not NULL.</summary>
    private static object? Value(IArrowArray array, int row) => RecordBatchExtensions.ValueAt(array, row);

    /// <summary>
    /// A <c>LIST</c>'s elements as <typeparamref name="TElement"/>, each by the getters' rules: one array,
    /// no element boxed but a nullable one.
    /// </summary>
    private TElement[] Elements<TElement>(int ordinal, string getter)
    {
        var list = (ListArray)NotNull(ordinal);
        var type = _types[ordinal].Element!.Value;
        var name = _schema.FieldsList[ordinal].Name;
        var values = list.GetSlicedValues(_row);
        var elements = new TElement[values.Length];
        var nullable = !typeof(TElement).IsValueType || Cells.IsNullable<TElement>.Value;
        for (var i = 0; i < elements.Length; i++)
        {
            var cell = new Cell(values, i, type, name, i);
            if (values.IsNull(i))
            {
                elements[i] = nullable
                    ? default!
                    : throw new InvalidCastException(
                        $"{Cells.Subject(cell)} is NULL, which a {typeof(TElement).Name} cannot hold. Read the "
                        + $"list as {typeof(TElement).Name}?[] to keep its NULLs.");
                continue;
            }

            elements[i] = Cells.IsNullable<TElement>.Value
                ? Cells.ReadNullable<TElement>(cell, getter)
                : Cells.Read<TElement>(cell, getter);
        }

        return elements;
    }

    private static TElement[] ArrayOf<TElement>(ChalkDataReader reader, int ordinal) =>
        reader.Elements<TElement>(ordinal, Getter<TElement[]>.Name);

    private static List<TElement> ListOf<TElement>(ChalkDataReader reader, int ordinal) =>
        [.. reader.Elements<TElement>(ordinal, Getter<List<TElement>>.Name)];

    /// <summary>How a <c>LIST</c> reads as <typeparamref name="T"/>, if <typeparamref name="T"/> is an array or a list; built once.</summary>
    private static class Lists<T>
    {
        public static readonly Func<ChalkDataReader, int, T>? Read = Build();

        private static Func<ChalkDataReader, int, T>? Build()
        {
            var type = typeof(T);
            var (method, element) = type switch
            {
                { IsSZArray: true } => (nameof(ArrayOf), type.GetElementType()!),
                { IsGenericType: true } when type.GetGenericTypeDefinition() == typeof(List<>) =>
                    (nameof(ListOf), type.GetGenericArguments()[0]),
                _ => (null, null),
            };

            return method is null
                ? null
                : typeof(ChalkDataReader)
                    .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(element!)
                    .CreateDelegate<Func<ChalkDataReader, int, T>>();
        }
    }

    /// <summary>How a value reads as a nullable <typeparamref name="T"/>: as its underlying type, built once.</summary>
    /// <summary>The getter a refusal names for <typeparamref name="T"/>: <c>GetFieldValue&lt;Int32[]&gt;</c>.</summary>
    private static class Getter<T>
    {
        public static readonly string Name = $"GetFieldValue<{Describe(typeof(T))}>";

        private static string Describe(Type type) => type switch
        {
            { IsGenericType: true } when Nullable.GetUnderlyingType(type) is { } underlying => Describe(underlying) + "?",
            { IsGenericType: true } => type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(Describe)) + ">",
            { IsArray: true } => Describe(type.GetElementType()!) + "[]",
            _ => type.Name,
        };
    }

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
