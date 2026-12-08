using System.Collections;
using Chalk.Catalog;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// The types a command declares for its statement's parameters, one entry per placeholder the planner
/// sees (D379 (c)).
/// </summary>
/// <remarks>
/// <para>
/// The planner takes one entry for each placeholder of the statement as rendered, or none, and an
/// entry left as <c>default(ChalkType)</c> declares nothing for its placeholder. An <c>@name</c> or a
/// <c>$1</c> written twice is two placeholders, both taking the one parameter's type.
/// </para>
/// <para>
/// Nothing is declared when a parameter is bound to a list: a list after <c>IN</c> is expanded into a
/// placeholder per element, so the statement is planned again for each length, and a declaration made
/// for one length would not fit another.
/// </para>
/// </remarks>
internal static class DeclaredTypes
{
    /// <summary>The declaration for <paramref name="sql"/> with these parameters, or null for none.</summary>
    public static IReadOnlyList<ChalkType>? For(string sql, ChalkParameterCollection parameters)
    {
        if (parameters.Count == 0)
        {
            return null;
        }

        var any = false;
        foreach (ChalkParameter parameter in parameters)
        {
            if (IsList(parameter.Bound))
            {
                return null;
            }

            any |= parameter.Declared is not null;
        }

        if (!any)
        {
            return null;
        }

        var rewriter = ParameterRewriter.Parse(sql);
        if (rewriter.Style == ParameterStyle.None)
        {
            return null;
        }

        var rendered = rewriter.Render(rewriter.PrepareShape());
        var types = new ChalkType[rendered.Slots.Count];
        var declared = false;
        for (var i = 0; i < types.Length; i++)
        {
            var descriptor = rewriter.Parameters[rendered.Slots[i].ParameterIndex];
            if (Match(descriptor, rewriter.Style, parameters)?.Declared is { } type)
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

    /// <summary>A value an <c>IN</c> parameter expands: any enumerable but text and bytes.</summary>
    internal static bool IsList(object? value) =>
        value is IEnumerable and not string and not byte[];
}
