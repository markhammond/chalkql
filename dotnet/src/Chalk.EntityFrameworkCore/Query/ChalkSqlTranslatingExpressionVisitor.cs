using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// EF Core's translation of expressions, with <c>Math.Max</c>, <c>Math.Min</c> and <c>EF.Functions.Greatest</c>
/// and <c>Least</c> as ChalkQL's <c>GREATEST</c> and <c>LEAST</c> (design 83 §3.5), which EF Core asks the
/// provider for rather than a method translator; one timestamp minus another as the interval between them; and
/// C#'s conversion of a number with a fraction to an integer, which truncates, as ChalkQL's <c>TRUNCATE</c> under
/// the cast.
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

    /// <summary>
    /// C#'s explicit conversion of a decimal, a double or a float to an integer type drops the fraction:
    /// <c>(int)1.5m</c> is 1 and <c>(int)-1.5</c> is -1. ChalkQL's cast to an integer rounds (D388), so the
    /// conversion is written <c>CAST(TRUNCATE(x) AS …)</c>, which answers as C# does (F350).
    /// </summary>
    protected override Expression VisitUnary(UnaryExpression unaryExpression)
    {
        if (unaryExpression.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
            && IsInteger(unaryExpression.Type)
            && IsFractional(unaryExpression.Operand.Type)
            && Visit(unaryExpression.Operand) is SqlExpression operand)
        {
            var sql = Dependencies.SqlExpressionFactory;
            var truncated = IsWhole(operand)
                ? operand
                : sql.Function(
                    "TRUNCATE",
                    [operand],
                    nullable: true,
                    argumentsPropagateNullability: [true],
                    operand.Type,
                    operand.TypeMapping);
            return sql.Convert(
                truncated, unaryExpression.Type, Dependencies.TypeMappingSource.FindMapping(unaryExpression.Type));
        }

        return base.VisitUnary(unaryExpression);

        // A rounding to no digits leaves no fraction for the cast to treat its own way.
        static bool IsWhole(SqlExpression operand) =>
            operand is SqlFunctionExpression { Name: ChalkFunctions.Floor or ChalkFunctions.Ceil }
                or SqlFunctionExpression { Name: "ROUND" or "TRUNCATE", Arguments.Count: 1 }
                or SqlFunctionExpression { Name: "ROUND" or "TRUNCATE", Arguments: [_, SqlConstantExpression { Value: 0 }] };

        static bool IsInteger(Type type) =>
            (Nullable.GetUnderlyingType(type) ?? type) is var t
            && (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(sbyte)
                || t == typeof(byte) || t == typeof(ushort) || t == typeof(uint) || t == typeof(ulong));

        static bool IsFractional(Type type) =>
            (Nullable.GetUnderlyingType(type) ?? type) is var t
            && (t == typeof(decimal) || t == typeof(double) || t == typeof(float));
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
