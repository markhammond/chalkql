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
/// <item><c>&amp;</c>, <c>|</c>, <c>^</c> and <c>~</c> over whole numbers, and so <c>Enum.HasFlag</c>, are
/// <c>BITAND</c>, <c>BITOR</c>, <c>BITXOR</c> and <c>BITNOT</c>.</item>
/// <item>String concatenation is <c>||</c>, <c>%</c> is <c>MOD(a, b)</c>, and one timestamp minus another is
/// <c>(a - b) DAY TO SECOND</c>.</item>
/// <item><c>POSITION</c>, <c>EXTRACT</c> and a temporal <c>FLOOR</c> are written in their standard
/// forms, <c>POSITION(x IN s)</c>, <c>EXTRACT(YEAR FROM t)</c> and <c>FLOOR(t TO DAY)</c>.</item>
/// <item>An <c>APPLY</c> over a bare table is an ordinary join, since a table reads nothing of the row beside
/// it and ChalkQL's <c>LATERAL</c> takes a sub-query.</item>
/// <item>A NULL is written with its type, <c>CAST(NULL AS VARCHAR)</c>: ChalkQL has no type for a bare one.</item>
/// <item>SQL Server's <c>ORDER BY (SELECT 1)</c>, which EF Core writes where it needs an order and has none, is
/// left out: ChalkQL numbers rows and fetches them without one.</item>
/// </list>
/// </summary>
internal sealed class ChalkQuerySqlGenerator(QuerySqlGeneratorDependencies dependencies) : QuerySqlGenerator(dependencies)
{
    protected override Expression VisitCrossApply(CrossApplyExpression crossApplyExpression)
    {
        Sql.Append(crossApplyExpression.Table is TableExpression ? "CROSS JOIN " : "CROSS JOIN LATERAL ");
        Visit(crossApplyExpression.Table);
        return crossApplyExpression;
    }

    protected override Expression VisitOuterApply(OuterApplyExpression outerApplyExpression)
    {
        Sql.Append(outerApplyExpression.Table is TableExpression ? "LEFT JOIN " : "LEFT JOIN LATERAL ");
        Visit(outerApplyExpression.Table);
        Sql.Append(" ON TRUE");
        return outerApplyExpression;
    }

    protected override Expression VisitSqlConstant(SqlConstantExpression sqlConstantExpression)
    {
        if (sqlConstantExpression is { Value: null, TypeMapping.StoreType: { Length: > 0 } storeType })
        {
            Sql.Append("CAST(NULL AS ").Append(storeType).Append(")");
            return sqlConstantExpression;
        }

        return base.VisitSqlConstant(sqlConstantExpression);
    }

    protected override Expression VisitRowNumber(RowNumberExpression rowNumberExpression)
    {
        var orderings = Ordered(rowNumberExpression.Orderings);
        Sql.Append("ROW_NUMBER() OVER(");
        if (rowNumberExpression.Partitions.Count > 0)
        {
            Sql.Append("PARTITION BY ");
            List(rowNumberExpression.Partitions);
            if (orderings.Count > 0)
            {
                Sql.Append(" ");
            }
        }

        if (orderings.Count > 0)
        {
            Sql.Append("ORDER BY ");
            List(orderings);
        }

        Sql.Append(")");
        return rowNumberExpression;
    }

    protected override void GenerateOrderings(SelectExpression selectExpression)
    {
        var orderings = Ordered(selectExpression.Orderings);
        if (selectExpression is { Limit: null, Offset: null })
        {
            orderings.RemoveAll(o => o.Expression is SqlConstantExpression or SqlParameterExpression);
        }

        if (orderings.Count > 0)
        {
            Sql.AppendLine().Append("ORDER BY ");
            List(orderings);
        }
    }

    /// <summary>The orderings that order something: SQL Server's <c>(SELECT 1)</c> is not one.</summary>
    private static List<OrderingExpression> Ordered(IReadOnlyList<OrderingExpression> orderings) =>
        orderings.Where(o => o.Expression is not SqlFragmentExpression { Sql: "(SELECT 1)" }).ToList();

    private void List<T>(IReadOnlyList<T> items)
        where T : Expression
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                Sql.Append(", ");
            }

            Visit(items[i]);
        }
    }

    protected override string GetOperator(SqlBinaryExpression binaryExpression) =>
        binaryExpression.OperatorType == ExpressionType.Add && binaryExpression.Type == typeof(string)
            ? " || "
            : base.GetOperator(binaryExpression);

    protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
    {
        // One timestamp minus another is the interval between them, written as SQL writes one.
        if (sqlBinaryExpression is { OperatorType: ExpressionType.Subtract, TypeMapping.ClrType: var clr }
            && clr == typeof(TimeSpan)
            && sqlBinaryExpression.Left.TypeMapping?.ClrType is var left
            && (left == typeof(DateTime) || left == typeof(DateTimeOffset)))
        {
            Sql.Append("(");
            Visit(sqlBinaryExpression.Left);
            Sql.Append(" - ");
            Visit(sqlBinaryExpression.Right);
            Sql.Append(") DAY TO SECOND");
            return sqlBinaryExpression;
        }

        // Over booleans, EF Core's own & and | are AND and OR.
        var function = sqlBinaryExpression.OperatorType switch
        {
            ExpressionType.Modulo => "MOD(",
            ExpressionType.And when !IsBoolean(sqlBinaryExpression) => "BITAND(",
            ExpressionType.Or when !IsBoolean(sqlBinaryExpression) => "BITOR(",
            ExpressionType.ExclusiveOr when !IsBoolean(sqlBinaryExpression) => "BITXOR(",
            _ => null,
        };
        if (function is null)
        {
            return base.VisitSqlBinary(sqlBinaryExpression);
        }

        Sql.Append(function);
        Visit(sqlBinaryExpression.Left);
        Sql.Append(", ");
        Visit(sqlBinaryExpression.Right);
        Sql.Append(")");
        return sqlBinaryExpression;
    }

    protected override Expression VisitSqlUnary(SqlUnaryExpression sqlUnaryExpression)
    {
        if (sqlUnaryExpression.OperatorType is not (ExpressionType.OnesComplement or ExpressionType.Not) || IsBoolean(sqlUnaryExpression))
        {
            return base.VisitSqlUnary(sqlUnaryExpression);
        }

        Sql.Append("BITNOT(");
        Visit(sqlUnaryExpression.Operand);
        Sql.Append(")");
        return sqlUnaryExpression;
    }

    private static bool IsBoolean(SqlExpression expression) =>
        (Nullable.GetUnderlyingType(expression.Type) ?? expression.Type) == typeof(bool);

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
