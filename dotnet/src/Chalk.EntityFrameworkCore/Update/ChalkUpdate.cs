using Microsoft.EntityFrameworkCore.Update;

namespace Chalk.EntityFrameworkCore.Update;

/// <summary>EF Core's writer of changes, which ChalkQL never reaches: <see cref="ChalkModificationCommandBatchFactory"/> refuses first.</summary>
internal sealed class ChalkUpdateSqlGenerator(UpdateSqlGeneratorDependencies dependencies) : UpdateSqlGenerator(dependencies);

/// <summary>Refuses a batch of changes (design 83 §3.6): ChalkQL has no statements that change data.</summary>
internal sealed class ChalkModificationCommandBatchFactory : IModificationCommandBatchFactory
{
    public ModificationCommandBatch Create() => throw Refusals.SaveChanges();
}
