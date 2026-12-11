using System.Reflection;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>ChalkQL's built-in functions by name, and how the translators build calls to them (design 83 §3.5).</summary>
internal sealed class ChalkFunctions(ISqlExpressionFactory sql, IRelationalTypeMappingSource types)
{
    public const string Position = "POSITION";
    public const string Extract = "EXTRACT";
    public const string Floor = "FLOOR";
    public const string Ceil = "CEIL";

    public ISqlExpressionFactory Sql { get; } = sql;

    public RelationalTypeMapping? Mapping(Type type) => types.FindMapping(type);

    /// <summary>A built-in call that is NULL when any argument is.</summary>
    public SqlExpression Call(string name, Type returnType, RelationalTypeMapping? mapping, params SqlExpression[] arguments) =>
        // A word such as EXTRACT's unit is never NULL: given as nullable, EF Core writes `MONTH IS NULL`.
        Sql.Function(name, arguments, nullable: true, argumentsPropagateNullability: arguments.Select(a => a is not SqlFragmentExpression), returnType, mapping);

    /// <summary>A word in a call, such as the unit in <c>EXTRACT(YEAR FROM t)</c>: never NULL.</summary>
    public SqlExpression Word(string word) => Sql.Fragment(word);

    /// <summary>A call returning an <c>int</c>, cast from what ChalkQL returns (EXTRACT's BIGINT, SIGN's argument type).</summary>
    public SqlExpression AsInt(SqlExpression expression) => Sql.Convert(expression, typeof(int), Mapping(typeof(int)));

    /// <summary>Two string operands given one string mapping, as a comparison of them would be.</summary>
    public (SqlExpression Left, SqlExpression Right) Strings(SqlExpression left, SqlExpression right)
    {
        var mapping = ExpressionExtensions.InferTypeMapping(left, right) ?? Mapping(typeof(string));
        return (Sql.ApplyTypeMapping(left, mapping), Sql.ApplyTypeMapping(right, mapping));
    }

    public static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        type.GetRuntimeMethod(name, parameters) ?? throw new InvalidOperationException($"{type.Name}.{name} was not found");
}
