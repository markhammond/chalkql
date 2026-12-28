namespace Chalk.Catalog;

/// <summary>A query in a source's own SQL that stands for a table, and the values its text takes.</summary>
public sealed class NativeQueryDescriptor
{
    /// <summary>
    /// The text, cut at each place a value goes: one piece more than there are <see cref="Values"/>. SQL
    /// sent to the source holds the pieces exactly as they are, with a parameter at each cut.
    /// </summary>
    public required IReadOnlyList<string> Text { get; init; }

    /// <summary>What goes at each cut, in the text's order. A value the text names twice is here twice.</summary>
    public IReadOnlyList<NativeQueryValueDescriptor> Values { get; init; } = [];

    /// <summary>
    /// What a statement passes, in call order. A query that has any is read as a call:
    /// <c>FROM latest_price(@day)</c>. None is optional.
    /// </summary>
    public IReadOnlyList<ParameterDescriptor> Parameters { get; init; } = [];

    /// <summary>Whether two are the same text taking the same values, as two readings of one query are.</summary>
    internal static bool Same(NativeQueryDescriptor? was, NativeQueryDescriptor? now) =>
        ReferenceEquals(was, now)
        || (was is not null
            && now is not null
            && was.Text.SequenceEqual(now.Text, StringComparer.Ordinal)
            && was.Values.Select(v => (v.Kind, v.Name, v.Type)).SequenceEqual(now.Values.Select(v => (v.Kind, v.Name, v.Type)))
            && was.Parameters.Select(p => (p.Name, p.Type)).SequenceEqual(now.Parameters.Select(p => (p.Name, p.Type))));

    /// <summary>The text with <paramref name="placeholder"/> at each cut.</summary>
    internal string Joined(Func<NativeQueryValueDescriptor, string> placeholder)
    {
        var joined = new System.Text.StringBuilder(Text[0]);
        for (var i = 0; i < Values.Count; i++)
        {
            joined.Append(placeholder(Values[i])).Append(Text[i + 1]);
        }

        return joined.ToString();
    }
}

/// <summary>
/// One value a native query's text takes. It is bound when a statement runs, and is never written into
/// the text.
/// </summary>
public sealed class NativeQueryValueDescriptor
{
    /// <summary>Where the value comes from.</summary>
    public required NativeQueryValueKind Kind { get; init; }

    /// <summary>The parameter's name, or the name the caller's context binds.</summary>
    public required string Name { get; init; }

    /// <summary>The value's type, or the type of each value in a list.</summary>
    public required ChalkType Type { get; init; }
}

/// <summary>Where a value a native query's text takes comes from.</summary>
public enum NativeQueryValueKind
{
    /// <summary>The statement passes it: one of <see cref="NativeQueryDescriptor.Parameters"/>.</summary>
    Parameter = 0,

    /// <summary>A single value of the caller's context: <c>@ctx.region</c>.</summary>
    Context = 1,

    /// <summary>
    /// A list of the caller's context, written in brackets: <c>IN (@ctx.desks)</c>. It becomes one
    /// parameter for each value, and one NULL when it is empty, which <c>IN</c> and <c>NOT IN</c> hold
    /// for no row.
    /// </summary>
    ContextList = 2,
}
