using Chalk.Client;

namespace Chalk.Tds;

/// <summary>The parameters a statement uses, against the values a client sent with it.</summary>
internal sealed class StatementParameters
{
    private readonly ParameterStyle _style;
    private readonly IReadOnlyList<string> _names;

    private StatementParameters(ParameterStyle style, IReadOnlyList<string> names) => (_style, _names) = (style, names);

    public static StatementParameters Of(string sql)
    {
        var read = ParameterRewriter.Parse(sql, StatementDialect.SqlServer);
        return new(read.Style, [.. read.Parameters.Select(p => p.Name is { } name ? "@" + name : string.Empty)]);
    }

    /// <summary>
    /// Whether the statement is run with this value. SQL Server takes a value for a parameter that is declared and
    /// that the statement does not use, so one is left out here rather than refused.
    /// </summary>
    public bool Takes(TdsParameter value) => _style switch
    {
        ParameterStyle.None => false,
        ParameterStyle.Named => _names.Contains(value.Name, StringComparer.OrdinalIgnoreCase),
        _ => true,
    };

    /// <summary>What to say of a parameter that was sent no value, or null where each was.</summary>
    public string? Lacks(IReadOnlyList<TdsParameter> values)
    {
        if (_style is not (ParameterStyle.None or ParameterStyle.Named))
        {
            return _names.Count == values.Count ? null
                : $"Parameters written as ? or $1 each need a value: this statement has {_names.Count}, and the call gives {values.Count}. Name each, as @p1 is.";
        }

        return _names.FirstOrDefault(name => !values.Any(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) is { } unsent
            ? $"The statement uses the parameter {unsent} and is given no value for it."
            : null;
    }
}
