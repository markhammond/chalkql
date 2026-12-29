using System.Data.SqlTypes;
using System.Globalization;
using System.Runtime.CompilerServices;
using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// The <c>sys</c> tables as an engine reads them. It holds no rows: each scan reads those of the caller whose statement
/// is running, which <see cref="SystemCaller.Current"/> has.
/// </summary>
internal sealed class SystemSource : ISourceRuntime
{
    private static readonly SchemaDescriptor Schema = new()
    {
        SourceId = "sys",
        Name = SystemRows.Sys.Name,
        Kind = SourceKind.Local,
        Tables = [.. SystemTables.All.Select(t => t.Descriptor)],
        Functions = SystemFunctions.Descriptors,
    };

    public string SourceId => Schema.SourceId;

    public StringLayouts NativeStringLayout => StringLayouts.Utf8;

    public SchemaDescriptor DescribeSchema() => Schema;

    public async IAsyncEnumerable<RecordBatch> ScanAsync(ScanRequest request, ScanContext context, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.PushedFilter is not null)
        {
            throw new SourceContractException(SourceId, request.Table, "A filter was pushed into a scan, and this source evaluates none.");
        }

        var table = SystemTables.Named(request.Table) ?? throw new SourceContractException(SourceId, request.Table, "There is no such table.");
        var columns = request.Projection.Select(at => table.Columns[at]).ToArray();
        foreach (var rows in table.Rows(SystemCaller.Current).Chunk(request.BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            context.Stats.AddRowsScanned(rows.Length);
            yield return new RecordBatch(request.OutputSchema, columns.Select((c, i) => Values(c, rows, request.OutputSchema.FieldsList[i].DataType)), rows.Length);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>One column of some rows.</summary>
    private static IArrowArray Values(SystemColumn column, object[] rows, IArrowType type) => column.Type.Type.Kind switch
    {
        TypeKind.String => Build(column, rows, new StringArray.Builder(), (b, v) => b.Append((string)v), b => b.AppendNull()).Build(),
        TypeKind.Bool => Build(column, rows, new BooleanArray.Builder(), (b, v) => b.Append((bool)v), b => b.AppendNull()).Build(),
        TypeKind.I16 => Build(column, rows, new Int16Array.Builder(), (b, v) => b.Append(Convert.ToInt16(v, CultureInfo.InvariantCulture)), b => b.AppendNull()).Build(),
        TypeKind.I32 => Build(column, rows, new Int32Array.Builder(), (b, v) => b.Append(Convert.ToInt32(v, CultureInfo.InvariantCulture)), b => b.AppendNull()).Build(),
        TypeKind.I64 => Build(column, rows, new Int64Array.Builder(), (b, v) => b.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture)), b => b.AppendNull()).Build(),
        TypeKind.Fp64 => Build(column, rows, new DoubleArray.Builder(), (b, v) => b.Append(Convert.ToDouble(v, CultureInfo.InvariantCulture)), b => b.AppendNull()).Build(),
        TypeKind.Decimal => Build(column, rows, new Decimal128Array.Builder((Decimal128Type)type), (b, v) => b.Append(new SqlDecimal(Convert.ToInt32(v, CultureInfo.InvariantCulture))), b => b.AppendNull()).Build(),
        // What ChalkQL has no value of: a date a table was made, a login's number, a file's.
        TypeKind.Timestamp => Build(column, rows, new TimestampArray.Builder((TimestampType)type), Never, b => b.AppendNull()).Build(),
        TypeKind.Binary => Build(column, rows, new BinaryArray.Builder(), Never, b => b.AppendNull()).Build(),
        TypeKind.Uuid => new Apache.Arrow.Arrays.FixedSizeBinaryArray(new ArrayData(
            type, rows.Length, rows.Length, 0, [new ArrowBuffer(new byte[(rows.Length + 7) / 8]), new ArrowBuffer(new byte[16 * rows.Length])])),
        _ => throw new NotSupportedException($"The column {column.Name} is {column.Type.Name}, which no sys table has yet."),
    };

    private static TBuilder Build<TBuilder>(SystemColumn column, object[] rows, TBuilder builder, Action<TBuilder, object> append, Action<TBuilder> appendNull)
    {
        foreach (var row in rows)
        {
            if (column.Value?.Invoke(row) is { } value)
            {
                append(builder, value);
            }
            else
            {
                appendNull(builder);
            }
        }

        return builder;
    }

    private static void Never<TBuilder>(TBuilder builder, object value) =>
        throw new NotSupportedException("A sys table has no value of this type, only NULL.");
}
