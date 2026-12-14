using Chalk.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Chalk.EntityFrameworkCore;

/// <summary>EF Core's relational log messages, and the provider's own (<see cref="ChalkEventId"/>).</summary>
internal sealed class ChalkLoggingDefinitions : RelationalLoggingDefinitions
{
    /// <summary>The definition of <see cref="ChalkEventId.NotTotallyOrderedWarning"/>, made on first use.</summary>
    public EventDefinitionBase? LogNotTotallyOrdered;
}

/// <summary>How the provider logs its own events, as EF Core's providers do theirs.</summary>
internal static class ChalkLoggerExtensions
{
    /// <summary>
    /// Logs <see cref="ChalkEventId.NotTotallyOrderedWarning"/> for <paramref name="ordering"/>: through the
    /// logger factory, to <c>LogTo</c> and to diagnostic listeners, or throws when it is configured to. Each
    /// reason by its kind and operator, which are SQL's words, never by its columns (D380).
    /// </summary>
    public static void NotTotallyOrderedWarning(
        this IDiagnosticsLogger<DbLoggerCategory.Query> diagnostics, TotalOrderingAssessment ordering)
    {
        var definition = NotTotallyOrdered(diagnostics);
        var reasons = string.Join("; ", ordering.Reasons.Select(r => $"{r.Kind} at {r.Operator}"));
        if (diagnostics.ShouldLog(definition))
        {
            definition.Log(diagnostics, reasons);
        }

        if (diagnostics.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            var eventData = new EventData(
                definition, (d, _) => ((EventDefinition<string>)d).GenerateMessage(reasons));
            diagnostics.DispatchEventData(definition, eventData, diagnosticSourceEnabled, simpleLogEnabled);
        }
    }

    /// <summary>The event's definition for <paramref name="logger"/>'s options, made once per set of them.</summary>
    public static EventDefinition<string> NotTotallyOrdered(IDiagnosticsLogger logger)
    {
        var definitions = (ChalkLoggingDefinitions)logger.Definitions;
        if (Volatile.Read(ref definitions.LogNotTotallyOrdered) is EventDefinition<string> made)
        {
            return made;
        }

        var definition = new EventDefinition<string>(
            logger.Options,
            ChalkEventId.NotTotallyOrderedWarning,
            LogLevel.Warning,
            "ChalkEventId.NotTotallyOrderedWarning",
            level => LoggerMessage.Define<string>(
                level,
                ChalkEventId.NotTotallyOrderedWarning,
                "The query is not totally ordered: {Reasons}. Its rows, or the order they come in, can differ "
                + "from one run to the next. Give it an 'OrderBy' that decides every row, or declare the key or "
                + "the order its table has."));
        return (EventDefinition<string>)(
            Interlocked.CompareExchange(ref definitions.LogNotTotallyOrdered, definition, null) ?? definition);
    }
}
