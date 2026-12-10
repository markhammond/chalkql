using System.Data.Common;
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
