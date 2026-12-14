using Chalk.EntityFrameworkCore;
using Chalk.EntityFrameworkCore.Migrations;
using Chalk.EntityFrameworkCore.Query;
using Chalk.EntityFrameworkCore.Storage;
using Chalk.EntityFrameworkCore.Update;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

// Beside EF Core's own AddEntityFrameworkSqlServer and the like.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>The ChalkQL provider's services, for a host that builds EF Core's internal service provider itself.</summary>
public static class ChalkServiceCollectionExtensions
{
    /// <summary>
    /// Adds the ChalkQL provider's services. <c>UseChalk</c> does this itself; call it only where the host
    /// gives EF Core its own service provider, with <c>UseInternalServiceProvider</c>.
    /// </summary>
    public static IServiceCollection AddEntityFrameworkChalk(this IServiceCollection serviceCollection)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);
        new EntityFrameworkRelationalServicesBuilder(serviceCollection)
            .TryAdd<LoggingDefinitions, ChalkLoggingDefinitions>()
            .TryAdd<IDatabaseProvider, DatabaseProvider<ChalkOptionsExtension>>()
            .TryAdd<IDatabase, ChalkDatabase>()
            .TryAdd<IProviderConventionSetBuilder, ChalkConventionSetBuilder>()
            .TryAdd<IModelValidator, ChalkModelValidator>()
            .TryAdd<IRelationalTypeMappingSource, ChalkTypeMappingSource>()
            .TryAdd<ISqlGenerationHelper, ChalkSqlGenerationHelper>()
            .TryAdd<IRelationalConnection, ChalkRelationalConnection>()
            .TryAdd<IRelationalDatabaseCreator, ChalkDatabaseCreator>()
            .TryAdd<IModificationCommandBatchFactory, ChalkModificationCommandBatchFactory>()
            .TryAdd<IUpdateSqlGenerator, ChalkUpdateSqlGenerator>()
            .TryAdd<IMigrationsSqlGenerator, ChalkMigrationsSqlGenerator>()
            .TryAdd<IHistoryRepository, ChalkHistoryRepository>()
            .TryAdd<IQuerySqlGeneratorFactory, ChalkQuerySqlGeneratorFactory>()
            .TryAdd<IRelationalParameterBasedSqlProcessorFactory, ChalkParameterBasedSqlProcessorFactory>()
            .TryAdd<IQueryableMethodTranslatingExpressionVisitorFactory, ChalkQueryableMethodTranslatingExpressionVisitorFactory>()
            .TryAdd<IRelationalSqlTranslatingExpressionVisitorFactory, ChalkSqlTranslatingExpressionVisitorFactory>()
            .TryAdd<IMethodCallTranslatorProvider, ChalkMethodCallTranslatorProvider>()
            .TryAdd<IMemberTranslatorProvider, ChalkMemberTranslatorProvider>()
            .TryAdd<IInterceptor, ChalkTotalOrderingInterceptor>()
            .TryAddProviderSpecificServices(services => services.TryAddSingleton<ChalkReportedStatements, ChalkReportedStatements>())
            .TryAddCoreServices();
        return serviceCollection;
    }
}
