using Chalk.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Chalk.EntityFrameworkCore;

/// <summary>The ChalkQL provider's own options, beside EF Core's relational ones (design 83 §3.1, §3.8).</summary>
/// <param name="optionsBuilder">The context's options.</param>
public class ChalkDbContextOptionsBuilder(DbContextOptionsBuilder optionsBuilder)
    : RelationalDbContextOptionsBuilder<ChalkDbContextOptionsBuilder, ChalkOptionsExtension>(optionsBuilder)
{
    /// <summary>
    /// The principal's context, which each connection carries (D379, decision j): a host makes a
    /// <c>DbContext</c> per request, with that request's context.
    /// </summary>
    public virtual ChalkDbContextOptionsBuilder Context(RequestContext? context) => WithOption(e => e.WithContext(context));

    /// <summary>What each statement is prepared for: by default the context's shape, so principals share a plan.</summary>
    public virtual ChalkDbContextOptionsBuilder PreparedFor(RequestContext? preparedFor) =>
        WithOption(e => e.WithPreparedFor(preparedFor));
}
