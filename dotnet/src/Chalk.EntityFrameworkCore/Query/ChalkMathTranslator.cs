using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// <c>Math</c>'s methods as ChalkQL's built-ins (design 83 §3.5): <c>ABS</c>, <c>CEIL</c>, <c>FLOOR</c>,
/// <c>ROUND</c>, <c>POWER</c>, <c>SQRT</c>, <c>LN</c>, <c>LOG10</c>, <c>EXP</c>, <c>SIGN</c>, <c>GREATEST</c>
/// and <c>LEAST</c>.
/// </summary>
internal sealed class ChalkMathTranslator(ChalkFunctions f) : IMethodCallTranslator
{
    private static readonly Dictionary<string, string> Unary = new(StringComparer.Ordinal)
    {
        [nameof(Math.Abs)] = "ABS",
        [nameof(Math.Ceiling)] = ChalkFunctions.Ceil,
        [nameof(Math.Floor)] = ChalkFunctions.Floor,
        [nameof(Math.Sqrt)] = "SQRT",
        [nameof(Math.Exp)] = "EXP",
        [nameof(Math.Log10)] = "LOG10",
    };

    public SqlExpression? Translate(
        SqlExpression? instance, MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (instance is not null || (method.DeclaringType != typeof(Math) && method.DeclaringType != typeof(MathF)))
        {
            return null;
        }

        var returnType = method.ReturnType;
        var mapping = arguments.Count > 0 ? arguments[0].TypeMapping : null;
        return (method.Name, arguments.Count) switch
        {
            (var name, 1) when Unary.TryGetValue(name, out var builtIn) => f.Call(builtIn, returnType, mapping, arguments[0]),
            (nameof(Math.Log), 1) => f.Call("LN", returnType, mapping, arguments[0]),
            (nameof(Math.Round), 1) => f.Call("ROUND", returnType, mapping, arguments[0]),
            (nameof(Math.Round), 2) when arguments[1].Type == typeof(int) => f.Call("ROUND", returnType, mapping, arguments[0], arguments[1]),
            (nameof(Math.Pow), 2) => f.Call("POWER", returnType, mapping, arguments[0], arguments[1]),
            (nameof(Math.Sign), 1) => f.AsInt(f.Call("SIGN", arguments[0].Type, mapping, arguments[0])),
            (nameof(Math.Max), 2) => f.Call("GREATEST", returnType, mapping, arguments[0], arguments[1]),
            (nameof(Math.Min), 2) => f.Call("LEAST", returnType, mapping, arguments[0], arguments[1]),
            _ => null,
        };
    }
}
