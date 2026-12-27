using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Chalk.Catalog;
using Chalk.Ir;
using ClrType = System.Type;

namespace Chalk.Client;

/// <summary>
/// Turns the values a host binds into the flat list of parameter values the compiled plan wants, one
/// per rendered <c>?</c> (docs/design/04-client.md §7.3, §7.4).
///
/// <para>
/// Every mismatch is an <see cref="ArgumentException"/> naming the parameter, raised before anything
/// executes — a wrong parameter should never surface as a mid-stream conversion error.
/// </para>
/// </summary>
internal static class ParameterBinder
{
    private static readonly ConcurrentDictionary<ClrType, Func<object, string, object?>[]> Accessors = new();

    /// <summary>
    /// A value is a *list* when it is enumerable but not one of the types SQL treats as a scalar.
    /// A string is a scalar: binding <c>"BTCUSDT"</c> to <c>IN @symbols</c> means one symbol, not
    /// seven characters (§7.4).
    /// </summary>
    public static bool IsList(object? value) =>
        value is IEnumerable and not string and not byte[] and not IDictionary
        && value is not ReadOnlyMemory<byte>;

    /// <summary>Resolves the values for each logical parameter, in parameter order.</summary>
    public static object?[] ResolvePositional(
        IReadOnlyList<ParameterDescriptor> parameters, IReadOnlyList<object?>? values, ParameterStyle style)
    {
        if (parameters.Count == 0 && (values is null || values.Count == 0))
            return [];

        values ??= [];
        if (values.Count != parameters.Count)
        {
            throw new ArgumentException(style switch
            {
                ParameterStyle.Ordinal => $"the statement has {parameters.Count} ordinal parameters (up to "
                    + $"${parameters.Count}) but {values.Count} values were bound",
                ParameterStyle.Named => $"the statement has {parameters.Count} named parameters ("
                    + string.Join(", ", parameters.Select(p => "@" + p.Name))
                    + $") but {values.Count} values were bound, in that order",
                _ => $"the statement has {parameters.Count} '?' placeholders but {values.Count} values were bound",
            });
        }

        return [.. values];
    }

    /// <summary>Resolves <c>@name</c> parameters from a dictionary.</summary>
    public static object?[] ResolveNamed(
        IReadOnlyList<ParameterDescriptor> parameters, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var lookup = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            lookup[key.TrimStart('@')] = value;
        }

        var resolved = new object?[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            var name = parameters[i].Name!;
            if (!lookup.Remove(name, out var value))
            {
                throw new ArgumentException(
                    $"no value was bound for parameter @{name}; the statement needs "
                    + string.Join(", ", parameters.Select(p => "@" + p.Name)));
            }

            resolved[i] = value;
        }

        if (lookup.Count > 0)
        {
            throw new ArgumentException(
                $"these values were bound but the statement has no such parameter: "
                + string.Join(", ", lookup.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(k => "@" + k)));
        }

