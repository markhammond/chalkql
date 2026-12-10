using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Chalk.Data;

/// <summary>A <see cref="ChalkCommand"/>'s parameters, in the order a positional statement binds them.</summary>
/// <remarks>
/// A name is found regardless of case and of a leading <c>@</c>, as ChalkQL matches <c>@name</c>
/// parameters: <c>"@Since"</c> and <c>"since"</c> are the same parameter.
/// </remarks>
public sealed class ChalkParameterCollection : DbParameterCollection
{
    private readonly List<ChalkParameter> _items = [];

    internal ChalkParameterCollection()
    {
    }

    public override int Count => _items.Count;

    public override object SyncRoot => ((ICollection)_items).SyncRoot;

    public new ChalkParameter this[int index]
    {
        get => _items[index];
        set => _items[index] = value ?? throw new ArgumentNullException(nameof(value));
    }

    public new ChalkParameter this[string parameterName]
    {
        get => (ChalkParameter)GetParameter(parameterName);
        set => SetParameter(parameterName, value);
    }

    public ChalkParameter Add(ChalkParameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        _items.Add(parameter);
        return parameter;
    }

    public override int Add(object value)
    {
        _items.Add(Of(value));
        return _items.Count - 1;
    }

    /// <summary>A parameter of this name and value, added.</summary>
    public ChalkParameter AddWithValue(string parameterName, object? value) =>
        Add(new ChalkParameter(parameterName, value));

    public override void AddRange(Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var value in values)
        {
            Add(value!);
        }
    }

    public override void Clear() => _items.Clear();

    public override bool Contains(object value) => value is ChalkParameter p && _items.Contains(p);

    public override bool Contains(string value) => IndexOf(value) >= 0;

    public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

    public override IEnumerator GetEnumerator() => _items.GetEnumerator();

    public override int IndexOf(object value) => value is ChalkParameter p ? _items.IndexOf(p) : -1;

    public override int IndexOf(string parameterName)
    {
        var bare = Bare(parameterName);
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(Bare(_items[i].ParameterName), bare, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    public override void Insert(int index, object value) => _items.Insert(index, Of(value));

    public override void Remove(object value) => _items.Remove(Of(value));

    public override void RemoveAt(int index) => _items.RemoveAt(index);

    public override void RemoveAt(string parameterName) => _items.RemoveAt(Required(parameterName));

    protected override DbParameter GetParameter(int index) => _items[index];

    protected override DbParameter GetParameter(string parameterName) => _items[Required(parameterName)];

    protected override void SetParameter(int index, DbParameter value) => _items[index] = Of(value);

    protected override void SetParameter(string parameterName, DbParameter value)
    {
        var index = IndexOf(parameterName);
        if (index < 0)
        {
            _items.Add(Of(value));
        }
        else
        {
            _items[index] = Of(value);
        }
    }

    /// <summary>The parameter a statement's <c>@name</c> binds from, or null.</summary>
    internal ChalkParameter? Find(string name)
    {
        var index = IndexOf(name);
        return index < 0 ? null : _items[index];
    }

    internal static string Bare(string? name) => name is null ? string.Empty : name.TrimStart('@');

    private int Required(string parameterName)
    {
        var index = IndexOf(parameterName);
        return index >= 0
            ? index
            : throw new IndexOutOfRangeException(
                $"The command has no parameter named '{parameterName}'.");
    }

    private static ChalkParameter Of([NotNull] object? value) => value switch
    {
        null => throw new ArgumentNullException(nameof(value)),
        ChalkParameter parameter => parameter,
        _ => throw new InvalidCastException(
            $"A ChalkCommand takes ChalkParameter objects, and this is a {value.GetType().Name}. "
            + "Make one with command.CreateParameter() or new ChalkParameter(name, value)."),
    };
}
