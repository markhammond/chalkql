using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// The SQL EF Core writes, as ChalkQL reads it (design 83 §3.2). EF Core's relational writer already
/// fits: quoted identifiers, <c>@name</c> parameters, <c>OFFSET … FETCH</c>. What changes:
/// <list type="bullet">
/// <item><c>CROSS APPLY</c> and <c>OUTER APPLY</c> become <c>CROSS JOIN LATERAL</c> and
/// <c>LEFT JOIN LATERAL … ON TRUE</c>, under the default conformance (decision h).</item>
/// <item>String concatenation is <c>||</c>, and <c>%</c> is <c>MOD(a, b)</c>.</item>
/// <item><c>POSITION</c>, <c>EXTRACT</c> and a temporal <c>FLOOR</c> are written in their standard
/// forms, <c>POSITION(x IN s)</c>, <c>EXTRACT(YEAR FROM t)</c> and <c>FLOOR(t TO DAY)</c>.</item>
/// </list>
/// </summary>
internal sealed class ChalkQuerySqlGenerator(QuerySqlGeneratorDependencies dependencies) : QuerySqlGenerator(dependencies)
{
    protected override Expression VisitCrossApply(CrossApplyExpression crossApplyExpression)
    {
        Sql.Append("CROSS JOIN LATERAL ");
        Visit(crossApplyExpression.Table);
        return crossApplyExpression;
    }

    protected override Expression VisitOuterApply(OuterApplyExpression outerApplyExpression)
    {
        Sql.Append("LEFT JOIN LATERAL ");
        Visit(outerApplyExpression.Table);
        Sql.Append(" ON TRUE");
        return outerApplyExpression;
    }

    protected override string GetOperator(SqlBinaryExpression binaryExpression) =>
        binaryExpression.OperatorType == ExpressionType.Add && binaryExpression.Type == typeof(string)
            ? " || "
            : base.GetOperator(binaryExpression);

    protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
    {
        if (sqlBinaryExpression.OperatorType != ExpressionType.Modulo)
        {
            return base.VisitSqlBinary(sqlBinaryExpression);
        }

        Sql.Append("MOD(");
        Visit(sqlBinaryExpression.Left);
        Sql.Append(", ");
        Visit(sqlBinaryExpression.Right);
        Sql.Append(")");
        return sqlBinaryExpression;
    }

    protected override Expression VisitSqlFunction(SqlFunctionExpression sqlFunctionExpression)
    {
        if (sqlFunctionExpression is { IsBuiltIn: true, Instance: null, Arguments: [var first, var second] })
        {
            switch (sqlFunctionExpression.Name)
            {
                case ChalkFunctions.Position:
                    return Infix(sqlFunctionExpression, first, " IN ", second);
                case ChalkFunctions.Extract when first is SqlFragmentExpression:
                    return Infix(sqlFunctionExpression, first, " FROM ", second);
                case ChalkFunctions.Floor or ChalkFunctions.Ceil when second is SqlFragmentExpression:
                    return Infix(sqlFunctionExpression, first, " TO ", second);
            }
        }

        return base.VisitSqlFunction(sqlFunctionExpression);
    }

    /// <summary>Refused where EF Core gets this far: ChalkQL has no statement that changes data.</summary>
    protected override Expression VisitDelete(DeleteExpression deleteExpression) => throw new NotSupportedException(Refusals.NoWrites);

    /// <summary>Refused where EF Core gets this far: ChalkQL has no statement that changes data.</summary>
    protected override Expression VisitUpdate(UpdateExpression updateExpression) => throw new NotSupportedException(Refusals.NoWrites);

    private SqlFunctionExpression Infix(SqlFunctionExpression function, SqlExpression left, string word, SqlExpression right)
    {
        Sql.Append(function.Name).Append("(");
        Visit(left);
        Sql.Append(word);
        Visit(right);
        Sql.Append(")");
        return function;
    }
}

internal sealed class ChalkQuerySqlGeneratorFactory(QuerySqlGeneratorDependencies dependencies) : IQuerySqlGeneratorFactory
{
    public QuerySqlGenerator Create() => new ChalkQuerySqlGenerator(dependencies);
}
