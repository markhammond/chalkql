using Chalk.Client;
using Chalk.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// The principal per request, on a <c>DbContext</c> already made (design 83 §12.4, D382): as a pooled
/// context is, whose options cannot vary per request.
/// </summary>
public static class ChalkDatabaseFacadeExtensions
{
    /// <summary>
    /// Sets the principal's context for this request: every command after it carries it. A pooled context
    /// forgets it when it goes back to its pool, so each request sets its own.
    /// </summary>
    public static void SetChalkContext(this DatabaseFacade database, RequestContext? context) =>
        Connection(database).SetContext(context);

    /// <summary>
    /// Sets what this request's statements are prepared for: by default what the data source's
    /// <see cref="ChalkDataSourceOptions.CanonicalContext"/> says, which is the principal's context itself. A
    /// pooled context forgets it when it goes back to its pool.
    /// </summary>
    public static void SetChalkPreparedFor(this DatabaseFacade database, RequestContext? preparedFor) =>
        Connection(database).SetPreparedFor(preparedFor);

    private static ChalkRelationalConnection Connection(DatabaseFacade database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.GetService<IRelationalConnection>() as ChalkRelationalConnection
            ?? throw new InvalidOperationException(
                "SetChalkContext needs a DbContext configured with UseChalk; this one uses another provider.");
    }
}
