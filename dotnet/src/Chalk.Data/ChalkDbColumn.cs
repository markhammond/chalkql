using System.Data.Common;
using Apache.Arrow;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>One column of a ChalkQL result, as <see cref="ChalkDataReader.GetColumnSchema"/> describes it.</summary>
public sealed class ChalkDbColumn : DbColumn
{
    /// <summary>The schema table column, and the <see cref="DbColumn"/> property, holding the column's disclosure.</summary>
    public const string DisclosureProperty = "ChalkDisclosure";

    /// <summary>The schema table column, and the <see cref="DbColumn"/> property, holding a composite's fields.</summary>
    public const string FieldsProperty = "ChalkFields";

    internal ChalkDbColumn(Field field, int ordinal, ChalkType type)
        : this(field.Name, ordinal, type)
    {
        if (field.Metadata is { } metadata
            && metadata.TryGetValue(SchemaTableExtensions.DisclosureProperty, out var disclosure))
        {
            Disclosure = disclosure;
        }
    }

    private ChalkDbColumn(string name, int? ordinal, ChalkType type)
    {
        ChalkType = type;
        ColumnName = name;
        ColumnOrdinal = ordinal;
        DataType = SchemaTableExtensions.ClrType(type);
        DataTypeName = SqlTypeNames.Of(type);
        AllowDBNull = type.Nullable;
        IsReadOnly = true;
        IsKey = false;
        IsUnique = false;
        IsAutoIncrement = false;
        IsLong = false;
        ColumnSize = -1;
        if (type.Kind == TypeKind.Decimal)
        {
            NumericPrecision = type.Precision;
            NumericScale = type.Scale;
        }

        Fields = type.Kind == TypeKind.Composite
            ? [.. type.Fields.Select(f => new ChalkDbColumn(f.Name, null, f.Type))]
            : [];
    }

    /// <summary>The column's ChalkQL type.</summary>
    public ChalkType ChalkType { get; }

    /// <summary>
    /// What an access policy discloses of the column — <c>FULL</c>, <c>MASKED</c>, <c>REDACTED</c>,
    /// <c>PER_ROW</c>, <c>AGGREGATE</c> or <c>TESTED</c> — where the result carries it, and null where not.
    /// </summary>
    public string? Disclosure { get; }

    /// <summary>A composite column's fields, in declared order; empty for every other column.</summary>
    public IReadOnlyList<DbColumn> Fields { get; }

    public override object? this[string property] => property switch
    {
        nameof(ChalkType) => ChalkType,
        DisclosureProperty or nameof(Disclosure) => Disclosure,
        FieldsProperty or nameof(Fields) => Fields,
        _ => base[property],
    };
}
