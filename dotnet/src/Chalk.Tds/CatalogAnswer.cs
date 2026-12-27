using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// A small result the endpoint makes itself: its name, for the log, its columns, and its rows' values in the
/// columns' order. A timestamp column is for what ChalkQL has no value of, such as the day a table was made, and
/// is always null.
/// </summary>
internal sealed record CatalogAnswer(string Name, IReadOnlyList<(string Name, TypeKind Kind)> Columns, IReadOnlyList<object?[]> Rows)
{
    private static readonly TimestampType Stamp = new(TimeUnit.Microsecond, (string?)null);

    /// <summary>A result with no rows, or with those given.</summary>
    public static CatalogAnswer Of(string name, (string Name, TypeKind Kind)[] columns, params object?[][] rows) => new(name, columns, rows);

    /// <summary>The columns wanted, in the order wanted: how an adapter gives a client the shape it reads.</summary>
    public CatalogAnswer Select(string name, params AnswerColumn[] wanted)
    {
        var at = wanted.Select(w => w.From is null ? -1 : IndexOf(w.From)).ToArray();
        return new CatalogAnswer(
            name,
            [.. wanted.Select((w, i) => (w.Name, w.Kind ?? (at[i] < 0 ? TypeKind.String : Columns[at[i]].Kind)))],
            [.. Rows.Select(row => wanted.Select((w, i) => w.Of(at[i] < 0 ? null : row[at[i]])).ToArray())]);
    }

    /// <summary>The rows ordered by these columns, in turn; a null comes first, as SQL Server puts it.</summary>
    public CatalogAnswer OrderedBy(params string[] columns)
    {
        var at = columns.Select(IndexOf).ToArray();
        return this with
        {
            Rows = [.. Rows.Order(Comparer<object?[]>.Create((a, b) =>
                at.Select(i => a[i] is string x && b[i] is string y ? string.CompareOrdinal(x, y) : Comparer<object>.Default.Compare(a[i], b[i]))
                    .FirstOrDefault(order => order != 0)))],
        };
    }

    /// <summary>Where a column is.</summary>
    public int IndexOf(string column)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            if (Columns[i].Name == column)
            {
                return i;
            }
        }

        throw new InvalidOperationException($"The answer '{Name}' has no column {column}.");
    }

    /// <summary>The columns as they are sent, and the rows as one batch.</summary>
    public (IReadOnlyList<TdsColumn> Columns, RecordBatch Rows) Build()
    {
        var arrays = new IArrowArray[Columns.Count];
        var fields = new Field[Columns.Count];
        for (var c = 0; c < arrays.Length; c++)
        {
            (arrays[c], ArrowType type) = Columns[c].Kind switch
            {
                TypeKind.String => (Values<string, StringArray.Builder>(c, new(), (b, v) => b.Append(v), b => b.AppendNull()).Build(), StringType.Default),
                TypeKind.I16 => (Values<short, Int16Array.Builder>(c, new(), (b, v) => b.Append(v), b => b.AppendNull()).Build(), Int16Type.Default),
                TypeKind.I32 => (Values<int, Int32Array.Builder>(c, new(), (b, v) => b.Append(v), b => b.AppendNull()).Build(), Int32Type.Default),
                TypeKind.I64 => (Values<long, Int64Array.Builder>(c, new(), (b, v) => b.Append(v), b => b.AppendNull()).Build(), Int64Type.Default),
                TypeKind.Bool => (Values<bool, BooleanArray.Builder>(c, new(), (b, v) => b.Append(v), b => b.AppendNull()).Build(), BooleanType.Default),
                TypeKind.Timestamp => ((IArrowArray)Values<DateTimeOffset, TimestampArray.Builder>(
                    c, new(Stamp), (_, _) => throw new NotSupportedException("An answer's timestamps are null."), b => b.AppendNull()).Build(), (ArrowType)Stamp),
                _ => throw new NotSupportedException($"An answer has no column of {Columns[c].Kind} yet."),
            };
            fields[c] = new Field(Columns[c].Name, type, nullable: true);
        }

        return (
            [.. Columns.Select(c => TdsTypes.Column(c.Name, new ChalkType(c.Kind, Nullable: true)))],
            new RecordBatch(new Schema(fields, metadata: null), arrays, Rows.Count));
    }

    private TBuilder Values<T, TBuilder>(int column, TBuilder builder, Action<TBuilder, T> append, Action<TBuilder> appendNull)
    {
        foreach (var row in Rows)
        {
            switch (row[column])
            {
                case null:
                    appendNull(builder);
                    break;
                case T value:
                    append(builder, value);
                    break;
                case var other:
                    throw new InvalidOperationException(
                        $"The answer '{Name}' has a {other.GetType().Name} in {Columns[column].Name}, which is {Columns[column].Kind}.");
            }
        }

        return builder;
    }
}

/// <summary>
/// A column an adapter wants of an answer: its name there, and where it comes from. One that comes from nothing
/// is null in every row.
/// </summary>
internal sealed record AnswerColumn(string Name, string? From)
{
    /// <summary>The type the client reads it as, where that is not the one it has.</summary>
    public TypeKind? Kind { get; init; }

    /// <summary>What becomes of each value.</summary>
    public Func<object?, object?> Of { get; init; } = value => value;

    /// <summary>A column of the same name.</summary>
    public static implicit operator AnswerColumn(string name) => new(name, name);

    /// <summary>A column by another name.</summary>
    public static implicit operator AnswerColumn((string From, string Name) renamed) => new(renamed.Name, renamed.From);

    /// <summary>A small number as an <c>int</c>.</summary>
    public static AnswerColumn Wider(string from, string name) => new(name, from) { Kind = TypeKind.I32, Of = value => value is short small ? (int)small : value };
}
