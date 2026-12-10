using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Chalk.EntityFrameworkCore.Migrations;

/// <summary>Refuses migrations (design 83 §3.6): ChalkQL's tables are its sources' own.</summary>
internal sealed class ChalkMigrationsSqlGenerator(MigrationsSqlGeneratorDependencies dependencies) : MigrationsSqlGenerator(dependencies)
{
    public override IReadOnlyList<MigrationCommand> Generate(
        IReadOnlyList<MigrationOperation> operations, IModel? model = null, MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default) =>
        throw Refusals.Migrations();
}

/// <summary>Refuses migrations (design 83 §3.6): there is no history to keep, since nothing is migrated.</summary>
internal sealed class ChalkHistoryRepository(HistoryRepositoryDependencies dependencies) : HistoryRepository(dependencies)
{
    public override LockReleaseBehavior LockReleaseBehavior => throw Refusals.Migrations();

    protected override string ExistsSql => throw Refusals.Migrations();

    public override IMigrationsDatabaseLock AcquireDatabaseLock() => throw Refusals.Migrations();

    public override Task<IMigrationsDatabaseLock> AcquireDatabaseLockAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<IMigrationsDatabaseLock>(Refusals.Migrations());

    public override bool Exists() => throw Refusals.Migrations();

    public override Task<bool> ExistsAsync(CancellationToken cancellationToken = default) => Task.FromException<bool>(Refusals.Migrations());

    public override string GetBeginIfExistsScript(string migrationId) => throw Refusals.Migrations();

    public override string GetBeginIfNotExistsScript(string migrationId) => throw Refusals.Migrations();

    public override string GetCreateIfNotExistsScript() => throw Refusals.Migrations();

    public override string GetEndIfScript() => throw Refusals.Migrations();

    protected override bool InterpretExistsResult(object? value) => throw Refusals.Migrations();
}
