using System.Globalization;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// A ChalkQL type as SQL Server's catalog would describe the type it is sent as (see <see cref="TdsTypes"/>):
/// its name, the numbers <c>sys.columns</c> holds for it, and how SQL Server's catalog procedures describe it
/// to a client in ODBC's terms, which JDBC's are too.
/// </summary>
internal readonly record struct SqlServerType(string Name, int? Radix, int Precision, int? Scale, int? DateTimePrecision, int? CharacterLength)
{
    /// <summary>As the catalog procedures describe it.</summary>
    public required OdbcType Odbc { get; init; }

    /// <summary>The number <c>sys.types</c> has for it, and how many bytes a value takes there: -1 for a type with no limit.</summary>
    public (int Id, short Length) System => Name switch
    {
        "bit" => (104, 1),
        "smallint" => (52, 2),
        "int" => (56, 4),
        "bigint" => (127, 8),
        "real" => (59, 4),
        "float" => (62, 8),
        "decimal" => (106, Precision switch { <= 9 => 5, <= 19 => 9, <= 28 => 13, _ => 17 }),
        "varbinary" => (165, -1),
        "date" => (40, 3),
        "time" => (41, 5),
        "datetime2" => (42, 8),
        "datetimeoffset" => (43, 10),
        "uniqueidentifier" => (36, 16),
        _ => (231, -1),
    };

    /// <summary>The type as a statement declares it.</summary>
    public string Declaration => Name switch
    {
        "decimal" => string.Create(CultureInfo.InvariantCulture, $"decimal({Precision},{Scale})"),
        "nvarchar" or "varbinary" => Name + "(max)",
        "time" or "datetime2" or "datetimeoffset" => Name + "(7)",
        _ => Name,
    };

    public static SqlServerType Of(ChalkType type) => type.Kind switch
    {
        TypeKind.Bool => new("bit", 10, 1, 0, null, null) { Odbc = new(-7, 1, 1, null, null, 50) },
        TypeKind.I8 or TypeKind.I16 => new("smallint", 10, 5, 0, null, null) { Odbc = new(5, 5, 2, 0, 10, 52) },
        TypeKind.I32 => new("int", 10, 10, 0, null, null) { Odbc = new(4, 10, 4, 0, 10, 56) },
        TypeKind.I64 => new("bigint", 10, 19, 0, null, null) { Odbc = new(-5, 19, 8, 0, 10, 63) },
        TypeKind.Fp32 => new("real", 2, 24, null, null, null) { Odbc = new(7, 24, 4, null, 2, 59) },
        TypeKind.Fp64 => new("float", 2, 53, null, null, null) { Odbc = new(6, 53, 8, null, 2, 62) },
        TypeKind.Decimal => Decimal(type.Precision is > 0 and <= 38 ? type.Precision : 38, Math.Clamp(type.Scale, 0, 38)),
        TypeKind.Binary => new("varbinary", null, 0, 0, null, -1) { Odbc = new(-3, int.MaxValue, int.MaxValue, null, null, 37) { Octets = int.MaxValue } },
        TypeKind.Date => new("date", null, 10, 0, 0, null) { Odbc = new(91, 10, 6, 0, null, 0) { DateTimeCode = 1, Before3 = 9 } },
        TypeKind.Time => new("time", null, 16, 7, 7, null) { Odbc = new(-154, 16, 10, 7, null, 0) },
        TypeKind.Timestamp => new("datetime2", null, 27, 7, 7, null) { Odbc = new(93, 27, 16, 7, null, 0) { DateTimeCode = 3, Before3 = 11 } },
        TypeKind.TimestampTz => new("datetimeoffset", null, 34, 7, 7, null) { Odbc = new(-155, 34, 20, 7, null, 0) },
        TypeKind.Uuid => new("uniqueidentifier", null, 0, 0, null, null) { Odbc = new(-11, 36, 16, null, null, 36) },
        // Text, and what is sent as text. An unbounded nvarchar's length comes out as 0 by the arithmetic of the
        // statement Excel was recorded sending, half of the -1 SQL Server keeps for it.
        _ => new("nvarchar", null, 0, 0, null, 0) { Odbc = new(-9, MostCharacters, 2 * MostCharacters, null, null, 39) { Octets = 2 * MostCharacters } },
    };

    /// <summary>How many characters an unbounded <c>nvarchar</c> holds.</summary>
    private const int MostCharacters = 1_073_741_823;

    private static SqlServerType Decimal(int precision, int scale) =>
        new("decimal", 10, precision, scale, null, null) { Odbc = new(3, precision, precision + 2, (short)scale, 10, 55) };
}

/// <summary>
/// A type in the terms of ODBC's <c>SQLColumns</c>, which <c>sp_columns</c> answers in: its code, how many digits
/// or characters it holds, the bytes a client needs for a value, its scale and radix, and SQL Server's own
/// number for it. The values are those Microsoft documents for each type at the size the endpoint sends it.
/// </summary>
internal readonly record struct OdbcType(short Code, int Precision, int Length, short? Scale, short? Radix, short SqlServerCode)
{
    /// <summary>For a date and a date with a time, which of ODBC's date and time types it is.</summary>
    public short? DateTimeCode { get; init; }

    /// <summary>The code ODBC used before its version 3, where it was another.</summary>
    public short? Before3 { get; init; }

    /// <summary>The most bytes a text or binary value holds; null for any other type.</summary>
    public int? Octets { get; init; }

    /// <summary>The code in the ODBC version a client says it speaks: 2 unless it says 3.</summary>
    public short CodeIn(int version) => version >= 3 ? Code : Before3 ?? Code;

    /// <summary>The code as a descriptor has it: the same, but 9 for a date and a date with a time, which <see cref="DateTimeCode"/> tells apart.</summary>
    public short DescriptorCode => DateTimeCode is null ? Code : (short)9;
}
