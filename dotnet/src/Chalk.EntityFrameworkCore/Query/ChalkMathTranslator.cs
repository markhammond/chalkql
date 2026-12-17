using System.Reflection;
using Chalk.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// <c>Math</c>'s methods as ChalkQL's built-ins (design 83 §3.5): <c>ABS</c>, <c>CEIL</c>, <c>FLOOR</c>,
/// <c>ROUND</c>, <c>TRUNCATE</c>, <c>POWER</c>, <c>SQRT</c>, <c>LN</c>, <c>LOG10</c>, <c>EXP</c> and <c>SIGN</c>.
/// <c>Math.Max</c> and <c>Math.Min</c> EF Core asks of the translating visitor,
/// <see cref="ChalkSqlTranslatingExpressionVisitor"/>.
/// </summary>
/// <remarks>
/// A rounding is translated only where ChalkQL answers as C# does (D388, F350). ChalkQL rounds a decimal's
/// midpoint away from zero and a double's or a float's to even, and C#'s <c>Math.Round</c> rounds to even unless
/// told otherwise. So a double's <c>Math.Round</c> is <c>ROUND</c>, and so is a decimal's with
/// <see cref="MidpointRounding.AwayFromZero"/>; a decimal's to even has no ChalkQL spelling and is not translated,
/// which refuses it in a filter and leaves it to C# in a projection. <see cref="MidpointRounding.ToZero"/> is
/// <c>TRUNCATE</c>, as are <c>Math.Truncate</c> and <c>decimal.Truncate</c>. A double's or a float's rounding to
/// a number of digits is translated where it rounds the exact value, as ChalkQL does: <see cref="ChalkMath"/>'s,
/// which <c>UseChalkExactRounding</c> puts in place of <c>Math.Round</c>, and <c>Math.Round</c> itself on a
/// runtime that rounds so (.NET 11 and later). Elsewhere C# scales the value by a power of ten and rounds the
/// product, so <c>Math.Round(0.15, 1)</c> is 0.2 there and 0.1 in ChalkQL, which has 0.15 as 0.1499999999999999944…,
/// and it is not translated; to no digits the two are the same. A negative constant digit count, which C#
/// refuses, is not translated either.
/// </remarks>
internal sealed class ChalkMathTranslator(ChalkFunctions f) : IMethodCallTranslator
{
    private static readonly Dictionary<string, string> Unary = new(StringComparer.Ordinal)
    {
        [nameof(Math.Abs)] = "ABS",
        [nameof(Math.Ceiling)] = ChalkFunctions.Ceil,
        [nameof(Math.Floor)] = ChalkFunctions.Floor,
        [nameof(Math.Truncate)] = "TRUNCATE",
        [nameof(Math.Sqrt)] = "SQRT",
        [nameof(Math.Exp)] = "EXP",
        [nameof(Math.Log10)] = "LOG10",
    };

    public SqlExpression? Translate(
        SqlExpression? instance, MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (instance is not null || !IsMath(method))
        {
            return null;
        }

        var returnType = method.ReturnType;
        var mapping = arguments.Count > 0 ? arguments[0].TypeMapping : null;
        var exact = method.DeclaringType == typeof(ChalkMath) || ChalkMath.RuntimeRoundsExactly;
        return (method.Name, arguments.Count) switch
        {
            (var name, 1) when Unary.TryGetValue(name, out var builtIn) => f.Call(builtIn, returnType, mapping, arguments[0]),
            (nameof(Math.Log), 1) => f.Call("LN", returnType, mapping, arguments[0]),
            (nameof(Math.Round), 1) => Round(returnType, mapping, arguments[0], null, MidpointRounding.ToEven, exact),
            (nameof(Math.Round), 2) when arguments[1].Type == typeof(int) =>
                Round(returnType, mapping, arguments[0], arguments[1], MidpointRounding.ToEven, exact),
            (nameof(Math.Round), 2) when Mode(arguments[1]) is { } mode => Round(returnType, mapping, arguments[0], null, mode, exact),
            (nameof(Math.Round), 3) when Mode(arguments[2]) is { } mode =>
                Round(returnType, mapping, arguments[0], arguments[1], mode, exact),
            (nameof(Math.Pow), 2) => f.Call("POWER", returnType, mapping, arguments[0], arguments[1]),
            (nameof(Math.Sign), 1) => f.AsInt(f.Call("SIGN", arguments[0].Type, mapping, arguments[0])),
            _ => null,
        };
    }

    /// <summary>
    /// <c>Math</c>'s, <c>MathF</c>'s, and <c>decimal</c>'s own <c>Truncate</c>, <c>Round</c>, <c>Floor</c> and
    /// <c>Ceiling</c>, which answer as <c>Math</c>'s do.
    /// </summary>
    private static bool IsMath(MethodInfo method) =>
        method.DeclaringType == typeof(Math)
        || method.DeclaringType == typeof(ChalkMath)
        || method.DeclaringType == typeof(MathF)
        || (method.DeclaringType == typeof(decimal)
            && method.Name is nameof(decimal.Truncate) or nameof(decimal.Round) or nameof(decimal.Floor) or nameof(decimal.Ceiling));

    /// <summary>
    /// <c>Math.Round</c> under <paramref name="mode"/>, where ChalkQL answers as C# does, or null. ChalkQL's
    /// <c>ROUND</c> takes a decimal's midpoint away from zero and a double's to even (D388); a directed rounding
    /// to no digits is <c>FLOOR</c> or <c>CEIL</c>, and towards zero is <c>TRUNCATE</c> to any. A double's or a
    /// float's to a number of digits other than a constant 0 is null unless <paramref name="exact"/>: where C#
    /// rounds it scaled, ChalkQL's answer would not be C#'s. A negative constant count, which C# refuses, is null.
    /// </summary>
    private SqlExpression? Round(
        Type returnType, Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping? mapping, SqlExpression value,
        SqlExpression? digits, MidpointRounding mode, bool exact)
    {
        var type = Nullable.GetUnderlyingType(value.Type) ?? value.Type;
        var roundsHere = type == typeof(decimal) ? MidpointRounding.AwayFromZero : MidpointRounding.ToEven;
        if (digits is SqlConstantExpression { Value: int count } && count < 0)
        {
            return null;
        }

        if (type != typeof(decimal) && !exact && digits is not (null or SqlConstantExpression { Value: 0 }))
        {
            return null;
        }

        SqlExpression[] operands = digits is null ? [value] : [value, digits];
        return mode switch
        {
            _ when mode == roundsHere => f.Call("ROUND", returnType, mapping, operands),
            MidpointRounding.ToZero => f.Call("TRUNCATE", returnType, mapping, operands),
            MidpointRounding.ToNegativeInfinity when digits is null => f.Call(ChalkFunctions.Floor, returnType, mapping, value),
            MidpointRounding.ToPositiveInfinity when digits is null => f.Call(ChalkFunctions.Ceil, returnType, mapping, value),
            _ => null,
        };
    }

    /// <summary>A <see cref="MidpointRounding"/> written as a constant, or null when it is anything else.</summary>
    private static MidpointRounding? Mode(SqlExpression argument) =>
        argument is SqlConstantExpression { Value: MidpointRounding mode } ? mode : null;
}
