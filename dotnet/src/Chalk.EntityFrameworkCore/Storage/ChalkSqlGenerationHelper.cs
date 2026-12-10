using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Storage;

/// <summary>
/// How EF Core writes ChalkQL (design 83 §3.2): identifiers in double quotes and parameters as
/// <c>@name</c>, as EF Core's relational layer already writes them, and no statement terminator.
/// </summary>
internal sealed class ChalkSqlGenerationHelper(RelationalSqlGenerationHelperDependencies dependencies)
    : RelationalSqlGenerationHelper(dependencies)
{
    public override string StatementTerminator => string.Empty;
}
