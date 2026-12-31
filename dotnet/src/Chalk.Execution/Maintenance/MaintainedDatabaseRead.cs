using Chalk.Catalog;
using Chalk.Execution.Operators;
using Chalk.Execution.Vectors;
using Chalk.Sources;
using ArrowSchema = Apache.Arrow.Schema;

namespace Chalk.Execution.Maintenance;

/// <summary>
/// A read of a database in a maintained plan (design 100 §6): a scan, or a query pushed to it. No
/// database says what changed in its tables, so the read is made whole, when the view is made and once a
/// refresh has named one of its tables, and compared with the read before it. In every other update the
/// database is not asked, and the read gives nothing.
/// </summary>
/// <remarks>
/// The rows are the view's own, which keeps them for as long as they stand (D340), and are held here by
/// reference rather than a second time. So a plan that starts again from nothing, after an update that
/// failed or for a new plan, starts from them and asks no database again.
/// </remarks>
internal sealed class DatabaseReadState : IMaintainedState
{
    public DatabaseReadState(OperatorFactory body, IReadOnlyList<ChalkType> types, int batchSize)
    {
        Body = body;
        Types = types;
        Difference = new ChangeSet(types);
        Output = new ChangeWriter(types, batchSize);
    }

    public OperatorFactory Body { get; }

    public IReadOnlyList<ChalkType> Types { get; }

    /// <summary>The read whose rows the plan has been given, or null before the first.</summary>
    public KeptRead? Given { get; private set; }

    /// <summary>Scratch for the difference between two reads, let go after each.</summary>
    public ChangeSet Difference { get; }

    public ChangeWriter Output { get; }

    /// <summary>The rows themselves are counted where the view keeps them.</summary>
    public long Bytes => Difference.Bytes + Output.Bytes;

    /// <summary>Makes <paramref name="read"/> the one the plan has been given.</summary>
    public void Give(KeptRead read)
    {
        read.Hold();
        Given?.LetGo();
        Given = read;
    }

    public void Discard()
    {
        Given?.LetGo();
        Given = null;
        Difference.Clear();
        Output.Clear();
    }

    public void Trim()
    {
        Difference.Trim();
        Output.Trim();
    }
}

/// <summary>The changes of a <see cref="DatabaseReadState"/>.</summary>
internal sealed class DatabaseReadChanges : MaintainedOperator
{
    private readonly DatabaseReadState _state;
    private readonly IKeptReadOperator _body;
    private readonly ColumnarBatch _batch;
    private readonly ColumnView[]?[] _children;

    public DatabaseReadChanges(
        OperatorContext context, string path, ArrowSchema schema, IReadOnlyList<ChalkType> types, DatabaseReadState state)
        : base(context, path, schema, types)
    {
        _state = state;
        _body = (IKeptReadOperator)state.Body(context);
        _batch = NewOutput(state.Types);
        _children = ArrowBatchViews.ChildHolders(state.Types);
    }

    protected override ValueTask DisposeCoreAsync() => _body.DisposeAsync();

    protected override async ValueTask<ChangeWriter> ComputeAsync(CancellationToken ct)
    {
        var output = _state.Output;
        output.Clear();
        var read = _body.Standing();
        if (read is null)
        {
            await foreach (var batch in _body.ExecuteAsync(ct).ConfigureAwait(false))
            {
                // Kept by the view as it arrives, and read from there.
                _ = batch;
            }

            read = _body.Whole ?? throw new InvalidOperationException("a maintained view's read of a database was not kept.");
        }

        if (ReferenceEquals(read, _state.Given))
        {
            return output;
        }

        if (_state.Given is not { } before)
        {
            foreach (var batch in read.Batches)
            {
                ct.ThrowIfCancellationRequested();
                ArrowBatchViews.Fill(_batch, batch, _state.Types, _children);
                for (var i = 0; i < _batch.Count; i++)
                {
                    output.Write(_batch.Columns, _batch.RowAt(i), +1);
                }
            }
        }
        else
        {
            // The new rows with the old taken out: what is left over either way is what changed.
            var difference = _state.Difference;
            difference.Clear();
            Add(difference, read, +1, ct);
            Add(difference, before, -1, ct);
            difference.Seal();
            for (var row = 0; row < difference.Count; row++)
            {
                if (difference.Weight(row) is not 0 and var weight)
                {
                    output.Write(difference.Columns, row, weight);
                }
            }

            // It held both reads whole, and the next may be a long time coming.
            difference.Trim();
        }

        _state.Give(read);
        return output;
    }

    private void Add(ChangeSet into, KeptRead read, long weight, CancellationToken ct)
    {
        foreach (var batch in read.Batches)
        {
            ct.ThrowIfCancellationRequested();
            ArrowBatchViews.Fill(_batch, batch, _state.Types, _children);
            into.AddRows(_batch, weight);
        }
    }
}
