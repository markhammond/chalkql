using System.Globalization;
using Chalk.Client;
using Chalk.Data;
using Chalk.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.EntityFrameworkCore;

/// <summary>
/// The ChalkQL provider's options (design 83 §3.1): the data source its connections come from, or a
/// connection the host made, and the context the connections carry (§3.8).
/// </summary>
/// <remarks>
/// The data source and the context are not part of EF Core's service provider, so every context and
/// every principal shares one: a <c>DbContext</c> made per request, with that principal's context,
/// costs no service provider of its own.
/// </remarks>
public class ChalkOptionsExtension : RelationalOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>Options with nothing set: <c>UseChalk</c> sets them.</summary>
    public ChalkOptionsExtension()
    {
    }

    /// <summary>A copy of <paramref name="copyFrom"/>, for EF Core's immutable options.</summary>
    protected ChalkOptionsExtension(ChalkOptionsExtension copyFrom)
        : base(copyFrom)
    {
        DataSource = copyFrom.DataSource;
        Context = copyFrom.Context;
        PreparedFor = copyFrom.PreparedFor;
        ExactRounding = copyFrom.ExactRounding;
    }

    /// <summary>The data source the connections come from, or null where the host gave a connection.</summary>
    public virtual ChalkDataSource? DataSource { get; private set; }

    /// <summary>The context each connection carries (<see cref="ChalkConnection.Context"/>), or null to leave it.</summary>
    public virtual RequestContext? Context { get; private set; }

    /// <summary>What each statement is prepared for (<see cref="ChalkConnection.PreparedFor"/>), or null for the default.</summary>
    public virtual RequestContext? PreparedFor { get; private set; }

    /// <summary>
    /// Whether a double's or a float's rounding to a number of digits answers as .NET 11's <c>Math.Round</c> does,
    /// on its exact value (<c>UseChalkExactRounding</c>, D388). On by default.
    /// </summary>
    public virtual bool ExactRounding { get; private set; } = true;

    /// <summary>
    /// Whether <see cref="ExactRounding"/> changes anything: on, on a runtime whose <c>Math.Round</c> scales the
    /// value by a power of ten (.NET 10 and earlier). On one that rounds exactly it has nothing to do.
    /// </summary>
    public virtual bool ExactRoundingInEffect => ExactRounding && !ChalkMath.RuntimeRoundsExactly;

    /// <inheritdoc />
    public override DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <summary>These options, with connections from <paramref name="dataSource"/>.</summary>
    public virtual ChalkOptionsExtension WithDataSource(ChalkDataSource dataSource)
    {
        var clone = (ChalkOptionsExtension)Clone();
        clone.DataSource = dataSource;
        return clone;
    }

    /// <summary>These options, with each connection carrying <paramref name="context"/>.</summary>
    public virtual ChalkOptionsExtension WithContext(RequestContext? context)
    {
        var clone = (ChalkOptionsExtension)Clone();
        clone.Context = context;
        return clone;
    }

    /// <summary>These options, with each statement prepared for <paramref name="preparedFor"/>.</summary>
    public virtual ChalkOptionsExtension WithPreparedFor(RequestContext? preparedFor)
    {
        var clone = (ChalkOptionsExtension)Clone();
        clone.PreparedFor = preparedFor;
        return clone;
    }

    /// <summary>These options, with <see cref="ExactRounding"/> as <paramref name="exactRounding"/> says.</summary>
    public virtual ChalkOptionsExtension WithExactRounding(bool exactRounding)
    {
        var clone = (ChalkOptionsExtension)Clone();
        clone.ExactRounding = exactRounding;
        return clone;
    }

    /// <inheritdoc />
    public override void ApplyServices(IServiceCollection services)
    {
        // Ahead of the provider's own, which EF Core's would otherwise take the place of.
        if (ExactRoundingInEffect)
        {
            ChalkExactRounding.AddServices(services);
        }

        services.AddEntityFrameworkChalk();
    }

    /// <summary>
    /// Refuses, before any query, what cannot work (D379): no data source or connection, and a list sent
    /// as one array parameter, which ChalkQL does not bind (decision g).
    /// </summary>
    public override void Validate(IDbContextOptions options)
    {
        base.Validate(options);
        if (DataSource is null && Connection is null)
        {
            throw Refusals.NoDataSource();
        }

        if (ParameterizedCollectionMode == ParameterTranslationMode.Parameter)
        {
            throw Refusals.ArrayParameters();
        }
    }

    /// <inheritdoc />
    protected override RelationalOptionsExtension Clone() => new ChalkOptionsExtension(this);

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : RelationalExtensionInfo(extension)
    {
        private new ChalkOptionsExtension Extension => (ChalkOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => true;

        public override string LogFragment =>
            Extension.DataSource?.Name is { } name
                ? string.Create(CultureInfo.InvariantCulture, $"using ChalkQL data source '{name}' ")
                : "using ChalkQL ";

        // Exact rounding changes how a query is read, so a context with it and one without do not share cached
        // queries; where it changes nothing, they do.
        public override int GetServiceProviderHashCode() => Extension.ExactRoundingInEffect ? 1 : 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo info && info.Extension.ExactRoundingInEffect == Extension.ExactRoundingInEffect;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["ChalkQL:" + nameof(ChalkDbContextOptionsBuilderExtensions.UseChalk)] = "1";
            debugInfo["ChalkQL:" + nameof(ChalkDbContextOptionsBuilderExtensions.UseChalkExactRounding)] =
                Extension.ExactRoundingInEffect ? "1" : "0";
        }
    }
}
