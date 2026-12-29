using System.Globalization;
using Chalk.Catalog;

namespace Chalk.Tds;

/// <summary>
/// The type SQL Server documents for a column of its catalog, as it is written there: <c>sysname</c>, <c>nvarchar(60)</c>
/// or <c>tinyint</c>, with what <c>sys.types</c> and <c>sys.columns</c> say of it, and the ChalkQL type that holds it.
/// </summary>
internal sealed record SystemType(string Name, int SystemId, int UserId, short Length, byte Precision, byte Scale, ChalkType Type)
{
    /// <summary>
    /// How a <c>tinyint</c> is held: ChalkQL has no whole number of one byte without a sign, and a column such as
    /// <c>system_type_id</c> goes up to 241. No column here is documented as a decimal of these digits.
    /// </summary>
    public static readonly ChalkType TinyInt = ChalkType.Decimal(3, 0);

    /// <summary>Whether a value is text, which is what a collation and the padding of short values are about.</summary>
    public bool IsText => Name is "char" or "varchar" or "nchar" or "nvarchar" or "sysname";

    /// <summary>Whether a value is bytes.</summary>
    public bool IsBinary => Name is "binary" or "varbinary" or "image";

    /// <summary>The types <c>sys.types</c> lists: those a column listed here can have, the system's own columns included.</summary>
    public static IReadOnlyList<SystemType> All { get; } =
    [
        new("image", 34, 34, 16, 0, 0, ChalkType.Binary()),
        new("uniqueidentifier", 36, 36, 16, 0, 0, ChalkType.Uuid()),
        new("date", 40, 40, 3, 10, 0, ChalkType.Date()),
        new("time", 41, 41, 5, 16, 7, ChalkType.Time()),
        new("datetime2", 42, 42, 8, 27, 7, ChalkType.Timestamp(6)),
        new("datetimeoffset", 43, 43, 10, 34, 7, ChalkType.TimestampTz(6)),
        new("tinyint", 48, 48, 1, 3, 0, TinyInt),
        new("smallint", 52, 52, 2, 5, 0, ChalkType.Int16()),
        new("int", 56, 56, 4, 10, 0, ChalkType.Int32()),
        new("real", 59, 59, 4, 24, 0, ChalkType.Float32()),
        new("datetime", 61, 61, 8, 23, 3, ChalkType.Timestamp(6)),
        new("float", 62, 62, 8, 53, 0, ChalkType.Float64()),
        new("sql_variant", 98, 98, 8016, 0, 0, ChalkType.String()),
        new("bit", 104, 104, 1, 1, 0, ChalkType.Bool()),
        new("decimal", 106, 106, 17, 38, 38, ChalkType.Decimal(38, 0)),
        new("numeric", 108, 108, 17, 38, 38, ChalkType.Decimal(38, 0)),
        new("bigint", 127, 127, 8, 19, 0, ChalkType.Int64()),
        new("varbinary", 165, 165, 8000, 0, 0, ChalkType.Binary()),
        new("varchar", 167, 167, 8000, 0, 0, ChalkType.String()),
        new("binary", 173, 173, 8000, 0, 0, ChalkType.Binary()),
        new("char", 175, 175, 8000, 0, 0, ChalkType.String()),
        new("nvarchar", 231, 231, 8000, 0, 0, ChalkType.String()),
        new("sysname", 231, 256, 256, 0, 0, ChalkType.String()),
    ];

    private static readonly Dictionary<string, SystemType> ByName = All.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<int, SystemType> ByUserId = All.ToDictionary(t => t.UserId);

    /// <summary>The type of this name, in any case; null when there is none here.</summary>
    public static SystemType? Named(string name) => ByName.GetValueOrDefault(name);

    /// <summary>The type of this number; null when there is none here.</summary>
    public static SystemType? Numbered(int userId) => ByUserId.GetValueOrDefault(userId);

    /// <summary>The type written as <c>nvarchar(60)</c>, <c>numeric(25,0)</c> or <c>int</c>.</summary>
    public static SystemType Of(string written)
    {
        var open = written.IndexOf('(', StringComparison.Ordinal);
        var named = ByName[open < 0 ? written : written[..open]];
        if (open < 0)
        {
            return named;
        }

        var sizes = written[(open + 1)..^1].Split(',').Select(n => n == "max" ? -1 : int.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        return named.Name is "decimal" or "numeric"
            ? named with
            {
                Length = Bytes(sizes[0]),
                Precision = (byte)sizes[0],
                Scale = (byte)sizes[1],
                Type = ChalkType.Decimal(sizes[0], sizes[1]),
            }
            : named with { Length = (short)(named.Name is "nchar" or "nvarchar" && sizes[0] > 0 ? 2 * sizes[0] : sizes[0]) };
    }

    /// <summary>The type a column of the host's is sent as, with the sizes it is sent at.</summary>
    public static SystemType Of(ChalkType type)
    {
        var sent = SqlServerType.Of(type);
        return ByName[sent.Name] with { Length = sent.System.Length, Precision = (byte)sent.Precision, Scale = (byte)(sent.Scale ?? 0) };
    }

    private static short Bytes(int precision) => precision switch { <= 9 => 5, <= 19 => 9, <= 28 => 13, _ => 17 };
}
