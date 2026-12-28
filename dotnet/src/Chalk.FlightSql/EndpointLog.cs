using System.Net;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql;

/// <summary>
/// What the endpoint logs, under <c>Chalk.FlightSql</c>. A statement's text only redacted, a failure by
/// its code and correlation id, and never a connection key, a bearer, a ticket or a handle. Each method
/// is generated, and costs nothing when its level is off.
/// </summary>
internal static partial class EndpointLog
{
    public const string Category = "Chalk.FlightSql";

    [LoggerMessage(EventId = 1, Level = LogLevel.Error,
        Message = "a call failed with {Code}; the caller was given correlation id {Correlation}")]
    public static partial void Withheld(ILogger logger, string code, Guid correlation, Exception failure);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error,
        Message = "a call failed inside the endpoint; the caller was given correlation id {Correlation}")]
    public static partial void Internal(ILogger logger, Guid correlation, Exception failure);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug,
        Message = "{Call} for subject {Subject}: {Sql}")]
    public static partial void Statement(ILogger logger, string call, string subject, string sql);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information,
        Message = "{Call} refused for {Address}: {Reason}")]
    public static partial void CallRefused(ILogger logger, string call, IPAddress? address, string reason);

    /// <summary>A table the listing leaves out for a caller, by the code of the refusal: never its message.</summary>
    [LoggerMessage(EventId = 6, Level = LogLevel.Debug,
        Message = "{Schema}.{Table} is not listed for this caller: {Reason}")]
    public static partial void TableNotListed(ILogger logger, string schema, string table, string reason);
}
