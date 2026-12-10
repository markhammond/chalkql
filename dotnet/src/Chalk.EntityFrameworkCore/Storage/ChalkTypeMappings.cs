using System.Globalization;
using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Storage;

// One type mapping per ChalkQL type (design 83 §3.4). Each sets the DbType that declares its ChalkQL
// type on the parameter (ChalkParameter's declared types, D379 decision c), and writes its literals as
// ChalkQL reads them (§3.2): TRUE and FALSE, DATE '…', TIMESTAMP '…', a DOUBLE with its exponent.

/// <summary>How ChalkQL writes a literal of each type it has no EF Core default for.</summary>
internal static class ChalkLiterals
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Bool(object value) => (bool)value ? "TRUE" : "FALSE";

    /// <summary>A DOUBLE: with an exponent, since <c>1.5</c> alone is a DECIMAL.</summary>
    public static string Double(double value) =>
        double.IsFinite(value)
            ? value.ToString("R", Invariant) is var text && text.Contains('E', StringComparison.Ordinal) ? text : text + "E0"
            : $"CAST('{(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity")}' AS DOUBLE)";

    public static string Date(DateOnly value) => $"DATE '{value.ToString("yyyy-MM-dd", Invariant)}'";

    public static string Time(TimeOnly value) => $"TIME '{Fraction(value.ToString("HH:mm:ss.FFFFFFF", Invariant))}'";

    public static string Timestamp(DateTime value) =>
        $"TIMESTAMP '{Fraction(value.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", Invariant))}'";

    /// <summary>An instant, written as its wall clock in UTC: text with no zone is read as UTC (the guide's "Dates and times as text").</summary>
    public static string Instant(DateTime utc, string storeType) =>
        $"CAST('{Fraction(utc.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", Invariant))}' AS {storeType})";

    public static string Interval(TimeSpan value)
    {
        var magnitude = value.Duration();
        var text = string.Create(
            Invariant, $"{magnitude.Days} {magnitude.Hours:00}:{magnitude.Minutes:00}:{magnitude.Seconds:00}.{magnitude.Ticks % TimeSpan.TicksPerSecond:0000000}");
        return $"INTERVAL {(value < TimeSpan.Zero ? "-" : string.Empty)}'{text}' DAY(9) TO SECOND(7)";
    }

    public static string Binary(byte[] value) => $"X'{Convert.ToHexString(value)}'";

    private static string Fraction(string text) => text.TrimEnd('.');
}

internal sealed class ChalkBoolTypeMapping : BoolTypeMapping
{
    public ChalkBoolTypeMapping()
        : base("BOOLEAN", System.Data.DbType.Boolean)
    {
    }

    private ChalkBoolTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkBoolTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) => ChalkLiterals.Bool(value);
}

internal sealed class ChalkDoubleTypeMapping : DoubleTypeMapping
{
    public ChalkDoubleTypeMapping()
        : base("DOUBLE", System.Data.DbType.Double)
    {
    }

    private ChalkDoubleTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkDoubleTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) => ChalkLiterals.Double(Convert.ToDouble(value, CultureInfo.InvariantCulture));
}

internal sealed class ChalkFloatTypeMapping : FloatTypeMapping
{
    public ChalkFloatTypeMapping()
        : base("REAL", System.Data.DbType.Single)
    {
    }

    private ChalkFloatTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkFloatTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) =>
        $"CAST({ChalkLiterals.Double(Convert.ToDouble(value, CultureInfo.InvariantCulture))} AS REAL)";
}

internal sealed class ChalkDateOnlyTypeMapping : DateOnlyTypeMapping
{
    public ChalkDateOnlyTypeMapping()
        : base("DATE", System.Data.DbType.Date)
    {
    }

    private ChalkDateOnlyTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkDateOnlyTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) => ChalkLiterals.Date((DateOnly)value);
}

internal sealed class ChalkTimeOnlyTypeMapping : TimeOnlyTypeMapping
{
    public ChalkTimeOnlyTypeMapping()
        : base("TIME(6)", System.Data.DbType.Time)
    {
    }

    private ChalkTimeOnlyTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkTimeOnlyTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) => ChalkLiterals.Time((TimeOnly)value);
}

/// <summary>
/// A <c>DateTime</c>: a wall clock in a <c>TIMESTAMP</c> column, or an instant in a
/// <c>TIMESTAMP WITH TIME ZONE</c> one (design 83 §3.4), whichever its column is.
/// </summary>
internal sealed class ChalkDateTimeTypeMapping : DateTimeTypeMapping
{
    public ChalkDateTimeTypeMapping(string storeType, bool instant)
        : base(storeType, instant ? System.Data.DbType.DateTimeOffset : System.Data.DbType.DateTime2)
    {
    }

    private ChalkDateTimeTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <summary>Whether the column holds an instant, a <c>TIMESTAMP WITH TIME ZONE</c>.</summary>
    public bool Instant => DbType == System.Data.DbType.DateTimeOffset;

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkDateTimeTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) =>
        Instant
            ? ChalkLiterals.Instant(DateTime.SpecifyKind((DateTime)value, DateTimeKind.Utc), StoreType)
            : ChalkLiterals.Timestamp((DateTime)value);
}

internal sealed class ChalkDateTimeOffsetTypeMapping : DateTimeOffsetTypeMapping
{
    public ChalkDateTimeOffsetTypeMapping(string storeType)
        : base(storeType, System.Data.DbType.DateTimeOffset)
    {
    }

    private ChalkDateTimeOffsetTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkDateTimeOffsetTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) =>
        ChalkLiterals.Instant(((DateTimeOffset)value).UtcDateTime, StoreType);
}

internal sealed class ChalkTimeSpanTypeMapping : TimeSpanTypeMapping
{
    public ChalkTimeSpanTypeMapping()
        : base("INTERVAL DAY TO SECOND", dbType: null)
    {
    }

    private ChalkTimeSpanTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkTimeSpanTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) => ChalkLiterals.Interval((TimeSpan)value);
}

internal sealed class ChalkGuidTypeMapping : GuidTypeMapping
{
    public ChalkGuidTypeMapping()
        : base("UUID", System.Data.DbType.Guid)
    {
    }

    private ChalkGuidTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkGuidTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) =>
        $"CAST('{((Guid)value).ToString("D", CultureInfo.InvariantCulture)}' AS UUID)";
}

internal sealed class ChalkByteArrayTypeMapping : ByteArrayTypeMapping
{
    public ChalkByteArrayTypeMapping()
        : base("VARBINARY", System.Data.DbType.Binary, size: null)
    {
    }

    private ChalkByteArrayTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) => new ChalkByteArrayTypeMapping(parameters);

    protected override string GenerateNonNullSqlLiteral(object value) => ChalkLiterals.Binary((byte[])value);
}
