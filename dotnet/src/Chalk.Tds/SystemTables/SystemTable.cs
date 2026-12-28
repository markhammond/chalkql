using Chalk.Catalog;

namespace Chalk.Tds;

/// <summary>
/// One column of a table of SQL Server's <c>sys</c> schema: its name and type as SQL Server documents them, and where a
/// row's value comes from. Null for one that nothing here gives a value: it is NULL in every row.
/// </summary>
internal sealed record SystemColumn(string Name, SystemType Type, bool Nullable, Func<object, object?>? Value);

/// <summary>
/// A table of SQL Server's <c>sys</c> schema that this server has: its columns, all that SQL Server 2022 documents and in
/// that order, since a client may ask for <c>*</c>; and its rows, for one caller. One with no rows for anybody is of
/// something ChalkQL does not have, such as triggers.
/// </summary>
internal sealed class SystemTable(string name, int id, IReadOnlyList<SystemColumn> columns, Func<SystemCaller, IEnumerable<object>> rows)
{
    public string Name { get; } = name;

    /// <summary>Its own <c>object_id</c>: below zero, as SQL Server numbers what it ships.</summary>
    public int Id { get; } = id;

    public IReadOnlyList<SystemColumn> Columns { get; } = columns;

    /// <summary>What the engine is told of it.</summary>
    public TableDescriptor Descriptor { get; } = new()
    {
        Name = name,
        // The same for every caller, so that a plan says nothing of how much there is.
        RowCount = 100,
        RowCountKind = Ir.RowCountKind.Estimate,
        Columns = [.. columns.Select(c => new ColumnDescriptor { Name = c.Name, Type = c.Type.Type.WithNullable(c.Nullable) })],
    };

    /// <summary>The rows one caller is given, each read through <see cref="SystemColumn.Value"/>.</summary>
    public IEnumerable<object> Rows(SystemCaller caller) => rows(caller);
}

/// <summary>
/// The columns of a table whose rows are <typeparamref name="TRow"/>, in order, each written as SQL Server's documentation
/// has it: <c>"object_id int"</c>. A question mark after the type says that a row may have NULL there.
/// </summary>
internal sealed class SystemColumns<TRow>
    where TRow : class
{
    private readonly List<SystemColumn> _all = [];

    public IReadOnlyList<SystemColumn> All => _all;

    /// <summary>A column whose value is read from the row.</summary>
    public SystemColumns<TRow> Of(string written, Func<TRow, object?> value)
    {
        var (name, type, nullable) = Read(written);
        _all.Add(new SystemColumn(name, type, nullable, row => value((TRow)row)));
        return this;
    }

    /// <summary>Columns with the same value in every row: what is so of anything ChalkQL lists.</summary>
    public SystemColumns<TRow> Always(string written, object value)
    {
        _all.AddRange(Split(written).Select(Read).Select(c => new SystemColumn(c.Name, c.Type, Nullable: false, _ => value)));
        return this;
    }

    /// <summary>Columns nothing here gives a value, since ChalkQL has none or does not tell it: NULL in every row.</summary>
    public SystemColumns<TRow> Null(string written)
    {
        _all.AddRange(Split(written).Select(Read).Select(c => new SystemColumn(c.Name, c.Type, Nullable: true, Value: null)));
        return this;
    }

    /// <summary>The columns of another table of the same rows.</summary>
    public SystemColumns<TRow> And(Func<SystemColumns<TRow>, SystemColumns<TRow>> more) => more(this);

    /// <summary>The columns of a list, whose types may have a comma of their own.</summary>
    private static IEnumerable<string> Split(string written)
    {
        var from = 0;
        var depth = 0;
        for (var i = 0; i < written.Length; i++)
        {
            depth += written[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (written[i] == ',' && depth == 0)
            {
                yield return written[from..i];
                from = i + 1;
            }
        }

        yield return written[from..];
    }

    private static (string Name, SystemType Type, bool Nullable) Read(string written)
    {
        var parts = written.Trim().Split(' ', 2);
        var nullable = parts[1].EndsWith('?');
        return (parts[0], SystemType.Of(nullable ? parts[1][..^1] : parts[1]), nullable);
    }
}
