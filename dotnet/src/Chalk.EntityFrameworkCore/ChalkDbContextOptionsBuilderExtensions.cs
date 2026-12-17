using System.Data.Common;
using Chalk.Client;
using Chalk.Data;
using Chalk.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

// EF Core's providers put their UseX beside UseSqlServer and UseSqlite, so it is found where a host
// already looks.
namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// <c>UseChalk</c>: a read-only EF Core provider over a ChalkQL data source (design 83 level 2, D379).
/// </summary>
/// <remarks>
/// Queries do not track by default (decision i): a context that wants identities resolved asks for
/// tracking after <c>UseChalk</c>, with <c>UseQueryTrackingBehavior</c>.
/// </remarks>
public static class ChalkDbContextOptionsBuilderExtensions
{
    /// <summary>Reads through ChalkQL, each command on a connection from <paramref name="dataSource"/>.</summary>
    public static DbContextOptionsBuilder UseChalk(this DbContextOptionsBuilder optionsBuilder, ChalkDataSource dataSource) =>
        UseChalk(optionsBuilder, dataSource, configure: null);

    /// <summary>Reads through ChalkQL, each command on a connection from <paramref name="dataSource"/>.</summary>
    public static DbContextOptionsBuilder UseChalk(
        this DbContextOptionsBuilder optionsBuilder, ChalkDataSource dataSource, Action<ChalkDbContextOptionsBuilder>? configure)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(dataSource);
        return Apply(optionsBuilder, Extension(optionsBuilder).WithDataSource(dataSource), configure);
    }

    /// <summary>
    /// Reads through ChalkQL on <paramref name="connection"/>, a <see cref="ChalkConnection"/> the host made
    /// and owns, with whatever context it carries.
    /// </summary>
    public static DbContextOptionsBuilder UseChalk(this DbContextOptionsBuilder optionsBuilder, DbConnection connection) =>
        UseChalk(optionsBuilder, connection, configure: null);

    /// <summary>
    /// Reads through ChalkQL on <paramref name="connection"/>, a <see cref="ChalkConnection"/> the host made
    /// and owns, with whatever context it carries.
    /// </summary>
    public static DbContextOptionsBuilder UseChalk(
        this DbContextOptionsBuilder optionsBuilder, DbConnection connection, Action<ChalkDbContextOptionsBuilder>? configure)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(connection);
        if (connection is not ChalkConnection)
        {
            throw Refusals.NotAChalkConnection(connection.GetType());
        }

        return Apply(optionsBuilder, (ChalkOptionsExtension)Extension(optionsBuilder).WithConnection(connection), configure);
    }

    /// <summary>Reads through ChalkQL, each command on a connection from <paramref name="dataSource"/>.</summary>
    public static DbContextOptionsBuilder<TContext> UseChalk<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, ChalkDataSource dataSource)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseChalk((DbContextOptionsBuilder)optionsBuilder, dataSource, configure: null);

    /// <summary>Reads through ChalkQL, each command on a connection from <paramref name="dataSource"/>.</summary>
    public static DbContextOptionsBuilder<TContext> UseChalk<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, ChalkDataSource dataSource, Action<ChalkDbContextOptionsBuilder>? configure)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseChalk((DbContextOptionsBuilder)optionsBuilder, dataSource, configure);

    /// <summary>Reads through ChalkQL on <paramref name="connection"/>, a <see cref="ChalkConnection"/>.</summary>
    public static DbContextOptionsBuilder<TContext> UseChalk<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, DbConnection connection)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseChalk((DbContextOptionsBuilder)optionsBuilder, connection, configure: null);

    /// <summary>Reads through ChalkQL on <paramref name="connection"/>, a <see cref="ChalkConnection"/>.</summary>
    public static DbContextOptionsBuilder<TContext> UseChalk<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, DbConnection connection, Action<ChalkDbContextOptionsBuilder>? configure)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseChalk((DbContextOptionsBuilder)optionsBuilder, connection, configure);

    /// <summary>
    /// Whether a double's or a float's rounding to a number of digits in a query, <c>Math.Round(x, 2)</c> and the
    /// like, answers as .NET 11's <c>Math.Round</c> does, on its exact value, on .NET 10 and earlier too (D388). On
    /// by default: <c>UseChalk</c> needs no call to have it, and <c>UseChalkExactRounding(false)</c> turns it off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// .NET 10 and earlier scale the value by a power of ten and round the product, which answers otherwise for a
    /// value just off a decimal boundary: <c>Math.Round(655.925, 2, MidpointRounding.AwayFromZero)</c> is 655.93
    /// there, where the double is 655.92499999999995… and rounds to 655.92. With exact rounding the query answers
    /// as <see cref="ChalkMath.Round(double, int, MidpointRounding)"/> does, wherever it is computed: in ChalkQL,
    /// as <c>ROUND</c> or <c>TRUNCATE</c>; in C# on the client; and for a value with no column in it, as each
    /// command runs. Without it, such a rounding is not translated, and C# computes it with the runtime's own
    /// <c>Math.Round</c>, or a filter that needs it is refused.
    /// </para>
    /// <para>
    /// On a runtime that rounds exactly, .NET 11 and later, this does nothing: <c>Math.Round</c> already answers
    /// as ChalkQL does, and is translated as it stands.
    /// </para>
    /// </remarks>
    public static DbContextOptionsBuilder UseChalkExactRounding(this DbContextOptionsBuilder optionsBuilder) =>
        UseChalkExactRounding(optionsBuilder, enabled: true);

    /// <inheritdoc cref="UseChalkExactRounding(DbContextOptionsBuilder)" />
    public static DbContextOptionsBuilder UseChalkExactRounding(this DbContextOptionsBuilder optionsBuilder, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        if (ChalkMath.RuntimeRoundsExactly)
        {
            return optionsBuilder;
        }

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(
            Extension(optionsBuilder).WithExactRounding(enabled));
        return optionsBuilder;
    }

    /// <inheritdoc cref="UseChalkExactRounding(DbContextOptionsBuilder)" />
    public static DbContextOptionsBuilder<TContext> UseChalkExactRounding<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder)
        where TContext : DbContext =>
        UseChalkExactRounding(optionsBuilder, enabled: true);

    /// <inheritdoc cref="UseChalkExactRounding(DbContextOptionsBuilder)" />
    public static DbContextOptionsBuilder<TContext> UseChalkExactRounding<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder, bool enabled)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseChalkExactRounding((DbContextOptionsBuilder)optionsBuilder, enabled);

    private static ChalkOptionsExtension Extension(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.Options.FindExtension<ChalkOptionsExtension>() ?? new ChalkOptionsExtension();

    private static DbContextOptionsBuilder Apply(
        DbContextOptionsBuilder optionsBuilder, ChalkOptionsExtension extension, Action<ChalkDbContextOptionsBuilder>? configure)
    {
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension);
        optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        configure?.Invoke(new ChalkDbContextOptionsBuilder(optionsBuilder));
        return optionsBuilder;
    }
}
