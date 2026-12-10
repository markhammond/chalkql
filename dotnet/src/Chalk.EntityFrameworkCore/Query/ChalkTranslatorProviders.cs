using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>EF Core's relational translators, and ChalkQL's built-ins beside them (design 83 §3.5).</summary>
internal sealed class ChalkMethodCallTranslatorProvider : RelationalMethodCallTranslatorProvider
{
    public ChalkMethodCallTranslatorProvider(RelationalMethodCallTranslatorProviderDependencies dependencies)
        : base(dependencies)
    {
        var functions = new ChalkFunctions(dependencies.SqlExpressionFactory, dependencies.RelationalTypeMappingSource);
        AddTranslators(
        [
            new ChalkStringMethodTranslator(functions),
            new ChalkMathTranslator(functions),
            new ChalkDateTimeMethodTranslator(functions),
        ]);
    }
}

/// <summary>EF Core's relational member translators, and ChalkQL's beside them (design 83 §3.5).</summary>
internal sealed class ChalkMemberTranslatorProvider : RelationalMemberTranslatorProvider
{
    public ChalkMemberTranslatorProvider(RelationalMemberTranslatorProviderDependencies dependencies, IRelationalTypeMappingSource types)
        : base(dependencies)
    {
        var functions = new ChalkFunctions(dependencies.SqlExpressionFactory, types);
        AddTranslators(
        [
            new ChalkStringMemberTranslator(functions),
            new ChalkDateTimeMemberTranslator(functions),
        ]);
    }
}
