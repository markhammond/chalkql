using Chalk.Catalog;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// The types a command declares for its statement's parameters: one entry per parameter, in the order
/// <see cref="PreparedQuery.Parameters"/> lists them (D379 (c)).
/// </summary>
/// <remarks>
/// The engine repeats each entry for every placeholder its parameter renders as, an <c>@name</c>
/// written twice or each element of a list after <c>IN</c>, so a list parameter is declared by its
/// element type. An entry left as <c>default(ChalkType)</c> declares nothing for its parameter, which
/// is then typed from the statement.
/// </remarks>
internal static class DeclaredTypes
{
    /// <summary>The declaration for <paramref name="sql"/> with these parameters, or null for none.</summary>
    public static IReadOnlyList<ChalkType>? For(string sql, ChalkParameterCollection parameters, StatementDialect dialect)
    {
        if (parameters.Count == 0)
        {
            return null;
        }

        var any = false;
        foreach (ChalkParameter parameter in parameters)
        {
            any |= parameter.Declared is not null;
        }

        if (!any)
        {
            return null;
        }

        var rewriter = ParameterRewriter.Parse(sql, dialect);
        if (rewriter.Style == ParameterStyle.None)
        {
            return null;
        }

        var types = new ChalkType[rewriter.Parameters.Count];
        var declared = false;
        for (var i = 0; i < types.Length; i++)
        {
            if (Match(rewriter.Parameters[i], rewriter.Style, parameters)?.Declared is { } type)
            {
                types[i] = type;
                declared = true;
            }
        }

        return declared ? types : null;
    }

    /// <summary>A key for the declaration: the same declaration, the same text.</summary>
    public static string Describe(IReadOnlyList<ChalkType>? types) =>
        types is null ? string.Empty : string.Join(";", types.Select(t => t.Kind == default ? "?" : t.ToString()));

    /// <summary>The parameter of the collection a statement's parameter binds from, or null.</summary>
    internal static ChalkParameter? Match(
        Client.ParameterDescriptor descriptor, ParameterStyle style, ChalkParameterCollection parameters)
    {
        if (style == ParameterStyle.Named)
        {
            return parameters.Find(descriptor.Name!);
        }

        var index = descriptor.Ordinal - 1;
        return index < parameters.Count ? parameters[index] : null;
    }
}
