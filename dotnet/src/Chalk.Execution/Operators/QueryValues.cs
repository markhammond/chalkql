using Chalk.Catalog;
using Chalk.Execution.Expressions;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;

namespace Chalk.Execution.Operators;

/// <summary>
/// What one execution binds at a remote query's placeholders: a statement's parameter, a scalar of the
/// caller's context, an expression over the parameters, and a list of the context's, which is the one
/// placeholder that becomes several. A lookup join's keys and the bounds written into the text are not
/// among them.
/// </summary>
/// <remarks>
/// One per operator. A query with no list costs an execution nothing: the arrays are reused, and the text
/// is the plan's own.
/// </remarks>
internal sealed class QueryValues
{
    /// <summary>One placeholder, by its position among those the text has when it is expanded.</summary>
    /// <param name="Placeholder">Which <c>?</c> it is.</param>
    /// <param name="Slot">The value it reads, where it reads one.</param>
    /// <param name="Derived">What it is computed from instead (design 93).</param>
    /// <param name="List">The context's list it stands for instead.</param>
    /// <param name="Type">Its type, or the type of each value in the list.</param>
    internal readonly record struct Entry(int Placeholder, int Slot, Expr? Derived, string? List, ChalkType Type);

    /// <summary>The text one execution sends, and what it binds.</summary>
    /// <param name="Text">The text, with a placeholder for each value.</param>
    /// <param name="Values">The values, in placeholder order.</param>
    /// <param name="Types">Their types.</param>
    /// <param name="Before">How many stand before the placeholder asked about, for a lookup's keys.</param>
    internal readonly record struct Sent(
        string Text, IReadOnlyList<object?> Values, IReadOnlyList<ChalkType> Types, int Before);

    private readonly OperatorContext _context;
    private readonly string _path;
    private readonly string _source;
    private readonly int _longest;
    private readonly IReadOnlyList<Entry> _entries;
    private readonly IVectorExpr?[]? _derived;
    private readonly EvalContext? _eval;
    private readonly object?[]?[]? _lists;
    private readonly object?[] _values;
    private readonly ChalkType[] _types;

    /// <param name="longest">The most values the source takes in one list, or zero where it doesn't say.</param>
    public QueryValues(
        OperatorContext context, string path, string source, int longest, IReadOnlyList<Entry> entries, Func<Expr, IVectorExpr> compile)
    {
        _context = context;
        _path = path;
        _source = source;
        _longest = longest;
        _entries = entries;
        _values = new object?[entries.Count];
        _types = [.. entries.Select(e => e.Type)];
        if (entries.Any(e => e.Derived is not null))
        {
            _derived = [.. entries.Select(e => e.Derived is null ? null : compile(e.Derived))];
            _eval = context.NewEvalContext();
        }

        if (entries.Any(e => e.List is not null))
        {
            _lists = new object?[]?[entries.Count];
        }
    }

    /// <summary>
    /// Reads this execution's values, once, before any call is made. A value that doesn't fit its type,
    /// and a list longer than the source takes, are refused here.
    /// </summary>
    public void Read()
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.List is { } list)
            {
                _lists![i] = ReadList(list, entry.Type);
            }
            else if (_derived?[i] is { } derived)
            {
                // Computed from this execution's parameters, once (design 93).
                var answer = _eval!.EvaluateOnce(derived);
                var value = answer.IsScalar ? answer.Scalar : ScalarValue.FromLane(answer.View, 0, derived.Type);
                _values[i] = value.ToHost();
            }
            else
            {
                _values[i] = entry.Slot >= 0 && entry.Slot < _context.Parameters.Count
                    ? _context.Parameters[entry.Slot].ToHost()
                    : null;
            }
        }
    }

    /// <summary>
    /// <paramref name="text"/> with a placeholder for each value of each list, and the values. An empty
    /// list is one NULL: <c>x IN (NULL)</c> holds for no row, and neither does <c>x NOT IN (NULL)</c>.
    /// </summary>
    /// <param name="text">The text, with the placeholders the entries count.</param>
    /// <param name="before">The placeholder <see cref="Sent.Before"/> counts up to.</param>
    public Sent Send(string text, int before = int.MaxValue)
    {
        if (_lists is null)
        {
            var ahead = 0;
            while (ahead < _entries.Count && _entries[ahead].Placeholder < before)
            {
                ahead++;
            }

            return new Sent(text, _values, _types, ahead);
        }

        // From the last list to the first, so that expanding one moves none still to be expanded.
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_lists[i] is { Length: > 1 } list)
            {
                text = KeySetQuery.Expand(text, _entries[i].Placeholder, list.Length, asRows: false);
            }
        }

        var values = new List<object?>();
        var types = new List<ChalkType>();
        var counted = 0;
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_lists[i] is not { } list)
            {
                values.Add(_values[i]);
                types.Add(_types[i]);
            }
            else if (list.Length == 0)
            {
                values.Add(null);
                types.Add(_types[i].WithNullable(true));
            }
            else
            {
                values.AddRange(list);
                types.AddRange(Enumerable.Repeat(_types[i], list.Length));
            }

            if (_entries[i].Placeholder < before)
            {
                counted = values.Count;
            }
        }

        return new Sent(text, values, types, counted);
    }

    /// <summary>
    /// What tells one execution's values from another's, for a standing view that keeps what it read: each
    /// value, and each list as its length and its values.
    /// </summary>
    public void Identify(List<object?> into)
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_lists?[i] is not { } list)
            {
                into.Add(_values[i]);
                continue;
            }

            into.Add(list.Length);
            into.AddRange(list);
        }
    }

    private object?[] ReadList(string name, ChalkType type)
    {
        var rows = _context.ContextRelation(name)
            ?? throw Refuse($"a native query reads the context list '{name}', and the execution binds none of that name.");
        if (_longest > 0 && rows.Count > _longest)
        {
            throw Refuse(
                $"the context list '{name}' has {rows.Count} values, and source '{_source}' takes {_longest} in "
                + "one list. A native query sends the whole list at once. Raise the source's MaxInList if the "
                + "database takes more, or filter on the column the query returns.");
        }

        var values = new object?[rows.Count];
        for (var i = 0; i < values.Length; i++)
        {
            if (rows[i].Count != 1)
            {
                throw Refuse(
                    $"a native query reads the context list '{name}' as one value to a row, and row {i} has "
                    + $"{rows[i].Count}.");
            }

            values[i] = ParameterBinder.Bind(rows[i][0], type.WithNullable(true), $"Context list '{name}'").ToHost();
        }

        return values;
    }

    private ExecutionException Refuse(string why) =>
        new(ChalkErrorCodes.InvalidContext, _context.PlanDigest, _path, why, innerException: null);
}
