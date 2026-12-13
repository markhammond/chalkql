using System.Diagnostics.Metrics;
using Chalk.Client;
using Microsoft.Extensions.Logging;

namespace Chalk.Data;

/// <summary>
/// What the provider logs, through the engine's <c>LoggerFactory</c> under <c>Chalk.Data</c> (D380): by
/// code and digest, never a message, since a message can name tables, columns and principals. Each
/// method is generated, and costs nothing when its level is off.
/// </summary>
internal static partial class DataLog
{
    public const string Category = "Chalk.Data";

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
        Message = "prepared {Digest:x16} for a command, missing the statement cache")]
    public static partial void Prepared(ILogger logger, ulong digest);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug,
        Message = "prepared {Digest:x16} again for a command: the statement the cache held was stale")]
    public static partial void PreparedAgain(ILogger logger, ulong digest);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
        Message = "a command ran past its CommandTimeout of {Seconds}s and was cancelled")]
    public static partial void TimedOut(ILogger logger, int seconds);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information,
        Message = "a command was refused: {Code}, SQLSTATE {SqlState}")]
    public static partial void Refused(ILogger logger, string? code, string? sqlState);

    /// <summary>
    /// A statement prepared under <c>TotalOrderingPolicy.Report</c> that is not totally ordered (design 86,
    /// D385): each reason by its kind and operator, which are SQL's words, never by its columns, which are
    /// the host's.
    /// </summary>
    [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
        Message = "statement {Digest:x16} is not totally ordered: {Reasons}")]
    public static partial void NotTotallyOrdered(ILogger logger, ulong digest, string reasons);
}

/// <summary>The provider's metrics, on ChalkQL's meter (D380): the statement cache's use, and timeouts.</summary>
internal static class DataMetrics
{
    private static readonly Meter Meter = new(ChalkTelemetry.Name);

    public static readonly Counter<long> CacheHits = Meter.CreateCounter<long>(
        "chalkql.statement_cache.hits", unit: "{statement}", description: "Commands that found their statement prepared.");

    public static readonly Counter<long> CacheMisses = Meter.CreateCounter<long>(
        "chalkql.statement_cache.misses", unit: "{statement}", description: "Commands that prepared their statement.");

    public static readonly Counter<long> CacheEvictions = Meter.CreateCounter<long>(
        "chalkql.statement_cache.evictions", unit: "{statement}", description: "Statements dropped to make room.");

    public static readonly Counter<long> Timeouts = Meter.CreateCounter<long>(
        "chalkql.command.timeouts", unit: "{command}", description: "Commands cancelled past their CommandTimeout.");
}
