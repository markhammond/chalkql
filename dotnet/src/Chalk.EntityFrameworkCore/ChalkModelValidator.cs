using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Chalk.EntityFrameworkCore;

/// <summary>
/// EF Core's relational checks of a model, and the provider's (design 83 §3.4): a list or JSON property is
/// refused when the model is built, naming it, since the first build maps neither.
/// </summary>
internal sealed class ChalkModelValidator(ModelValidatorDependencies dependencies, RelationalModelValidatorDependencies relationalDependencies)
    : RelationalModelValidator(dependencies, relationalDependencies)
{
    public override void Validate(IModel model, IDiagnosticsLogger<DbLoggerCategory.Model.Validation> logger)
    {
        foreach (var entityType in model.GetEntityTypes())
        {
            if (entityType.IsMappedToJson())
            {
                throw new NotSupportedException(
                    $"'{entityType.DisplayName()}' is mapped to JSON, which the ChalkQL provider does not map in this "
                    + "build. Map its properties as columns.");
            }

            foreach (var property in entityType.GetDeclaredProperties().Where(p => p.IsPrimitiveCollection))
            {
                throw new NotSupportedException(
                    $"'{entityType.DisplayName()}.{property.Name}' is a list, which the ChalkQL provider does not map "
                    + "to a column in this build. Read it with FromSql and ChalkQL's own LIST, or leave it out of the model.");
            }
        }

        base.Validate(model, logger);
    }
}
