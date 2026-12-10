using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Storage;

/// <summary>
/// ChalkQL's types as EF Core maps them (design 83 §3.4): one mapping per ChalkQL type, by the CLR type
/// a property has or by the column type it names. A CLR type with no ChalkQL type has no mapping, so
/// EF Core refuses the property when the model is built, naming it. A list keeps EF Core's own mapping,
/// which a list parameter needs before it is bound one element at a time (decision g); a list property
/// is refused by <see cref="ChalkModelValidator"/>.
/// </summary>
internal sealed partial class ChalkTypeMappingSource(
    TypeMappingSourceDependencies dependencies, RelationalTypeMappingSourceDependencies relationalDependencies)
    : RelationalTypeMappingSource(dependencies, relationalDependencies)
{
    /// <summary>ChalkQL's DECIMAL for a <c>decimal</c> with no precision: the one a POCO property gets.</summary>
    private const int DefaultPrecision = 28;

    private const int DefaultScale = 10;

    private const string Timestamp = "TIMESTAMP(9)";

    private const string TimestampTz = "TIMESTAMP(9) WITH LOCAL TIME ZONE";

    private static readonly ChalkBoolTypeMapping Bool = new();
    private static readonly SByteTypeMapping SByte = new("TINYINT", DbType.SByte);
    private static readonly ShortTypeMapping Short = new("SMALLINT", DbType.Int16);
    private static readonly IntTypeMapping Int = new("INTEGER", DbType.Int32);
    private static readonly LongTypeMapping Long = new("BIGINT", DbType.Int64);
    private static readonly ChalkFloatTypeMapping Float = new();
    private static readonly ChalkDoubleTypeMapping Double = new();
    private static readonly DecimalTypeMapping Decimal = DecimalOf(DefaultPrecision, DefaultScale);
    private static readonly StringTypeMapping String = new("VARCHAR", DbType.String, unicode: true, size: null);
    private static readonly ChalkByteArrayTypeMapping Binary = new();
    private static readonly ChalkDateOnlyTypeMapping DateOnly = new();
    private static readonly ChalkTimeOnlyTypeMapping TimeOnly = new();
    private static readonly ChalkDateTimeTypeMapping DateTime = new(Timestamp, instant: false);
    private static readonly ChalkDateTimeTypeMapping DateTimeInstant = new(TimestampTz, instant: true);
    private static readonly ChalkDateTimeOffsetTypeMapping DateTimeOffset = new(TimestampTz);
    private static readonly ChalkGuidTypeMapping Guid = new();
    private static readonly ChalkTimeSpanTypeMapping TimeSpan = new();

    private static readonly Dictionary<Type, RelationalTypeMapping> ByClrType = new()
    {
        [typeof(bool)] = Bool,
        [typeof(sbyte)] = SByte,
        [typeof(short)] = Short,
        [typeof(int)] = Int,
        [typeof(long)] = Long,
        [typeof(float)] = Float,
        [typeof(double)] = Double,
        [typeof(decimal)] = Decimal,
        [typeof(string)] = String,
        [typeof(byte[])] = Binary,
        [typeof(DateOnly)] = DateOnly,
        [typeof(TimeOnly)] = TimeOnly,
        [typeof(DateTime)] = DateTime,
        [typeof(DateTimeOffset)] = DateTimeOffset,
        [typeof(Guid)] = Guid,
        [typeof(TimeSpan)] = TimeSpan,
    };

    protected override RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (mappingInfo.StoreTypeName is { } storeType)
        {
            return ByStoreType(storeType, clrType);
        }

        if (clrType == typeof(decimal) && (mappingInfo.Precision is not null || mappingInfo.Scale is not null))
        {
            return DecimalOf(mappingInfo.Precision ?? DefaultPrecision, mappingInfo.Scale ?? 0);
        }

        return clrType is not null && ByClrType.TryGetValue(clrType, out var mapping) ? mapping : null;
    }

    /// <summary>
    /// The mapping for a column type as ChalkQL names it, for a property of <paramref name="clrType"/>, or
    /// for none where the type alone is known: null where the two do not go together.
    /// </summary>
    private static RelationalTypeMapping? ByStoreType(string storeType, Type? clrType)
    {
        var match = StoreTypePattern().Match(storeType.Trim());
        if (!match.Success)
        {
            return null;
        }

        var name = Whitespace().Replace(match.Groups["name"].Value + " " + match.Groups["suffix"].Value, " ").Trim().ToUpperInvariant();
        var arguments = match.Groups["args"].Success
            ? match.Groups["args"].Value.Split(',').Select(a => int.Parse(a.Trim(), CultureInfo.InvariantCulture)).ToArray()
            : [];
        RelationalTypeMapping? natural = name switch
        {
            "BOOLEAN" or "BOOL" => Bool,
            "TINYINT" => SByte,
            "SMALLINT" => Short,
            "INTEGER" or "INT" => Int,
            "BIGINT" => Long,
            "REAL" => Float,
            "DOUBLE" or "DOUBLE PRECISION" or "FLOAT" => Double,
            "DECIMAL" or "NUMERIC" or "DEC" => arguments.Length switch
            {
                0 => Decimal,
                1 => DecimalOf(arguments[0], 0),
                _ => DecimalOf(arguments[0], arguments[1]),
            },
            "VARCHAR" or "CHAR" or "CHARACTER VARYING" or "CHARACTER" or "STRING" => String,
            "VARBINARY" or "BINARY" or "BINARY VARYING" => Binary,
            "DATE" => DateOnly,
            "TIME" => TimeOnly,
            "TIMESTAMP" => clrType == typeof(DateOnly) ? null : DateTime,
            "TIMESTAMP WITH TIME ZONE" or "TIMESTAMP WITH LOCAL TIME ZONE" or "TIMESTAMP_TZ" =>
                clrType == typeof(DateTime) ? DateTimeInstant : DateTimeOffset,
            "UUID" => Guid,
            _ when name.StartsWith("INTERVAL DAY", StringComparison.Ordinal) => TimeSpan,
            _ => null,
        };

        if (natural is null || (clrType is not null && natural.ClrType != clrType))
        {
            return null;
        }

        return string.Equals(natural.StoreType, storeType, StringComparison.Ordinal)
            ? natural
            : natural.WithStoreTypeAndSize(storeType, size: null);
    }

    private static DecimalTypeMapping DecimalOf(int precision, int scale) =>
        new(string.Create(CultureInfo.InvariantCulture, $"DECIMAL({precision}, {scale})"), DbType.Decimal, precision, scale);

    /// <summary>A type name, its arguments in brackets, and what follows them: <c>TIMESTAMP(9) WITH LOCAL TIME ZONE</c>.</summary>
    [GeneratedRegex(@"^(?<name>[A-Za-z_][A-Za-z_ ]*?)\s*(\((?<args>[0-9 ,]+)\))?\s*(?<suffix>[A-Za-z_ ]*)$")]
    private static partial Regex StoreTypePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
