using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// EF Core's LINQ translation, with <c>ExecuteUpdate</c> and <c>ExecuteDelete</c> refused as the query is
/// translated (design 83 §3.6), before anything is sent.
/// </summary>
internal sealed class ChalkQueryableMethodTranslatingExpressionVisitor : RelationalQueryableMethodTranslatingExpressionVisitor
{
    public ChalkQueryableMethodTranslatingExpressionVisitor(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
        RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
        RelationalQueryCompilationContext queryCompilationContext)
        : base(dependencies, relationalDependencies, queryCompilationContext)
    {
    }

    private ChalkQueryableMethodTranslatingExpressionVisitor(ChalkQueryableMethodTranslatingExpressionVisitor parentVisitor)
        : base(parentVisitor)
    {
    }

    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor() =>
        new ChalkQueryableMethodTranslatingExpressionVisitor(this);

    protected override DeleteExpression? TranslateExecuteDelete(ShapedQueryExpression source)
    {
        AddTranslationErrorDetails(Refusals.NoWrites);
        return null;
    }

    protected override UpdateExpression? TranslateExecuteUpdate(ShapedQueryExpression source, IReadOnlyList<ExecuteUpdateSetter> setters)
    {
        AddTranslationErrorDetails(Refusals.NoWrites);
        return null;
    }
}

internal sealed class ChalkQueryableMethodTranslatingExpressionVisitorFactory(
    QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
    RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies)
    : IQueryableMethodTranslatingExpressionVisitorFactory
{
    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext queryCompilationContext) =>
        new ChalkQueryableMethodTranslatingExpressionVisitor(
            dependencies, relationalDependencies, (RelationalQueryCompilationContext)queryCompilationContext);
}
