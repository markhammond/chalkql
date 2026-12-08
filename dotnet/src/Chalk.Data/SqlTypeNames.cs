using System.Globalization;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Data;

/// <summary>A ChalkQL type as SQL spells it, and the getter that reads it.</summary>
internal static class SqlTypeNames
{
    public static string Of(ChalkType type) => type.Kind switch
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
        TypeKind.Decimal => string.Create(CultureInfo.InvariantCulture, $"DECIMAL({type.Precision}, {type.Scale})"),
        TypeKind.Uuid => "UUID",
        TypeKind.IntervalDay => "INTERVAL DAY TO SECOND",
        TypeKind.IntervalYear => "INTERVAL YEAR TO MONTH",
        TypeKind.List => type.Element is { } element ? Of(element) + " ARRAY" : "ARRAY",
        TypeKind.Composite => "ROW",
        _ => type.Kind.ToString().ToUpperInvariant(),
    };

    /// <summary>The getter a refusal points to: the one that reads a column of the type.</summary>
    public static string Getter(ChalkType type) => type.Kind switch
    {
        TypeKind.Bool => "GetBoolean",
        TypeKind.I8 => "GetFieldValue<sbyte>",
        TypeKind.I16 => "GetInt16",
        TypeKind.I32 => "GetInt32",
        TypeKind.I64 => "GetInt64",
        TypeKind.Fp32 => "GetFloat",
        TypeKind.Fp64 => "GetDouble",
        TypeKind.String => "GetString",
        TypeKind.Binary => "GetFieldValue<byte[]>",
        TypeKind.Date => "GetFieldValue<DateOnly>",
        TypeKind.Time => "GetFieldValue<TimeOnly>",
        TypeKind.Timestamp => "GetDateTime",
        TypeKind.TimestampTz => "GetFieldValue<DateTimeOffset>",
        TypeKind.Decimal => "GetDecimal",
        TypeKind.Uuid => "GetGuid",
        TypeKind.IntervalDay => "GetFieldValue<TimeSpan>",
        TypeKind.IntervalYear => "GetInt32, a count of months",
        _ => "GetValue",
    };
}
