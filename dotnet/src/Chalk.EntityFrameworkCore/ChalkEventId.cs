using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Chalk.EntityFrameworkCore;

/// <summary>
/// The ChalkQL provider's own events, beside EF Core's <see cref="CoreEventId"/> and
/// <see cref="RelationalEventId"/>, in the range EF Core keeps for providers. Each reaches <c>LogTo</c>
/// and a logger factory as EF Core's own do, and <c>ConfigureWarnings</c> can log, ignore or throw it.
/// </summary>
public static class ChalkEventId
{
    private enum Id
    {
        NotTotallyOrderedWarning = CoreEventId.ProviderBaseId,
    }

    /// <summary>
    /// A query whose statement ChalkQL's planner found not totally ordered, when the data source prepares
    /// with <c>TotalOrderingPolicy.Report</c> (design 86, D385): its rows, or the order they come in, can
    /// differ from one run to the next, even under the same plan. The message names each reason by its
    /// kind and operator, as <c>UnorderedRowLimit at LIMIT</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Logged once per statement, as EF Core logs its own query warnings once per query. Configured to
    /// throw, it throws on every execution, after the statement has run, so a query never passes because
    /// another ran first; to refuse such statements before they run, prepare with
    /// <c>TotalOrderingPolicy.Require</c> instead.
    /// </para>
    /// <para>
    /// EF Core's own <see cref="CoreEventId.FirstWithoutOrderByAndFilterWarning"/> and
    /// <see cref="CoreEventId.RowLimitingOperationWithoutOrderByWarning"/> judge a LINQ query's shape. This
    /// judges the statement against what each source declares, so it also names a first row taken with a
    /// filter, a first row per parent and an <c>OrderBy</c> whose keys tie, and says nothing where a key
    /// or a declared order already decides the rows.
    /// </para>
    /// <para>This event is in the <see cref="DbLoggerCategory.Query"/> category.</para>
    /// </remarks>
    public static readonly EventId NotTotallyOrderedWarning =
        new((int)Id.NotTotallyOrderedWarning, DbLoggerCategory.Query.Name + "." + Id.NotTotallyOrderedWarning);
}
