using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using Chalk.Sources;
using TypeKind = Chalk.Ir.TypeKind;
using ArrowSchema = Apache.Arrow.Schema;

namespace Chalk.FlightSql;

/// <summary>One column as it crosses the wire: its name, ChalkQL type and what the access policy says it discloses.</summary>
internal sealed record WireColumn(string Name, ChalkType Type, string? Disclosure)
{
    /// <summary>For a column the caller may only aggregate, the aggregates it allows; null otherwise.</summary>
    public IReadOnlyList<string>? Aggregates { get; init; }
}

/// <summary>
/// The Arrow a client is sent: ChalkQL's own, except where Apache's Flight SQL ODBC driver has no reader
/// for it.
/// </summary>
/// <remarks>
/// <para>
/// The driver reads booleans, integers, floats, <c>DECIMAL</c> (as Arrow decimal128), strings, binary,
/// dates, times and timestamps. It has no reader for a UUID (fixed-size binary), an interval, a list or a
/// composite, nor for strings in Arrow's view layout, which ChalkQL produces by default. So strings cross
/// in the classic layout, and the other four as text: a UUID in its canonical form, an interval as SQL
/// writes its literal, a list or a composite as JSON. ChalkQL's own <c>CAST</c> to <c>VARCHAR</c> defines
/// none of these, so there is no other form to match.
/// </para>
/// <para>
/// A client that reads Arrow itself asks for the types unchanged with the <see cref="NativeHeader"/>
/// request header. Strings still cross in the classic layout then, so that the schema a call promises
/// cannot depend on the layout the engine picked for a batch.
/// </para>
/// <para>
/// Each field carries Flight SQL's column metadata: the type's name as ChalkQL's <c>CAST</c> accepts it,
/// and a decimal's precision and scale. The driver reads the type name without checking the field has
/// metadata at all, so every field has it.
/// </para>
/// </remarks>
internal static class Wire
{
    /// <summary>The request header that asks for every column in ChalkQL's own Arrow type.</summary>
    public const string NativeHeader = "chalkql-arrow-types";

    /// <summary>The value of <see cref="NativeHeader"/> that asks for the types unchanged.</summary>
    public const string Unchanged = "unchanged";

    public const string TypeNameKey = "ARROW:FLIGHT:SQL:TYPE_NAME";
    public const string PrecisionKey = "ARROW:FLIGHT:SQL:PRECISION";
    public const string ScaleKey = "ARROW:FLIGHT:SQL:SCALE";
    public const string SchemaNameKey = "ARROW:FLIGHT:SQL:SCHEMA_NAME";
    public const string TableNameKey = "ARROW:FLIGHT:SQL:TABLE_NAME";

    /// <summary>The field metadata key the access policy labels a column with.</summary>
    public const string DisclosureKey = "chalk.disclosure";

    /// <summary>
    /// The field metadata key that names, comma-separated, the aggregates a listed column the caller may only
    /// aggregate allows.
    /// </summary>
    public const string AggregatesKey = "chalk.aggregates";

    public static ArrowSchema SchemaOf(IReadOnlyList<WireColumn> columns, bool native, string? schema = null, string? table = null)
    {
        var fields = new List<Field>(columns.Count);
        foreach (var column in columns)
        {
            fields.Add(FieldOf(column, native, schema, table));
        }

        return new ArrowSchema(fields, metadata: null);
    }

