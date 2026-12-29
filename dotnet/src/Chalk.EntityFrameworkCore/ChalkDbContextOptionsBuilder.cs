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

    /// <summary>
    /// What each statement is prepared for: by default what the data source's
    /// <see cref="ChalkDataSourceOptions.CanonicalContext"/> says, which is the principal's context itself.
    /// </summary>
    public virtual ChalkDbContextOptionsBuilder PreparedFor(RequestContext? preparedFor) =>
        WithOption(e => e.WithPreparedFor(preparedFor));

    /// <summary>
    /// How a list parameter is sent: one parameter per element, EF Core's default, or constants (decision g).
    /// <see cref="ParameterTranslationMode.Parameter"/>, a list as one array parameter, is refused here, as
    /// it is configured, since ChalkQL binds no array parameter.
    /// </summary>
    public override ChalkDbContextOptionsBuilder UseParameterizedCollectionMode(ParameterTranslationMode parameterizedCollectionMode) =>
        parameterizedCollectionMode == ParameterTranslationMode.Parameter
            ? throw Refusals.ArrayParameters()
            : base.UseParameterizedCollectionMode(parameterizedCollectionMode);

    /// <summary>Refused as it is configured: ChalkQL binds no array parameter (decision g).</summary>
    [Obsolete("Use UseParameterizedCollectionMode instead.")]
    public override ChalkDbContextOptionsBuilder TranslateParameterizedCollectionsToParameters() => throw Refusals.ArrayParameters();
}