        return resolved;
    }

    /// <summary>
    /// Resolves <c>@name</c> parameters from the public readable properties of an anonymous object or
    /// POCO, Dapper-style. Accessors are compiled once per CLR type and cached.
    /// </summary>
    public static object?[] ResolveNamed(IReadOnlyList<ParameterDescriptor> parameters, object values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values is IReadOnlyDictionary<string, object?> dictionary)
        {
            return ResolveNamed(parameters, dictionary);
        }

        return ResolveNamed(parameters, Properties(values));
    }

    /// <summary>
    /// An anonymous object's or POCO's public readable properties, by name, as <c>ResolveNamed</c>
    /// reads them; a dictionary as it is. Accessors are compiled once per CLR type and cached.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> Properties(object values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values is IReadOnlyDictionary<string, object?> dictionary)
        {
            return dictionary;
        }

        var type = values.GetType();
        var accessors = Accessors.GetOrAdd(type, Compile);
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToArray();

        var bag = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < properties.Length; i++)
        {
            bag[properties[i].Name] = accessors[i](values, properties[i].Name);
        }

        return bag;
    }

    private static Func<object, string, object?>[] Compile(ClrType type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToArray();

        var accessors = new Func<object, string, object?>[properties.Length];
        for (var i = 0; i < properties.Length; i++)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var unusedName = Expression.Parameter(typeof(string), "name");
            var body = Expression.Convert(
                Expression.Property(Expression.Convert(instance, type), properties[i]),
                typeof(object));
            accessors[i] = Expression
                .Lambda<Func<object, string, object?>>(body, instance, unusedName)
                .Compile();
        }

        return accessors;
    }

    /// <summary>
    /// <paramref name="options"/> as the planner takes them for one rendering of the statement: the
    /// declared types, one per parameter as <see cref="PrepareOptions.ParameterTypes"/> holds them,
    /// repeated for every placeholder each parameter renders as. The options themselves when nothing
    /// is declared.
    /// </summary>
    /// <remarks>
    /// The planner numbers parameters by the <c>?</c> it sees, as it does a hint's. So an <c>@name</c>
    /// or <c>$1</c> written twice takes its type at both placeholders, a list after <c>IN</c> takes it
    /// at each element, and the NULL that stands for an empty list takes it nullable, since that NULL
    /// is how an empty list gives no rows. A host declares a list parameter by its element type.
    /// </remarks>
    public static PrepareOptions ForPlaceholders(
        PrepareOptions options,
        IReadOnlyList<ParameterDescriptor> parameters,
        IReadOnlyList<PlaceholderSlot> slots)
    {
        var sameAs = SameAs(slots);
        if (sameAs is not null)
        {
            options = options with { ParameterSameAs = sameAs };
        }

        if (options.ParameterTypes is not { Count: > 0 } declared)
        {
            return options;
        }

        var types = new ChalkType[slots.Count];
        for (var i = 0; i < types.Length; i++)
        {
            var slot = slots[i];
            var type = declared[slot.ParameterIndex];
            types[i] = slot.ElementIndex == PlaceholderSlot.EmptyListNull && type.Kind != TypeKind.Unspecified
                ? type with { Nullable = true }
                : type;
        }

        return options with { ParameterTypes = types };
    }

    /// <summary>
    /// For each rendered <c>?</c>, the index of the first <c>?</c> that takes the same value — an
    /// <c>@name</c> or <c>$n</c> written more than once, or the same element of a list written more
    /// than once — or null where no <c>?</c> repeats another, which is every statement whose
    /// parameters are positional or written once (F365).
    /// </summary>
    internal static int[]? SameAs(IReadOnlyList<PlaceholderSlot> slots)
    {
        int[]? sameAs = null;
        Dictionary<PlaceholderSlot, int>? firsts = null;
        for (var i = 0; i < slots.Count; i++)
        {
            firsts ??= new Dictionary<PlaceholderSlot, int>(slots.Count);
            if (!firsts.TryAdd(slots[i], i))
            {
                sameAs ??= [.. Enumerable.Range(0, slots.Count)];
                sameAs[i] = firsts[slots[i]];
            }
        }

        return sameAs;
    }

    /// <summary>
    /// Refuses declared types that are not one per parameter, counting a parameter written twice
    /// once, as <see cref="PreparedQuery.Parameters"/> counts it.
    /// </summary>
    public static void CheckDeclared(
        IReadOnlyList<ParameterDescriptor> parameters, ParameterStyle style, IReadOnlyList<ChalkType>? declared)
    {
        if (declared is not { Count: > 0 } || declared.Count == parameters.Count)
        {
            return;
        }

        var order = style is ParameterStyle.Named or ParameterStyle.Ordinal && parameters.Count > 0
            ? " (" + string.Join(", ", parameters.Select(p => p.ToString())) + ")"
            : string.Empty;
        var has = parameters.Count.ToString(CultureInfo.InvariantCulture)
            + (parameters.Count == 1 ? " parameter" : " parameters");
        var given = declared.Count.ToString(CultureInfo.InvariantCulture)
            + (declared.Count == 1 ? " type was" : " types were");
        throw new PlanningException(
            ChalkErrorCodes.ParameterBinding,
            PlanErrorKinds.Validation,
            "The statement has " + has + order + ", and " + given + " declared for them. Declare one type "
            + "for each parameter, in order, or none: a parameter written twice is one parameter, and a "
            + "list after IN is declared by its element type.",
            position: null);
    }

    /// <summary>
    /// What the caller expects each logical parameter to be worth, for planning only (D284), or null
    /// where it said nothing. Null for a container that hints nothing at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The container is resolved as an execution's values are — an <see cref="IReadOnlyList{T}"/> by
    /// ordinal, a dictionary or a POCO by name — with one convention of its own: it is
    /// <em>sparse</em>. A parameter the caller said nothing about is estimated exactly as it always
    /// was, so <c>null</c> here is "no hint" where at execution it is SQL NULL, and
    /// <see cref="DBNull.Value"/> is how a caller says it expects NULL. A planning API needs three
    /// states where a binding API needs two.
    /// </para>
    /// <para>
    /// A name the statement does not have is refused rather than ignored: a misspelt hint that
    /// quietly became "no hint" would leave a caller wondering why the plan never moved.
    /// </para>
    /// </remarks>
    public static object?[]? Expected(IReadOnlyList<ParameterDescriptor> parameters, object? container)
    {
        if (container is null || parameters.Count == 0)
        {
            return null;
        }

        var expected = new object?[parameters.Count];
        if (container is IReadOnlyList<object?> ordinals)
        {
            if (ordinals.Count > parameters.Count)
            {
                throw new ArgumentException(
                    $"{ordinals.Count} parameter value hints were given and the statement has "
                    + $"{parameters.Count} parameters. Hints are sparse — leave an entry null to "
                    + "hint nothing about it — but there is no parameter for the extra ones.");
            }

            for (var i = 0; i < ordinals.Count; i++)
            {
                expected[i] = Expected(ordinals[i], parameters[i]);
            }

            return expected;
        }

        var bag = Bag(container);
        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i].Name is { } name && bag.Remove(name, out var value))
            {
                expected[i] = Expected(value, parameters[i]);
            }
        }

        if (bag.Count > 0)
        {
            throw new ArgumentException(
                "these parameter value hints were given but the statement has no such parameter: "
                + string.Join(", ", bag.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(k => "@" + k))
                + ". A hint is optional, but a hint for a parameter that is not there is a mistake "
                + "rather than nothing said.");
        }

        return expected;
    }

    /// <summary>
    /// One expected value; a list's as an array of its elements. A list with no elements says nothing
    /// about a typical one, and one for a parameter that takes no list could never be bound, so either is
    /// refused naming the parameter.
    /// </summary>
    private static object? Expected(object? value, ParameterDescriptor parameter)
    {
        if (!IsList(value))
        {
            return value;
        }

        RequireList(parameter, "given as the value hint for");
        object?[] elements = [.. ((IEnumerable)value!).Cast<object?>()];
        return elements.Length > 0
            ? elements
            : throw new ParameterBindingException(
                parameter.Subject,
                $"an empty list was given as the value hint for parameter {parameter}. Hint a typical list, "
                + "or leave the parameter out to hint nothing about it.");
    }

    /// <summary>
    /// The shape a statement is prepared for: one element for a list, or, where a list is expected, as
    /// many elements as it has, so that its length says how many rows to expect. Never fewer than a plan
    /// for other lengths can be written from, since a hinted list has one plan for them all (D409).
    /// </summary>
    public static IReadOnlyList<int> PrepareShape(ParameterRewriter rewriter, object?[]? expected)
    {
        var shape = rewriter.PrepareShape();
        return expected is null
            ? shape
            : [.. shape.Select((length, i) => expected[i] switch
            {
                object?[] elements => Math.Max(elements.Length, ListLengths.Fewest),
                DBNull when rewriter.Parameters[i].OptionalList => PlaceholderSlot.NoList,
                _ => length,
            })];
    }

    /// <summary>How many of a list's expected elements the planner is told the value of.</summary>
    private const int MostElementsHinted = 100;

    /// <summary>
    /// What the caller expects each rendered <c>?</c> to be worth (D284), from what it expects of each
    /// parameter.
    /// </summary>
    /// <remarks>
    /// A named parameter that occurs three times is one hint and three rendered placeholders, so the
    /// hint is expanded to every occurrence: the planner numbers parameters by the <c>?</c> it sees. A
    /// list's elements are hinted one by one, the first <see cref="MostElementsHinted"/> of them: they say
    /// how common the list's values are, and the rest are estimated as any value is.
    /// </remarks>
    public static IReadOnlyList<ParameterValueHint> ResolveHints(
        IReadOnlyList<ParameterDescriptor> parameters,
        IReadOnlyList<PlaceholderSlot> slots,
        object?[]? expected)
    {
        if (expected is null)
        {
            return [];
        }

        var hints = new List<ParameterValueHint>();
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var value = expected[slot.ParameterIndex];
            if (value is object?[] elements)
            {
                // A list shorter than the plan is made for stands in it more than once.
                value = slot.ElementIndex < MostElementsHinted ? elements[slot.ElementIndex % elements.Length] : null;
            }

            if (value is null)
            {
                continue;
            }

            hints.Add(new ParameterValueHint
            {
                Ordinal = i,
                Value = value is DBNull
                    ? null
                    : Literal(value, parameters[slot.ParameterIndex]),
            });
        }

        return hints;
    }

    /// <summary>
    /// A hint's value as the planner is sent it, in the value's own type: the planner converts it to the
    /// parameter's, which nothing here knows yet. Whatever a parameter binds from may be a hint (F450),
    /// so the types with no counterpart in the IR go as the one binding reads them as.
    /// </summary>
    private static Ir.Expr Literal(object value, ParameterDescriptor parameter)
    {
        value = value switch
        {
            Enum named => System.Convert.ChangeType(
                named, Enum.GetUnderlyingType(named.GetType()), CultureInfo.InvariantCulture),
            char character => character.ToString(),
            Utf8String text => text.ToString(),
            ReadOnlyMemory<byte> bytes => bytes.ToArray(),
            _ => value,
        };
        value = value switch
        {
            byte number => (short)number,
            ushort number => (int)number,
            uint number => (long)number,
            ulong number => (decimal)number,
            _ => value,
        };

        var what = $"the value hint for parameter {parameter}";
        if (value is TimeSpan span)
        {
            return ContextValues.ToLiteral(span, ChalkType.IntervalDay(), what);
        }

        try
        {
            return ContextValues.ToLiteral(value, what);
        }
        catch (ArgumentException unknown)
        {
            throw new ParameterBindingException(
                parameter.Subject,
                $"a {value.GetType().Name} was given as the value hint for parameter {parameter}, and a hint is "
                + "a value ChalkQL binds itself: no BindingConverter is asked. Hint the value yours makes of "
                + "it, or leave the parameter out to hint nothing about it.",
                unknown);
        }
    }

    /// <summary>
    /// <paramref name="hints"/>, given for the placeholders <paramref name="from"/>, for those of the same
    /// statement rendered for <paramref name="shape"/>. A plan for a value takes no hint of NULL, nor one
    /// for NULL a hint of a value: it would be a hint of what the plan never runs with.
    /// </summary>
    public static IReadOnlyList<ParameterValueHint> HintsFor(
        IReadOnlyList<ParameterValueHint> hints,
        IReadOnlyList<PlaceholderSlot> from,
        IReadOnlyList<PlaceholderSlot> to,
        IReadOnlyList<int> shape)
    {
        if (hints.Count == 0)
        {
            return hints;
        }

        var bySlot = new Dictionary<PlaceholderSlot, ParameterValueHint>();
        foreach (var hint in hints)
        {
            bySlot.TryAdd(from[hint.Ordinal], hint);
        }

        var moved = new List<ParameterValueHint>();
        for (var i = 0; i < to.Count; i++)
        {
            if (bySlot.TryGetValue(to[i], out var hint)
                && shape[to[i].ParameterIndex] != (hint.Value is null ? PlaceholderSlot.SomeValue : PlaceholderSlot.NoValue))
            {
                moved.Add(new ParameterValueHint { Ordinal = i, Value = hint.Value });
            }
        }

        return moved;
    }

    /// <summary>The container's entries by name: a dictionary as it stands, a POCO by reflection.</summary>
    private static Dictionary<string, object?> Bag(object container)
    {
        var bag = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (container is IReadOnlyDictionary<string, object?> dictionary)
        {
            foreach (var (key, value) in dictionary)
            {
                bag[key.TrimStart('@')] = value;
            }

            return bag;
        }

        var type = container.GetType();
        var accessors = Accessors.GetOrAdd(type, Compile);
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToArray();
        for (var i = 0; i < properties.Length; i++)
        {
            bag[properties[i].Name] = accessors[i](container, properties[i].Name);
        }

        return bag;
    }

    /// <summary>
    /// The shape of an execution: the list length for each list parameter, one value bound to it being a
    /// list of that value; <see cref="PlaceholderSlot.NoList"/> for an optional one that is NULL; and
    /// <see cref="PlaceholderSlot.Scalar"/> for the rest.
    /// </summary>
    public static int[] ShapeOf(IReadOnlyList<ParameterDescriptor> parameters, object?[] values)
    {
        if (parameters.Count == 0) return [];

        var shape = new int[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            if (!IsList(values[i]))
            {
                shape[i] = parameters[i] switch
                {
                    { OptionalList: true } when values[i] is null or DBNull => PlaceholderSlot.NoList,
                    { AcceptsList: true } => 1,
                    _ => PlaceholderSlot.Scalar,
                };
                continue;
            }

            RequireList(parameters[i], "bound to");
            shape[i] = ((IEnumerable)values[i]!).Cast<object?>().Count();
        }

        return shape;
    }

    /// <summary>
    /// <paramref name="shape"/> with each optional value's NULL told from its values, which gives the run a
    /// plan with the statement's test of it answered (F492), or null where there is none to tell.
    /// </summary>
    /// <param name="parameters">The statement's parameters.</param>
    /// <param name="values">Their values.</param>
    /// <param name="shape">The shape of the statement's own plan for them.</param>
    /// <param name="binding">
    /// The engine's rule for a value: one a <see cref="BindingConverter"/> takes may yet become NULL, so
    /// it is left for the statement to test.
    /// </param>
    /// <param name="clockParameter">The parameter the engine's clock fills, or -1: it has no value yet.</param>
    public static int[]? Answered(
        IReadOnlyList<ParameterDescriptor> parameters,
        object?[] values,
        int[] shape,
        ValueBinding binding,
        int clockParameter)
    {
        int[]? answered = null;
        for (var i = 0; i < parameters.Count; i++)
        {
            if (!parameters[i].OptionalValue || i == clockParameter || binding.Converts(values[i]))
            {
                continue;
            }

            answered ??= [.. shape];
            answered[i] = values[i] is null or DBNull ? PlaceholderSlot.NoValue : PlaceholderSlot.SomeValue;
        }

        return answered;
    }

    /// <summary>
    /// The values of a statement run once, in parameter order, or null where they do not fit it, which
    /// binding them refuses in its own words.
    /// </summary>
    public static object?[]? Once(IReadOnlyList<ParameterDescriptor> parameters, object? container)
    {
        if (container is null || !parameters.Any(p => p.OptionalValue))
        {
            return null;
        }

        if (container is IReadOnlyList<object?> ordinals)
        {
            return ordinals.Count == parameters.Count ? [.. ordinals] : null;
        }

        if (parameters.Any(p => p.Name is null))
        {
            return null;
        }

        var bag = Bag(container);
        var values = new object?[parameters.Count];
        for (var i = 0; i < values.Length; i++)
        {
            if (!bag.TryGetValue(parameters[i].Name!, out values[i]))
            {
                return null;
            }
        }

        return values;
    }

    /// <summary>Refuses a list for a parameter that takes none; <paramref name="how"/> says how it was given.</summary>
    private static void RequireList(ParameterDescriptor parameter, string how)
    {
        if (!parameter.AcceptsList)
        {
            throw new ParameterBindingException(
                parameter.Subject,
                $"a list was {how} parameter {parameter}, but it is not in an IN position. "
                + "Only a parameter whose every occurrence directly follows IN or NOT IN can be "
                + "expanded into a list. It may also be tested by IS NULL or IS NOT NULL.");
        }
    }

    /// <summary>
    /// Flattens the bound values into one value per rendered <c>?</c>, converting each to the type the
    /// planner inferred for that placeholder.
    /// </summary>
    public static object?[] Flatten(
        IReadOnlyList<ParameterDescriptor> parameters,
        object?[] values,
        IReadOnlyList<PlaceholderSlot> slots,
        IReadOnlyList<ChalkType> placeholderTypes,
        ValueBinding binding)
    {
        if (placeholderTypes.Count != slots.Count)
        {
            // The planner infers one type per `?`. Fewer means the plan and the SQL disagree, which
            // is a contract bug and must not be papered over with a guessed type.
            throw new InvalidOperationException(
                $"the plan declares {placeholderTypes.Count} parameter types but the rewritten SQL has "
                + $"{slots.Count} placeholders");
        }

        if (slots.Count == 0)
        {
            return [];
        }

        // A list parameter's elements, made only for a statement that has one.
        List<object?>?[]? elements = null;
        var flat = new object?[slots.Count];

        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var parameter = parameters[slot.ParameterIndex];
            var type = placeholderTypes[i];

            object? value;
            switch (slot.ElementIndex)
            {
                case PlaceholderSlot.EmptyListNull:
                    // The NULL that makes `x IN (NULL) IS FALSE` yield FALSE for an empty list.
                    value = null;
                    break;

                case PlaceholderSlot.Scalar:
                    value = values[slot.ParameterIndex];
                    break;

                default:
                    elements ??= new List<object?>?[parameters.Count];
                    elements[slot.ParameterIndex] ??= IsList(values[slot.ParameterIndex])
                        ? [.. ((IEnumerable)values[slot.ParameterIndex]!).Cast<object?>()]
                        : [values[slot.ParameterIndex]];
                    value = elements[slot.ParameterIndex]![slot.ElementIndex];
                    break;
            }

            try
            {
                flat[i] = Convert(value, type, parameter, binding);
            }
            catch (ParameterBindingException refusal) when (ReadAsSeveralTypes(slots, placeholderTypes, slot.ParameterIndex) is { } types)
            {
                // A list has no CAST: it is declared, by its element type.
                var cast = slot.ElementIndex == PlaceholderSlot.Scalar
                    ? $"write CAST({parameter} AS …) at each use, or "
                    : string.Empty;
                throw new ParameterBindingException(
                    parameter.Subject,
                    $"{WithoutCode(refusal)} The statement reads {parameter} as {types}, and a value must suit "
                    + $"every use. To give it one type, {cast}declare it in PrepareOptions.ParameterTypes.",
                    refusal.InnerException);
            }
        }

        return flat;
    }

    /// <summary>A refusal's sentence without the code it ends with, for one that says more.</summary>
    private static string WithoutCode(ParameterBindingException refusal)
    {
        var code = $" [{refusal.Code}]";
        return refusal.Message.EndsWith(code, StringComparison.Ordinal) ? refusal.Message[..^code.Length] : refusal.Message;
    }

    /// <summary>
    /// The types a statement reads one parameter as, <c>I32 and FP64</c>, or null when it is one. Each use
    /// takes its type from where it stands, unless the host declared one.
    /// </summary>
    private static string? ReadAsSeveralTypes(IReadOnlyList<PlaceholderSlot> slots, IReadOnlyList<ChalkType> placeholderTypes, int parameter)
    {
        var types = slots
            .Select((slot, i) => (slot.ParameterIndex, Type: placeholderTypes[i].WithNullable(false)))
            .Where(use => use.ParameterIndex == parameter)
            .Select(use => use.Type.ToString())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return types.Length < 2 ? null : string.Join(" and ", types);
    }

    /// <summary>
    /// The value the parameter's type holds exactly, after the engine's converters, or a
    /// refusal naming the parameter as the statement wrote it (F155, D317, D323). The engine's binder
    /// applies the same rule again.
    /// </summary>
    private static object? Convert(object? value, ChalkType type, ParameterDescriptor parameter, ValueBinding binding)
    {
        if (value is null or DBNull)
        {
            return type.Nullable
                ? null
                : throw new ParameterBindingException(
                    parameter.Subject,
                    $"NULL was bound to parameter {parameter}, whose type {type} is not nullable. "
                    + "Bind a value, or declare the parameter's type nullable.");
        }

        return binding.Bind(value, type, parameter.Subject);
    }
}
