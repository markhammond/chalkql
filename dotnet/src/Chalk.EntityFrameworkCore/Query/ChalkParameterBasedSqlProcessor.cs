using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// EF Core's processing of a statement once its parameters' values are known, with a row limit or offset that
/// is an expression written as the number it comes to.
/// </summary>
/// <remarks>
/// ChalkQL reads <c>FETCH</c> and <c>OFFSET</c> as SQL does: a literal or a parameter, never an expression. EF
/// Core writes one when it combines two operators over the same rows: <c>Take(a).Take(b)</c> fetches
/// <c>LEAST(a, b)</c>, and <c>Skip(a).Skip(b)</c> skips <c>a + b</c>. Here, where the parameters' values are at
/// hand, such an expression over literals and parameters is worked out and written as a literal. Reading the
/// values tells EF Core not to cache the statement's SQL, so only a statement that combines limits is written
/// afresh for each execution; every other one is untouched and cached as before.
/// </remarks>
internal sealed class ChalkParameterBasedSqlProcessor(
    RelationalParameterBasedSqlProcessorDependencies dependencies,
    RelationalParameterBasedSqlProcessorParameters parameters)
    : RelationalParameterBasedSqlProcessor(dependencies, parameters)
{
    public override Expression Process(Expression queryExpression, ParametersCacheDecorator parametersDecorator) =>
        new RowLimits(Dependencies.SqlExpressionFactory, parametersDecorator).Visit(base.Process(queryExpression, parametersDecorator));

    private sealed class RowLimits(ISqlExpressionFactory sql, ParametersCacheDecorator parameters) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            var visited = base.VisitExtension(node);
            if (visited is not SelectExpression select)
            {
                return visited;
            }

            var offset = Folded(select.Offset);
            var limit = Folded(select.Limit);
            return ReferenceEquals(offset, select.Offset) && ReferenceEquals(limit, select.Limit)
                ? select
                : select.Update(select.Tables, select.Predicate, select.GroupBy, select.Having, select.Projection, select.Orderings, offset, limit);
        }

        /// <summary>The expression as a literal, if it is one ChalkQL would not read and its value can be worked out.</summary>
        private SqlExpression? Folded(SqlExpression? expression) =>
            expression is null or SqlConstantExpression or SqlParameterExpression || Value(expression) is not { } value
                ? expression
                : sql.Constant(value, expression.Type, expression.TypeMapping);

        private object? Value(SqlExpression expression) => expression switch
        {
            SqlConstantExpression constant => constant.Value,
            SqlParameterExpression parameter => parameters.GetAndDisableCaching().GetValueOrDefault(parameter.Name),
            SqlFunctionExpression { Name: "LEAST" or "GREATEST", Arguments: { } arguments } function
                when Numbers(arguments) is { } numbers => function.Name == "LEAST" ? numbers.Min() : numbers.Max(),
            SqlBinaryExpression { OperatorType: ExpressionType.Add or ExpressionType.Subtract or ExpressionType.Multiply } binary
                when Value(binary.Left) is { } left && Value(binary.Right) is { } right => binary.OperatorType switch
                {
                    ExpressionType.Add => Convert.ToInt64(left) + Convert.ToInt64(right),
                    ExpressionType.Subtract => Convert.ToInt64(left) - Convert.ToInt64(right),
                    _ => Convert.ToInt64(left) * Convert.ToInt64(right),
                },
            _ => null,
        } switch
        {
            // A row count is an INTEGER in EF Core's model, so the literal is too.
            null => null,
            var number => Convert.ToInt32(number),
        };

        /// <summary>Every argument's value, NULLs passed over as LEAST and GREATEST pass over them; null if one is unknown.</summary>
        private List<long>? Numbers(IReadOnlyList<SqlExpression> arguments)
        {
            var numbers = new List<long>(arguments.Count);
            foreach (var argument in arguments)
            {
                if (argument is SqlConstantExpression { Value: null })
                {
                    continue;
                }

                if (Value(argument) is not { } value)
                {
                    return null;
                }

                numbers.Add(Convert.ToInt64(value));
            }

            return numbers.Count > 0 ? numbers : null;
        }
    }
}

internal sealed class ChalkParameterBasedSqlProcessorFactory(RelationalParameterBasedSqlProcessorDependencies dependencies)
    : IRelationalParameterBasedSqlProcessorFactory
{
    public RelationalParameterBasedSqlProcessor Create(RelationalParameterBasedSqlProcessorParameters parameters) =>
        new ChalkParameterBasedSqlProcessor(dependencies, parameters);
}