    public static Field FieldOf(WireColumn column, bool native, string? schema = null, string? table = null)
    {
        var type = column.Type;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TypeNameKey] = AsText(type, native) ? "VARCHAR" : SqlTypeName(type),
        };
        if (type.Kind == TypeKind.Decimal)
        {
            metadata[PrecisionKey] = type.Precision.ToString(CultureInfo.InvariantCulture);
            metadata[ScaleKey] = type.Scale.ToString(CultureInfo.InvariantCulture);
        }

        if (schema is not null)
        {
            metadata[SchemaNameKey] = schema;
        }

        if (table is not null)
        {
            metadata[TableNameKey] = table;
        }

        if (column.Disclosure is { } disclosure)
        {
            metadata[DisclosureKey] = disclosure;
        }

        if (column.Aggregates is { } aggregates)
        {
            metadata[AggregatesKey] = string.Join(",", aggregates);
        }

        return new Field(column.Name, TypeOf(type, native), type.Nullable, metadata);
    }

    /// <summary>The Arrow type a value of <paramref name="type"/> crosses the wire as.</summary>
    public static IArrowType TypeOf(ChalkType type, bool native) => type.Kind switch
    {
        _ when AsText(type, native) => StringType.Default,
        TypeKind.String => StringType.Default,
        TypeKind.List => new ListType(new Field(
            ArrowTypeMapping.ListElementName, TypeOf(type.Element!.Value, native), type.Element!.Value.Nullable)),
        TypeKind.Composite => new StructType([.. type.Fields.Select(f => new Field(f.Name, TypeOf(f.Type, native), f.Type.Nullable))]),
        _ => ArrowTypeMapping.ToArrow(type),
    };

    /// <summary>Whether a value of <paramref name="type"/> crosses as text.</summary>
    public static bool AsText(ChalkType type, bool native) =>
        !native && type.Kind is TypeKind.Uuid or TypeKind.IntervalDay or TypeKind.IntervalYear or TypeKind.List or TypeKind.Composite;

    /// <summary>A ChalkQL type as its <c>CAST</c> spells it, with a decimal's precision and scale left to the metadata.</summary>
    public static string SqlTypeName(ChalkType type) => type.Kind switch
    {
        TypeKind.Bool => "BOOLEAN",
        TypeKind.I8 => "TINYINT",
        TypeKind.I16 => "SMALLINT",
        TypeKind.I32 => "INTEGER",
        TypeKind.I64 => "BIGINT",
        TypeKind.Fp32 => "REAL",
        TypeKind.Fp64 => "DOUBLE",
        TypeKind.String => "VARCHAR",
        TypeKind.Binary => "VARBINARY",
        TypeKind.Date => "DATE",
        TypeKind.Time => "TIME",
        TypeKind.Timestamp => "TIMESTAMP",
        TypeKind.TimestampTz => "TIMESTAMP WITH TIME ZONE",
        TypeKind.Decimal => "DECIMAL",
        TypeKind.Uuid => "UUID",
        TypeKind.IntervalDay => "INTERVAL DAY TO SECOND",
        TypeKind.IntervalYear => "INTERVAL YEAR TO MONTH",
        TypeKind.List => type.Element is { } element ? SqlTypeName(element) + " ARRAY" : "ARRAY",
        TypeKind.Composite => "ROW",
        _ => type.Kind.ToString().ToUpperInvariant(),
    };

    /// <summary>
    /// <paramref name="batch"/> with each column in its wire type, under <paramref name="schema"/>. A column
    /// already in its wire type is the batch's own array; a converted one is new, and owns nothing of the
    /// batch's, so the batch may be disposed once the result is written.
    /// </summary>
    public static RecordBatch Convert(RecordBatch batch, ArrowSchema schema, IReadOnlyList<WireColumn> columns, bool native)
    {
        var arrays = new IArrowArray[batch.ColumnCount];
        for (var i = 0; i < arrays.Length; i++)
        {
            arrays[i] = ConvertArray(batch.Column(i), columns[i].Type, native);
        }

        return new RecordBatch(schema, arrays, batch.Length);
    }

    private static IArrowArray ConvertArray(IArrowArray array, ChalkType type, bool native)
    {
        if (AsText(type, native))
        {
            var builder = new StringArray.Builder();
            for (var row = 0; row < array.Length; row++)
            {
                if (array.IsNull(row))
                {
                    builder.AppendNull();
                }
                else
                {
                    builder.Append(TextValues.Of(array, row, type));
                }
            }

            return builder.Build();
        }

        return Normalize(array);
    }

    /// <summary>The array with every string, at any depth, in the classic layout.</summary>
    internal static IArrowArray Normalize(IArrowArray array)
    {
        switch (array)
        {
            case StringViewArray view:
                var builder = new StringArray.Builder();
                for (var row = 0; row < view.Length; row++)
                {
                    if (view.IsNull(row))
                    {
                        builder.AppendNull();
                    }
                    else
                    {
                        builder.Append(view.GetString(row));
                    }
                }

                return builder.Build();

            case ListArray list:
                var values = Normalize(list.Values);
                if (ReferenceEquals(values, list.Values))
                {
                    return list;
                }

                var listType = (ListType)list.Data.DataType;
                var element = new Field(listType.ValueField.Name, values.Data.DataType, listType.ValueField.IsNullable);
                return ArrowArrayFactory.BuildArray(new ArrayData(
                    new ListType(element),
                    list.Data.Length,
                    list.Data.NullCount,
                    list.Data.Offset,
                    list.Data.Buffers,
                    [values.Data]));

            case StructArray composite:
                var children = composite.Data.Children.Select(c => Normalize(ArrowArrayFactory.BuildArray(c))).ToArray();
                if (children.Select((c, i) => ReferenceEquals(c.Data, composite.Data.Children[i])).All(same => same))
                {
                    return composite;
                }

                var structType = (StructType)composite.Data.DataType;
                var fields = structType.Fields.Select((f, i) => new Field(f.Name, children[i].Data.DataType, f.IsNullable));
                return ArrowArrayFactory.BuildArray(new ArrayData(
                    new StructType([.. fields]),
                    composite.Data.Length,
                    composite.Data.NullCount,
                    composite.Data.Offset,
                    composite.Data.Buffers,
                    [.. children.Select(c => c.Data)]));

            default:
                return array;
        }
    }
}
