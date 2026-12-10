using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace Chalk.EntityFrameworkCore.Storage;

/// <summary>
/// The database as EF Core saves to it (design 83 §3.6): <c>SaveChanges</c> with changes pending is
/// refused, and with none it returns 0, which is true.
/// </summary>
internal sealed class ChalkDatabase(DatabaseDependencies dependencies, RelationalDatabaseDependencies relationalDependencies)
    : RelationalDatabase(dependencies, relationalDependencies)
{
    public override int SaveChanges(IList<IUpdateEntry> entries) =>
        entries.Count == 0 ? 0 : throw Refusals.SaveChanges();

    public override Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default) =>
        entries.Count == 0 ? Task.FromResult(0) : Task.FromException<int>(Refusals.SaveChanges());
}
