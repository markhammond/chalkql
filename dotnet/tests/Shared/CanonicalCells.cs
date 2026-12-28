using System.Globalization;

namespace Chalk.Tests.Shared;

/// <summary>
/// One cell as text, the same however it was read: through the ODBC driver on Windows, where the Excel corpus
/// is recorded, or as Arrow from the endpoint, where it is replayed. Rows compare as these strings.
/// </summary>
internal static class CanonicalCells
{
    /// <summary>The kinds a value is written by.</summary>
    public enum Kind
    {
        Text,
        Integer,
        Decimal,
        Floating,
        Boolean,
        Date,
        Time,
        Timestamp,
        Binary,
    }

    public static string? Of(object? value, Kind kind) => value switch
    {
        null or DBNull => null,
        _ => kind switch
        {
            Kind.Integer => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            // A decimal's trailing zeros are its scale, which a driver may or may not keep: compared without them.
            Kind.Decimal => Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("G29", CultureInfo.InvariantCulture),
            Kind.Floating => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
            Kind.Boolean => Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? "true" : "false",
            Kind.Date => value switch
            {
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTime t => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeOffset o => o.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                _ => Text(value),
            },
            Kind.Time => value switch
            {
                TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                TimeSpan s => TimeOnly.FromTimeSpan(s).ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                _ => Text(value),
            },
            Kind.Timestamp => value switch
            {
                DateTime t => t.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                DateTimeOffset o => o.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                _ => Text(value),
            },
            Kind.Binary => value is byte[] bytes ? Convert.ToBase64String(bytes) : Text(value),
            _ => Text(value),
        },
    };

    private static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
}
