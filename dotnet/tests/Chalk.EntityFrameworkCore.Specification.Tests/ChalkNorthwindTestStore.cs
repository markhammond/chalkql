using Chalk.Client;
using Chalk.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.EntityFrameworkCore.Specification.Tests;

/// <summary>
/// Northwind over ChalkQL: one engine and planner for the run, over <see cref="NorthwindTables"/>. The data is in
/// the tables from the start, so the store seeds nothing; the provider is read-only and could not.
/// </summary>
public sealed class ChalkNorthwindTestStore(ChalkDataSource dataSource)
    : RelationalTestStore("Northwind", shared: true, dataSource.CreateConnection())
{
    private static readonly Lazy<Task<ChalkDataSource>> Northwind = new(StartAsync);

    /// <summary>The data source over the run's one engine.</summary>
    public ChalkDataSource DataSource => dataSource;

    /// <summary>A store with its own connection over the run's one engine.</summary>
    public static ChalkNorthwindTestStore Create() => new(Northwind.Value.GetAwaiter().GetResult());

    /// <summary>
    /// The provider, configured as EF Core's own providers configure their suites: one query per statement, as the
    /// suites' expected SQL assumes, and tracking, EF Core's default, which the suites' identity resolution and
    /// cycles assume and the ChalkQL provider turns off by default.
    /// </summary>
    public override DbContextOptionsBuilder AddProviderOptions(DbContextOptionsBuilder builder)
        => builder
            .UseChalk(dataSource, chalk => chalk.UseQuerySplittingBehavior(QuerySplittingBehavior.SingleQuery))
            .UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);

    protected override Task InitializeAsync(
        Func<DbContext> createContext, Func<DbContext, Task>? seed, Func<DbContext, Task>? clean)
        => Task.CompletedTask;

    private static async Task<ChalkDataSource> StartAsync()
    {
        var planner = await PlannerProcess.StartAsync();
        var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "northwind",
            Sources = [NorthwindTables.Build("northwind")],
            Planner = planner.CreatePlanner(),
        });
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            planner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        };
        return engine.AsDataSource();
    }
}

/// <summary>Makes a <see cref="ChalkNorthwindTestStore"/> for each fixture.</summary>
public sealed class ChalkNorthwindTestStoreFactory : RelationalTestStoreFactory
{
    public static ChalkNorthwindTestStoreFactory Instance { get; } = new();

    public override TestStore Create(string storeName) => ChalkNorthwindTestStore.Create();

    public override TestStore GetOrCreate(string storeName) => ChalkNorthwindTestStore.Create();

    public override IServiceCollection AddProviderServices(IServiceCollection serviceCollection)
        => serviceCollection.AddEntityFrameworkChalk();
}
