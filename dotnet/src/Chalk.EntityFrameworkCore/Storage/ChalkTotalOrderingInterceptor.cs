using System.Collections.Concurrent;
using System.Data.Common;
using Chalk.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Chalk.EntityFrameworkCore.Storage;

/// <summary>
/// Raises <see cref="ChalkEventId.NotTotallyOrderedWarning"/> in EF Core's own logging once a query's
/// command has run, from what ChalkQL's planner said of its statement (<see cref="ChalkCommand.TotalOrdering"/>,
/// design 86, D385). Nothing when the data source does not ask, which is the default. The query logger is
/// the context's, found when a command has run: EF Core's loggers depend on its interceptors, so one cannot
/// be given to an interceptor as it is made.
/// </summary>
internal sealed class ChalkTotalOrderingInterceptor(ChalkReportedStatements reported) : DbCommandInterceptor
{
    public override DbDataReader ReaderExecuted(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        try
        {
            Check(command, eventData);
        }
        catch
        {
            result.Dispose();
            throw;
        }

        return result;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        try
        {
            Check(command, eventData);
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return result;
    }

    private void Check(DbCommand command, CommandExecutedEventData eventData)
    {
        if (command is not ChalkCommand { TotalOrdering: { IsTotal: false } ordering }
            || eventData.Context?.GetService<IDiagnosticsLogger<DbLoggerCategory.Query>>() is not { } logger)
        {
            return;
        }

        // Once per statement when it is logged, as EF Core's own query warnings are once per query; on every
        // execution when it is configured to throw, so a query never passes because another ran first.
        if (ChalkLoggerExtensions.NotTotallyOrdered(logger).WarningBehavior == WarningBehavior.Throw
            || reported.First(command.CommandText))
        {
            logger.NotTotallyOrderedWarning(ordering);
        }
    }
}

/// <summary>
/// The statements <see cref="ChalkTotalOrderingInterceptor"/> has reported, by their text, for one EF Core
/// service provider: one per set of context options, as EF Core's compiled queries are. Bounded: past
/// <see cref="Capacity"/> it starts again, so a statement may be reported once more.
/// </summary>
internal sealed class ChalkReportedStatements
{
    public const int Capacity = 1024;

    private readonly ConcurrentDictionary<string, byte> _texts = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="text"/> is reported here for the first time.</summary>
    public bool First(string text)
    {
        if (_texts.Count >= Capacity)
        {
            _texts.Clear();
        }

        return _texts.TryAdd(text, 0);
    }
}
