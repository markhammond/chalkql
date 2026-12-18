using System.Linq.Expressions;
using System.Reflection;
using Chalk.Client;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// <c>UseChalkExactRounding</c>: a double's or a float's rounding to a number of digits answers as .NET 11's
/// <c>Math.Round</c> does, on .NET 10 and earlier too (D388). Those runtimes scale the value by a power of ten
/// and round the product, which answers otherwise for a value just off a decimal boundary
/// (<see cref="ChalkMath"/>). So, before EF Core reads a query, every such <c>Math.Round</c>, <c>MathF.Round</c>,
/// <c>double.Round</c> and <c>float.Round</c> becomes <see cref="ChalkMath.Round(double, int, MidpointRounding)"/>,
/// which rounds the exact value: ChalkQL answers it as <c>ROUND</c> or <c>TRUNCATE</c> where it reads a column,
/// C# answers it where EF Core evaluates on the client, and a value with no column in it is rounded in C# as
/// each command runs. EF Core would otherwise evaluate that last one with the runtime's <c>Math.Round</c> as it
/// reads the query, so it is kept from doing so.
/// </summary>
/// <remarks>
/// Only where the runtime rounds otherwise: on a runtime that rounds exactly, nothing is registered, and
/// <c>Math.Round</c> is translated as it stands (<see cref="ChalkMath.RuntimeRoundsExactly"/>).
/// </remarks>
internal static class ChalkExactRounding
{
    /// <summary>Registers the rewrite and the rule that keeps EF Core from evaluating the rounding early.</summary>
    public static void AddServices(IServiceCollection services) =>
        new EntityFrameworkRelationalServicesBuilder(services)
            .TryAdd<IEvaluatableExpressionFilterPlugin, KeepsRoundingForChalk>()
            .TryAdd<IQueryTranslationPreprocessorFactory, ChalkQueryTranslationPreprocessorFactory>();

    /// <summary>
    /// A rounding of a double or a float to a number of digits, in a method the runtime answers by scaling:
    /// <c>Math.Round</c>, <c>MathF.Round</c>, <c>double.Round</c> or <c>float.Round</c>, with a digit count and
    /// maybe a mode.
    /// </summary>
    public static bool RoundsToDigits(MethodInfo method)
    {
        if (method.Name != nameof(Math.Round)
            || (method.DeclaringType != typeof(Math) && method.DeclaringType != typeof(MathF)
                && method.DeclaringType != typeof(double) && method.DeclaringType != typeof(float)))
        {
            return false;
        }

        var parameters = method.GetParameters();
        return parameters.Length is 2 or 3
            && parameters[0].ParameterType is var value && (value == typeof(double) || value == typeof(float))
            && parameters[1].ParameterType == typeof(int)
            && (parameters.Length == 2 || parameters[2].ParameterType == typeof(MidpointRounding));
    }

    /// <summary>Whether <paramref name="method"/> is <see cref="ChalkMath"/>'s <c>Round</c>.</summary>
    public static bool IsChalkRound(MethodInfo method) =>
        method.DeclaringType == typeof(ChalkMath) && method.Name == nameof(ChalkMath.Round);

    /// <summary><see cref="ChalkMath"/>'s <c>Round</c> for <paramref name="value"/>, with a mode.</summary>
    public static MethodInfo ExactRound(Type value) =>
        typeof(ChalkMath).GetMethod(nameof(ChalkMath.Round), [value, typeof(int), typeof(MidpointRounding)])!;

    /// <summary>
    /// Why ChalkQL is not sent <paramref name="call"/>, a <see cref="ChalkMath"/> rounding over a column, for EF
    /// Core's refusal: the query it prints has <c>ChalkMath.Round</c> where the host wrote <c>Math.Round</c>.
    /// </summary>
    public static string WhyNotSent(MethodCallExpression call) =>
        call.Arguments[1] is ConstantExpression { Value: int and < 0 }
            ? "ChalkMath.Round stands for the query's Math.Round to a negative number of digits, which Math.Round refuses."
            : "ChalkMath.Round stands for the query's Math.Round, MathF.Round, double.Round or float.Round of a double or "
                + "a float to a number of digits, which is answered on its exact value, as .NET 11 answers it "
                + "(UseChalkExactRounding). ChalkQL rounds such a value read from a column only to even (ROUND) or "
                + "towards zero (TRUNCATE), with a constant MidpointRounding: use MidpointRounding.ToEven or "
                + "MidpointRounding.ToZero, or round the value after reading it.";

    /// <summary>Each rounding to digits in a query, as <see cref="ChalkMath"/>'s, a midpoint to even where none is said.</summary>
    public static Expression Rewrite(Expression query) => new Rewriter().Visit(query);

    private sealed class Rewriter : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!RoundsToDigits(node.Method))
            {
                return base.VisitMethodCall(node);
            }

            var arguments = node.Arguments.Select(a => Visit(a)).ToList();
            if (arguments.Count == 2)
            {
                arguments.Add(Expression.Constant(MidpointRounding.ToEven));
            }

            return Expression.Call(ExactRound(node.Method.ReturnType), arguments!);
        }
    }

    /// <summary>
    /// Keeps EF Core from evaluating a rounding to digits as it reads the query, with the runtime's own
    /// <c>Math.Round</c>, where it reads no column: the rewrite takes it, and it is rounded exactly.
    /// </summary>
    private sealed class KeepsRoundingForChalk : IEvaluatableExpressionFilterPlugin
    {
        public bool IsEvaluatableExpression(Expression expression) =>
            expression is not MethodCallExpression call || !RoundsToDigits(call.Method);
    }
}

/// <summary>EF Core's preprocessing of a query, after <see cref="ChalkExactRounding.Rewrite"/>.</summary>
internal sealed class ChalkQueryTranslationPreprocessor(
    QueryTranslationPreprocessorDependencies dependencies,
    RelationalQueryTranslationPreprocessorDependencies relationalDependencies,
    QueryCompilationContext queryCompilationContext)
    : RelationalQueryTranslationPreprocessor(dependencies, relationalDependencies, queryCompilationContext)
{
    public override Expression Process(Expression query) => base.Process(ChalkExactRounding.Rewrite(query));
}

internal sealed class ChalkQueryTranslationPreprocessorFactory(
    QueryTranslationPreprocessorDependencies dependencies,
    RelationalQueryTranslationPreprocessorDependencies relationalDependencies)
    : IQueryTranslationPreprocessorFactory
{
    public QueryTranslationPreprocessor Create(QueryCompilationContext queryCompilationContext) =>
        new ChalkQueryTranslationPreprocessor(dependencies, relationalDependencies, queryCompilationContext);
}
