using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// EF Core's translation of expressions, with <c>Math.Max</c>, <c>Math.Min</c> and <c>EF.Functions.Greatest</c>
/// and <c>Least</c> as ChalkQL's <c>GREATEST</c> and <c>LEAST</c> (design 83 §3.5), which EF Core asks the
/// provider for rather than a method translator; and one timestamp minus another as the interval between them.
/// </summary>
internal sealed class ChalkSqlTranslatingExpressionVisitor(
    RelationalSqlTranslatingExpressionVisitorDependencies dependencies,
    QueryCompilationContext queryCompilationContext,
    QueryableMethodTranslatingExpressionVisitor queryableMethodTranslatingExpressionVisitor)
    : RelationalSqlTranslatingExpressionVisitor(dependencies, queryCompilationContext, queryableMethodTranslatingExpressionVisitor)
{
    /// <summary>
    /// One timestamp minus another, typed as the <c>TimeSpan</c> it is (F313 (f)). EF Core types the difference as
    /// its operands, a <c>DateTime</c>, so it read a <c>TIMESTAMP</c> where it wanted a <c>TimeSpan</c>; the
    /// SQL generator writes it as ChalkQL's interval, <c>(a - b) DAY TO SECOND</c>.
    /// </summary>
    protected override Expression VisitBinary(BinaryExpression binaryExpression)
    {
        var translated = base.VisitBinary(binaryExpression);
        if (translated is SqlBinaryExpression { OperatorType: ExpressionType.Subtract } difference
            && IsTimeSpan(binaryExpression.Type)
            && IsTimestamp(difference.Left.Type)
            && IsTimestamp(difference.Right.Type))
        {
            var mapping = Dependencies.TypeMappingSource.FindMapping(typeof(TimeSpan));
            return new SqlBinaryExpression(ExpressionType.Subtract, difference.Left, difference.Right, typeof(TimeSpan), mapping);
        }

        return translated;

        static bool IsTimeSpan(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(TimeSpan);

        static bool IsTimestamp(Type type) => (Nullable.GetUnderlyingType(type) ?? type) is var t && (t == typeof(DateTime) || t == typeof(DateTimeOffset));
    }

    public override SqlExpression? GenerateGreatest(IReadOnlyList<SqlExpression> expressions, Type resultType) =>
        Extremum("GREATEST", expressions, resultType);

    public override SqlExpression? GenerateLeast(IReadOnlyList<SqlExpression> expressions, Type resultType) =>
        Extremum("LEAST", expressions, resultType);

    /// <summary>
    /// The call over operands of one type mapping. NULL only when every operand is, as ChalkQL's GREATEST and
    /// LEAST pass over a NULL, so no single operand makes it NULL.
    /// </summary>
    private SqlExpression Extremum(string name, IReadOnlyList<SqlExpression> expressions, Type resultType)
    {
        var sql = Dependencies.SqlExpressionFactory;
        var mapping = ExpressionExtensions.InferTypeMapping([.. expressions]);
        return sql.Function(
            name,
            expressions.Select(e => sql.ApplyTypeMapping(e, mapping)),
            nullable: true,
            argumentsPropagateNullability: expressions.Select(_ => false),
            resultType,
            mapping);
    }
}

internal sealed class ChalkSqlTranslatingExpressionVisitorFactory(RelationalSqlTranslatingExpressionVisitorDependencies dependencies)
    : IRelationalSqlTranslatingExpressionVisitorFactory
{
    public RelationalSqlTranslatingExpressionVisitor Create(
        QueryCompilationContext queryCompilationContext, QueryableMethodTranslatingExpressionVisitor queryableMethodTranslatingExpressionVisitor) =>
        new ChalkSqlTranslatingExpressionVisitor(dependencies, queryCompilationContext, queryableMethodTranslatingExpressionVisitor);
}
