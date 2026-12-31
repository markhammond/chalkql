using Apache.Arrow;
using Chalk.Ir;

namespace Chalk.Sources;

/// <summary>
/// What a standing view keeps of the reads its statement makes of sources outside the engine's epochs,
/// a database's tables (D340): the batches each read returned, replayed at the view's later updates
/// until a refresh names one of the read's tables. An execution that is not a view's has none, and pays
/// one null test for each such read.
/// </summary>
/// <remarks>
/// Here, beside the execution's arena and read set, because both the executor, which calls it, and
/// the views, which keep, can see this layer; a view does not reach the executor itself.
/// </remarks>
internal interface IReadKeeper
{
    /// <summary>
    /// Said before each execution: the plan it runs. A view moves to new plans, and what it kept for a
    /// read the plan no longer makes is let go.
    /// </summary>
    void Runs(Plan plan);

    /// <summary>
    /// The batches the read at <paramref name="site"/> returned when it last ran bound with
    /// <paramref name="values"/>, if no refresh has named its tables since; otherwise null, and the
    /// read runs. The batches stay the keeper's: the caller only views them.
    /// </summary>
    KeptRead? Replay(ReadSite site, object?[] values);

    /// <summary>
    /// What <see cref="Replay"/> would give, without starting the read where that is nothing: for a
    /// caller that only asks whether what it has of the read still stands.
    /// </summary>
    KeptRead? Standing(ReadSite site, object?[] values);

    /// <summary>Keeps a copy of a batch the read at <paramref name="site"/> returned, in order.</summary>
    void Keep(ReadSite site, object?[] values, RecordBatch batch);

    /// <summary>
    /// The read at <paramref name="site"/> ran to its end, so what was kept of it is the whole read.
    /// A read abandoned part-way never gets here, and is not replayed.
    /// </summary>
    /// <returns>The whole read, or null when the keeper was not keeping it.</returns>
    KeptRead? Kept(ReadSite site, object?[] values);
}

/// <summary>
/// One whole read, as a keeper holds it. The same object for as long as nothing has been read again, so
/// that whoever computed something from it can tell by reference that nothing has changed. Its batches
/// stand until everyone who holds it has let go.
/// </summary>
internal class KeptRead
{
    private int _holders = 1;

    /// <summary>The batches the read returned, in order.</summary>
    public List<RecordBatch> Batches { get; } = [];

    /// <summary>Holds the read beside the keeper, past the time the keeper replaces it.</summary>
    public void Hold() => Interlocked.Increment(ref _holders);

    /// <summary>Lets go of the read, and of its batches where nobody else holds it.</summary>
    public void LetGo()
    {
        if (Interlocked.Decrement(ref _holders) != 0)
        {
            return;
        }

        foreach (var batch in Batches)
        {
            batch.Dispose();
        }

        Batches.Clear();
    }
}

/// <summary>One read of a source outside epochs: what it asks, and the tables it reads.</summary>
internal sealed class ReadSite
{
    private int? _hash;
    private (object Asked, int Hash)? _sent;

    public ReadSite(object asks, string sourceId, IReadOnlyList<(string SourceId, string Table)> tables)
    {
        Asks = asks;
        SourceId = sourceId;
        Tables = tables;
    }

    /// <summary>
    /// What the source is asked: the plan's own <see cref="RemoteQuery"/> or <see cref="Read"/>, equal to
    /// another that says the same. It tells a read from the plan's others, and from what a new plan has in
    /// its place. The operator's path can do neither: it is made of the kinds of operators above, so both
    /// sides of a join have one path, as do the branches of a union.
    /// </summary>
    public object Asks { get; }

    /// <summary>The source it reads.</summary>
    public string SourceId { get; }

    /// <summary>Every table it reads, by source and name: what a refresh would have to name.</summary>
    public IReadOnlyList<(string SourceId, string Table)> Tables { get; }

    /// <summary>Takes two sites for one when they ask the same.</summary>
    public static IEqualityComparer<ReadSite> ByWhatIsAsked { get; } = new Asked();

    /// <summary>
    /// The same, whatever rows the planner expected of either. Those move with a table's numbers, and a
    /// statement planned again for them may still send the query it did.
    /// </summary>
    public static IEqualityComparer<ReadSite> ByWhatIsSent { get; } = new SentAlike();

    /// <summary>What <paramref name="asks"/> asks, without the rows the planner expected of it.</summary>
    public static object WithoutEstimates(object asks)
    {
        if (asks is not RemoteQuery { PushedPlan: not null } query)
        {
            return asks;
        }

        var copy = query.Clone();
        foreach (var rel in PlanWalker.Rels(copy.PushedPlan))
        {
            rel.EstRowCount = 0;
        }

        return copy;
    }

    private (object Asked, int Hash) Sent
    {
        get
        {
            if (_sent is { } sent)
            {
                return sent;
            }

            var asked = WithoutEstimates(Asks);
            _sent = sent = (asked, asked.GetHashCode());
            return sent;
        }
    }

    private sealed class Asked : IEqualityComparer<ReadSite>
    {
        public bool Equals(ReadSite? x, ReadSite? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.Asks.Equals(y.Asks));

        public int GetHashCode(ReadSite site) => site._hash ??= site.Asks.GetHashCode();
    }

    private sealed class SentAlike : IEqualityComparer<ReadSite>
    {
        public bool Equals(ReadSite? x, ReadSite? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.Sent.Asked.Equals(y.Sent.Asked));

        public int GetHashCode(ReadSite site) => site.Sent.Hash;
    }
}
