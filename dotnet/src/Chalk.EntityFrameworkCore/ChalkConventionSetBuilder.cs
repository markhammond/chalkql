using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace Chalk.EntityFrameworkCore;

/// <summary>EF Core's relational conventions, unchanged: tables, columns and keys as any relational provider names them.</summary>
internal sealed class ChalkConventionSetBuilder(
    ProviderConventionSetBuilderDependencies dependencies, RelationalConventionSetBuilderDependencies relationalDependencies)
    : RelationalConventionSetBuilder(dependencies, relationalDependencies);
