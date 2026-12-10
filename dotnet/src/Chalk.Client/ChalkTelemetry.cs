using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Reflection;
using Chalk.Sources;

namespace Chalk.Client;

/// <summary>
/// ChalkQL's traces and metrics, for OpenTelemetry or any listener (D380): a span for each prepare and
/// each execution, and the duration and row-count metrics OpenTelemetry's database conventions name.
/// </summary>
/// <remarks>
/// <para>
/// Register <see cref="Name"/> as both an activity source and a meter: with OpenTelemetry,
/// <c>.AddSource(ChalkTelemetry.Name)</c> and <c>.AddMeter(ChalkTelemetry.Name)</c>.
/// </para>
/// <para>
/// A span carries <c>db.system.name</c> (<c>chalkql</c>), <c>db.operation.name</c> (<c>PREPARE</c> or
/// <c>EXECUTE</c>), the plan's digest, the rows an execution returned and scanned and, where it failed,
/// <c>error.type</c> (the code) and <c>db.response.status_code</c> (the SQLSTATE). Its query text is
/// ChalkQL's redacted SQL, which holds no value, and only where the engine's
/// <see cref="RedactionOptions.IncludeRedactedSql"/> is on: with redaction off, a span carries no text.
/// </para>
/// <para>
/// Nothing is made when nobody listens: a prepare and an execution check once whether anyone does, and
/// otherwise take no timestamp, start no span and record nothing.
/// </para>
/// </remarks>
public static class ChalkTelemetry
{
    /// <summary>The name of ChalkQL's activity source and of its meter.</summary>
    public const string Name = "ChalkQL";

    internal const string Prepare = "PREPARE";
    internal const string Execute = "EXECUTE";

    internal static readonly string Version =
        typeof(ChalkTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? string.Empty;

    internal static readonly ActivitySource Source = new(Name, Version);

    internal static readonly Meter Meter = new(Name, Version);

    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "db.client.operation.duration", unit: "s", description: "How long a prepare or an execution took.");

    private static readonly Histogram<long> ReturnedRows = Meter.CreateHistogram<long>(
        "db.client.response.returned_rows", unit: "{row}", description: "The rows an execution returned.");

    /// <summary>
    /// Whether anyone listens, for a span or for either metric: read once per prepare and per execution, which
    /// take their instrumented path only where it is true, so a host that listens to nothing pays one check and
    /// nothing else (D380).
    /// </summary>
    internal static bool Listening => Source.HasListeners() || Duration.Enabled || ReturnedRows.Enabled;

    /// <summary>A span for an operation, or null when nobody listens.</summary>
    internal static Activity? Start(string operation, ulong digest = 0, string? queryText = null)
    {
        var activity = Source.StartActivity(operation, ActivityKind.Client);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("db.system.name", "chalkql");
        activity.SetTag("db.operation.name", operation);
        if (digest != 0)
        {
            activity.SetTag("chalkql.plan.digest", digest.ToString("x16", CultureInfo.InvariantCulture));
        }

        if (queryText is not null)
        {
            activity.SetTag("db.query.text", queryText);
        }

        return activity;
    }

    /// <summary>A prepare that succeeded: its plan and redacted text on the span, its duration measured.</summary>
    internal static void Prepared(Activity? activity, long started, ulong digest, string? queryText)
    {
        if (activity is not null)
        {
            activity.SetTag("chalkql.plan.digest", digest.ToString("x16", CultureInfo.InvariantCulture));
            if (queryText is not null)
            {
                activity.SetTag("db.query.text", queryText);
            }
        }

        Measure(Prepare, started, failure: null);
    }

    /// <summary>An execution's end: its rows on the span, its duration and rows measured.</summary>
    internal static void Executed(Activity? activity, long started, ExecutionStats stats, Exception? failure)
    {
        if (activity is not null)
        {
            activity.SetTag("db.response.returned_rows", stats.RowsProduced);
            activity.SetTag("chalkql.rows_scanned", stats.RowsScanned);
            if (failure is not null)
            {
                Tag(activity, failure);
            }
        }

        Measure(Execute, started, failure);
        if (failure is null && ReturnedRows.Enabled)
        {
            var tags = new TagList { { "db.system.name", "chalkql" }, { "db.operation.name", Execute } };
            ReturnedRows.Record(stats.RowsProduced, tags);
        }
    }

    /// <summary>An operation that failed: the span marked, its duration measured with the failure's type.</summary>
    internal static void Failed(Activity? activity, string operation, long started, Exception failure)
    {
        if (activity is not null)
        {
            Tag(activity, failure);
        }

        Measure(operation, started, failure);
    }

    private static void Tag(Activity activity, Exception failure)
    {
        activity.SetStatus(ActivityStatusCode.Error);
        activity.SetTag("error.type", ErrorType(failure));
        if (failure is DbException { SqlState: { Length: > 0 } state })
        {
            activity.SetTag("db.response.status_code", state);
        }
    }

    private static void Measure(string operation, long started, Exception? failure)
    {
        if (!Duration.Enabled)
        {
            return;
        }

        var tags = new TagList { { "db.system.name", "chalkql" }, { "db.operation.name", operation } };
        if (failure is not null)
        {
            tags.Add("error.type", ErrorType(failure));
        }

        Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
    }

    /// <summary>A failure's code where ChalkQL raised it, its type otherwise; never its message.</summary>
    private static string ErrorType(Exception failure) => failure switch
    {
        ChalkException { Code: { } code } => code,
        ContextRequiredException e => e.Code,
        PlanningCancelledException e => e.Code,
        _ => failure.GetType().FullName ?? failure.GetType().Name,
    };
}
