using Chalk.Client;
using Chalk.Data;
using Chalk.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.EntityFrameworkCore.Specification.Tests;

/// <summary>Where a run's Northwind rows are: in process, or in SQLite behind ChalkQL's ADO.NET source.</summary>
public enum NorthwindStorage
{
    InProcess,
    Sqlite,
}

/// <summary>
/// Northwind over ChalkQL: one engine for each storage, over one planner for the run. The data is in the tables from
/// the start, so the store seeds nothing; the provider is read-only and could not.
/// </summary>
public sealed class ChalkNorthwindTestStore(ChalkDataSource dataSource)
    : RelationalTestStore("Northwind", shared: true, dataSource.CreateConnection())
{
    private static readonly Lazy<Task<PlannerProcess>> Planner = new(StartPlannerAsync);

    private static readonly Lazy<Task<ChalkDataSource>> InProcess =
        new(() => StartAsync("northwind", NorthwindTables.Build("northwind")));

    private static readonly Lazy<Task<ChalkDataSource>> Sqlite =
        new(() => StartAsync("northwind-sqlite", NorthwindSqlite.Build("northwind")));

    /// <summary>The data source over the storage's one engine.</summary>
    public ChalkDataSource DataSource => dataSource;

    /// <summary>A store with its own connection over the storage's one engine.</summary>
    public static ChalkNorthwindTestStore Create(NorthwindStorage storage) =>
        new((storage == NorthwindStorage.Sqlite ? Sqlite : InProcess).Value.GetAwaiter().GetResult());

    /// <summary>
    /// The provider, configured as EF Core's own providers configure their suites: one query per statement, as the
    /// suites' expected SQL assumes, and tracking, EF Core's default, which the suites' identity resolution and
    /// cycles assume and the ChalkQL provider turns off by default.
    /// </summary>
    public override DbContextOptionsBuilder AddProviderOptions(DbContextOptionsBuilder builder)
        => builder
            .UseChalk(
                dataSource,
                chalk => chalk
                    .UseQuerySplittingBehavior(QuerySplittingBehavior.SingleQuery)
                    // Two runs of 24 suites in parallel: a statement that takes seconds alone can wait
                    // past the default thirty for its turn.
                    .CommandTimeout(300))
            .UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);

    protected override Task InitializeAsync(
        Func<DbContext> createContext, Func<DbContext, Task>? seed, Func<DbContext, Task>? clean)
        => Task.CompletedTask;

    private static readonly System.Collections.Concurrent.ConcurrentBag<ChalkEngine> Engines = [];

    /// <summary>The run's one planner, disposed at exit after the engines over it.</summary>
    private static async Task<PlannerProcess> StartPlannerAsync()
    {
        var planner = await PlannerProcess.StartAsync();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var engine in Engines)
            {
                engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            planner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        };
        return planner;
    }

    private static async Task<ChalkDataSource> StartAsync(string contextId, ISourceRuntime source)
    {
        var planner = await Planner.Value;
        var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = contextId,
            Sources = [source],
            Planner = planner.CreatePlanner(),
        });
        Engines.Add(engine);
        return engine.AsDataSource();
    }
}

/// <summary>Makes a <see cref="ChalkNorthwindTestStore"/> over one storage for each fixture.</summary>
public sealed class ChalkNorthwindTestStoreFactory(NorthwindStorage storage) : RelationalTestStoreFactory
{
    public static ChalkNorthwindTestStoreFactory InProcess { get; } = new(NorthwindStorage.InProcess);

    public static ChalkNorthwindTestStoreFactory Sqlite { get; } = new(NorthwindStorage.Sqlite);

    public override TestStore Create(string storeName) => ChalkNorthwindTestStore.Create(storage);

    public override TestStore GetOrCreate(string storeName) => ChalkNorthwindTestStore.Create(storage);

    public override IServiceCollection AddProviderServices(IServiceCollection serviceCollection)
        => serviceCollection.AddEntityFrameworkChalk();
}
