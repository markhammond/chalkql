using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Storage;

/// <summary>
/// ChalkQL's database as EF Core would create it (design 83 §3.6): it always exists, since its tables
/// are its sources' own, and <c>EnsureCreated</c>, <c>EnsureDeleted</c>, <c>Create</c> and <c>Delete</c> are
/// refused.
/// </summary>
internal sealed class ChalkDatabaseCreator(RelationalDatabaseCreatorDependencies dependencies)
    : RelationalDatabaseCreator(dependencies)
{
    public override bool Exists() => true;

    public override Task<bool> ExistsAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    public override bool HasTables() => true;

    public override Task<bool> HasTablesAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    public override void Create() => throw Refusals.Schema("create");

    public override Task CreateAsync(CancellationToken cancellationToken = default) => Task.FromException(Refusals.Schema("create"));

    public override void Delete() => throw Refusals.Schema("delete");

    public override Task DeleteAsync(CancellationToken cancellationToken = default) => Task.FromException(Refusals.Schema("delete"));

    public override bool EnsureCreated() => throw Refusals.Schema("create");

    public override Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<bool>(Refusals.Schema("create"));

    public override bool EnsureDeleted() => throw Refusals.Schema("delete");

    public override Task<bool> EnsureDeletedAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<bool>(Refusals.Schema("delete"));

    public override void CreateTables() => throw Refusals.Schema("create");

    public override Task CreateTablesAsync(CancellationToken cancellationToken = default) => Task.FromException(Refusals.Schema("create"));
}
