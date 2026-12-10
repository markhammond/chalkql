using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// <c>string</c>'s methods as ChalkQL's built-ins (design 83 §3.5): <c>UPPER</c>, <c>LOWER</c>,
/// <c>SUBSTRING</c>, <c>TRIM</c>, <c>LTRIM</c>, <c>RTRIM</c>, <c>REPLACE</c>, <c>POSITION</c>,
/// <c>STARTS_WITH</c> and <c>ENDS_WITH</c>. .NET counts from 0 and SQL from 1, so an index moves by one.
/// </summary>
internal sealed class ChalkStringMethodTranslator(ChalkFunctions f) : IMethodCallTranslator
{
    private static readonly MethodInfo ToUpper = ChalkFunctions.Method(typeof(string), nameof(string.ToUpper));
    private static readonly MethodInfo ToLower = ChalkFunctions.Method(typeof(string), nameof(string.ToLower));
    private static readonly MethodInfo Trim = ChalkFunctions.Method(typeof(string), nameof(string.Trim));
    private static readonly MethodInfo TrimStart = ChalkFunctions.Method(typeof(string), nameof(string.TrimStart));
    private static readonly MethodInfo TrimEnd = ChalkFunctions.Method(typeof(string), nameof(string.TrimEnd));
    private static readonly MethodInfo SubstringFrom = ChalkFunctions.Method(typeof(string), nameof(string.Substring), typeof(int));
    private static readonly MethodInfo SubstringFor = ChalkFunctions.Method(typeof(string), nameof(string.Substring), typeof(int), typeof(int));
    private static readonly MethodInfo Replace = ChalkFunctions.Method(typeof(string), nameof(string.Replace), typeof(string), typeof(string));
    private static readonly MethodInfo Contains = ChalkFunctions.Method(typeof(string), nameof(string.Contains), typeof(string));
    private static readonly MethodInfo StartsWith = ChalkFunctions.Method(typeof(string), nameof(string.StartsWith), typeof(string));
    private static readonly MethodInfo EndsWith = ChalkFunctions.Method(typeof(string), nameof(string.EndsWith), typeof(string));
    private static readonly MethodInfo IndexOf = ChalkFunctions.Method(typeof(string), nameof(string.IndexOf), typeof(string));
    private static readonly MethodInfo IsNullOrEmpty = ChalkFunctions.Method(typeof(string), nameof(string.IsNullOrEmpty), typeof(string));

    public SqlExpression? Translate(
        SqlExpression? instance, MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        var sql = f.Sql;
        if (instance is null)
        {
            return method == IsNullOrEmpty
                ? sql.OrElse(sql.IsNull(arguments[0]), sql.Equal(arguments[0], sql.Constant(string.Empty, arguments[0].TypeMapping)))
                : null;
        }

        if (method == ToUpper)
        {
            return f.Call("UPPER", typeof(string), instance.TypeMapping, instance);
        }

        if (method == ToLower)
        {
            return f.Call("LOWER", typeof(string), instance.TypeMapping, instance);
        }

        if (method == Trim || method == TrimStart || method == TrimEnd)
        {
            var name = method == Trim ? "TRIM" : method == TrimStart ? "LTRIM" : "RTRIM";
            return f.Call(name, typeof(string), instance.TypeMapping, instance);
        }

        if (method == SubstringFrom)
        {
            return f.Call("SUBSTRING", typeof(string), instance.TypeMapping, instance, OneBased(arguments[0]));
        }

        if (method == SubstringFor)
        {
            return f.Call("SUBSTRING", typeof(string), instance.TypeMapping, instance, OneBased(arguments[0]), arguments[1]);
        }

        if (method == Replace)
        {
            var (s, from) = f.Strings(instance, arguments[0]);
            var (_, to) = f.Strings(instance, arguments[1]);
            return f.Call("REPLACE", typeof(string), s.TypeMapping, s, from, to);
        }

        if (method == Contains)
        {
            var (s, x) = f.Strings(instance, arguments[0]);
            return sql.GreaterThan(f.Call(ChalkFunctions.Position, typeof(int), f.Mapping(typeof(int)), x, s), sql.Constant(0));
        }

        if (method == IndexOf)
        {
            var (s, x) = f.Strings(instance, arguments[0]);
            return sql.Subtract(f.Call(ChalkFunctions.Position, typeof(int), f.Mapping(typeof(int)), x, s), sql.Constant(1));
        }

        if (method == StartsWith || method == EndsWith)
        {
            var (s, x) = f.Strings(instance, arguments[0]);
            return f.Call(method == StartsWith ? "STARTS_WITH" : "ENDS_WITH", typeof(bool), f.Mapping(typeof(bool)), s, x);
        }

        return null;
    }

    private SqlExpression OneBased(SqlExpression index) => f.Sql.Add(index, f.Sql.Constant(1));
}

/// <summary><c>string.Length</c> as ChalkQL's <c>CHAR_LENGTH</c>.</summary>
internal sealed class ChalkStringMemberTranslator(ChalkFunctions f) : IMemberTranslator
{
    public SqlExpression? Translate(
        SqlExpression? instance, MemberInfo member, Type returnType, IDiagnosticsLogger<DbLoggerCategory.Query> logger) =>
        instance is not null && member.DeclaringType == typeof(string) && member.Name == nameof(string.Length)
            ? f.Call("CHAR_LENGTH", typeof(int), f.Mapping(typeof(int)), instance)
            : null;
}
