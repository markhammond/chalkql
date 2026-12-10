using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Chalk.EntityFrameworkCore.Query;

/// <summary>
/// Dates and times as ChalkQL's built-ins (design 83 §3.5): a part through <c>EXTRACT</c>, a date through
/// <c>FLOOR(t TO DAY)</c>, the clock (which reads the engine's, D341), and arithmetic through
/// <c>TIMESTAMPADD</c>.
/// </summary>
internal sealed class ChalkDateTimeMemberTranslator(ChalkFunctions f) : IMemberTranslator
{
    private static readonly Dictionary<string, string> Parts = new(StringComparer.Ordinal)
    {
        [nameof(DateTime.Year)] = "YEAR",
        [nameof(DateTime.Month)] = "MONTH",
        [nameof(DateTime.Day)] = "DAY",
        [nameof(DateTime.Hour)] = "HOUR",
        [nameof(DateTime.Minute)] = "MINUTE",
        [nameof(DateTime.Second)] = "SECOND",
        [nameof(DateTime.DayOfYear)] = "DOY",
    };

    public SqlExpression? Translate(
        SqlExpression? instance, MemberInfo member, Type returnType, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        var type = member.DeclaringType;
        if (type != typeof(DateTime) && type != typeof(DateOnly) && type != typeof(TimeOnly) && type != typeof(DateTimeOffset))
        {
            return null;
        }

        if (instance is null)
        {
            return (type.Name, member.Name) switch
            {
                (nameof(DateTime), nameof(DateTime.Now)) =>
                    f.Call("LOCALTIMESTAMP", typeof(DateTime), f.Mapping(typeof(DateTime))),
                (nameof(DateTime), nameof(DateTime.Today)) =>
                    f.Sql.Convert(f.Call("CURRENT_DATE", typeof(DateOnly), f.Mapping(typeof(DateOnly))), typeof(DateTime), f.Mapping(typeof(DateTime))),
                (nameof(DateTimeOffset), nameof(DateTimeOffset.UtcNow) or nameof(DateTimeOffset.Now)) =>
                    f.Call("CURRENT_TIMESTAMP", typeof(DateTimeOffset), f.Mapping(typeof(DateTimeOffset))),
                _ => null,
            };
        }

        if (Parts.TryGetValue(member.Name, out var part))
        {
            return f.AsInt(f.Call(ChalkFunctions.Extract, typeof(long), f.Mapping(typeof(long)), f.Word(part), instance));
        }

        return member.Name == nameof(DateTime.Date) && type == typeof(DateTime)
            ? f.Call(ChalkFunctions.Floor, typeof(DateTime), instance.TypeMapping, instance, f.Word("DAY"))
            : null;
    }
}

/// <summary>
/// <c>AddYears</c>, <c>AddMonths</c>, <c>AddDays</c> and the rest as <c>TIMESTAMPADD</c>. A fractional
/// amount, as <c>AddDays(1.5)</c> takes, is added in microseconds, so no fraction is cut off.
/// </summary>
internal sealed class ChalkDateTimeMethodTranslator(ChalkFunctions f) : IMethodCallTranslator
{
    private static readonly Dictionary<string, (string Unit, long Microseconds)> Units = new(StringComparer.Ordinal)
    {
        [nameof(DateTime.AddYears)] = ("YEAR", 0),
        [nameof(DateTime.AddMonths)] = ("MONTH", 0),
        [nameof(DateTime.AddDays)] = ("DAY", 86_400_000_000),
        [nameof(DateTime.AddHours)] = ("HOUR", 3_600_000_000),
        [nameof(DateTime.AddMinutes)] = ("MINUTE", 60_000_000),
        [nameof(DateTime.AddSeconds)] = ("SECOND", 1_000_000),
        [nameof(DateTime.AddMilliseconds)] = ("MILLISECOND", 1_000),
    };

    public SqlExpression? Translate(
        SqlExpression? instance, MethodInfo method, IReadOnlyList<SqlExpression> arguments, IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        var type = method.DeclaringType;
        if (instance is null || arguments.Count != 1 || (type != typeof(DateTime) && type != typeof(DateOnly))
            || !Units.TryGetValue(method.Name, out var unit))
        {
            return null;
        }

        var amount = arguments[0];
        if (amount.Type == typeof(int) || amount.Type == typeof(long))
        {
            return Add(instance, unit.Unit, amount);
        }

        // A double, as AddDays takes: added in microseconds, rounded as .NET rounds it to a tick.
        var microseconds = f.Sql.Convert(
            f.Call("ROUND", typeof(double), amount.TypeMapping, f.Sql.Multiply(amount, f.Sql.Constant((double)unit.Microseconds))),
            typeof(long),
            f.Mapping(typeof(long)));
        return Add(instance, "MICROSECOND", microseconds);
    }

    private SqlExpression Add(SqlExpression instance, string unit, SqlExpression amount) =>
        f.Call("TIMESTAMPADD", instance.Type, instance.TypeMapping, f.Word(unit), amount, instance);
}
