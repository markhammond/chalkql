using System.Collections.Concurrent;

namespace Chalk.Client;

/// <summary>
/// The plans of a statement with its optional values' tests answered (F492): in <c>@id IS NULL OR
/// id = @id</c>, one for NULL and one for a value. Ten such filters come to 1,024 of them, so each is
/// planned when a run first needs it, and at most <see cref="PrepareOptions.PlanCacheSize"/> are kept.
/// </summary>
/// <remarks>
/// <para>
/// A run that finds its plan takes no lock: it looks it up and marks its place used. A run that does not
/// may wait for the planner, and runs that need the same plan together wait for one planning of it.
/// </para>
/// <para>
/// With every place taken, a new plan takes the place SIEVE gives up (Zhang et al., NSDI 2024): a hand
/// goes from the oldest place to the newest, clears the mark of each place used since it last passed,
/// and stops at the first one not used. It does so once in <see cref="Between"/> at most. A cache makes
/// room at every miss, but a miss here costs little, since the statement's own plan answers the same
/// rows, and a planning costs many such runs. A statement that uses more plans than are kept would
/// otherwise plan at nearly every run. A shape run often is also the likeliest to be the one that finds
/// a place to be had.
/// </para>
/// </remarks>
/// <param name="clock">What times when a place may be given up, and how long the planner is left alone.</param>
/// <param name="capacity">
/// How many shapes keep a plan, 1 or more. The lengths of a list that share a plan are one.
/// </param>
internal sealed class AnsweredPlans(TimeProvider clock, int capacity)
{
    /// <summary>The least time between two plans that each take another's place.</summary>
    internal static readonly TimeSpan Between = TimeSpan.FromSeconds(2);

    /// <summary>How long the planner is left alone after it could not be reached.</summary>
    internal static readonly TimeSpan Away = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many plans written for other lengths of a list are kept, over every place: one is quick to
    /// write again, and a statement may meet any length.
    /// </summary>
    private readonly long _mostWritten = 2L * capacity;

    private readonly ConcurrentDictionary<string, Kept> _planned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Kept> _written = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<PreparedQuery.ShapePlan?>>> _planning = new(StringComparer.Ordinal);

    /// <summary>The places by what they are for. Written under <see cref="_gate"/>, and read without it.</summary>
    private readonly ConcurrentDictionary<string, Place> _byKey = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();

    /// <summary>The same places, the oldest first, and where the hand is among them. Under <see cref="_gate"/>.</summary>
    private readonly List<Place> _places = [];

    private int _hand;

    // Both are times of the clock from which something may be done again, 0 until it is first held off.
    private long _roomFrom;
    private long _askFrom;
    private volatile bool _full;

    /// <summary>As many places by the same clock, none of them taken.</summary>
    public AnsweredPlans Afresh() => new(clock, capacity);

    /// <summary>How many places are taken.</summary>
    internal int Count => _byKey.Count;

    /// <summary>The places taken, in no order.</summary>
    internal IEnumerable<Place> Places => _byKey.Values;

    /// <summary>The plan kept for <paramref name="key"/>, marked used, or null.</summary>
    public PreparedQuery.ShapePlan? Find(string key)
    {
        if (!_planned.TryGetValue(key, out var kept) && !_written.TryGetValue(key, out kept))
        {
            return null;
        }

        // Written only when it is not set, so that runs of one plan at once don't pass the mark around.
        if (!kept.Place.Used)
        {
            kept.Place.Used = true;
        }

        return kept.Plan;
    }

    /// <summary>
    /// The place of <paramref name="key"/>, taken now if there is one to be had, or null: the statement's
    /// own plan is to answer this run.
    /// </summary>
    public Place? PlaceOf(string key)
    {
        if (IsBefore(ref _askFrom))
        {
            return null;
        }

        if (_byKey.TryGetValue(key, out var place))
        {
            // Another length of its list, or another run of the plan that is being made for it.
            place.Used = true;
            return place;
        }

        // Asked without the lock first: past the limit, this is what most runs come to.
        if (_full && IsBefore(ref _roomFrom))
        {
            return null;
        }

        lock (_gate)
        {
            if (_byKey.TryGetValue(key, out place))
            {
                place.Used = true;
                return place;
            }

            if (_places.Count >= capacity)
            {
                if (IsBefore(ref _roomFrom))
                {
                    return null;
                }

                GiveUpOne();
                HoldOff(ref _roomFrom, Between);
            }

            place = new Place(key);
            _places.Add(place);
            _byKey[key] = place;
            _full = _places.Count >= capacity;
            return place;
        }
    }

    /// <summary>
    /// The plan for <paramref name="key"/>, from <paramref name="make"/>. Runs that ask for it together
    /// share one call: <paramref name="ct"/> ends this run's wait, and not the planning, which others may
    /// be waiting for. A failure is every waiting run's, and nothing is kept, so a later run asks again.
    /// Null while the planner is left alone.
    /// </summary>
    public Task<PreparedQuery.ShapePlan?> MakeAsync(
        string key, Place place, Func<Task<(PreparedQuery.ShapePlan Plan, bool Written)>> make, CancellationToken ct) =>
        _planning
            .GetOrAdd(
                key,
                static (key, with) => new Lazy<Task<PreparedQuery.ShapePlan?>>(
                    () => Heard(with.Plans.MakeAndKeepAsync(key, with.Place, with.Make)),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                (Plans: this, Place: place, Make: make))
            .Value.WaitAsync(ct);

    /// <summary>
    /// The same task, whose failure is not reported as one nobody heard of when every run waiting for it
    /// has been cancelled.
    /// </summary>
    private static Task<PreparedQuery.ShapePlan?> Heard(Task<PreparedQuery.ShapePlan?> making)
    {
        _ = making.ContinueWith(
            static failed => failed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return making;
    }

    /// <summary>
    /// Makes the plan and keeps it, once for all the runs that wait for it. Null while the planner is left
    /// alone.
    /// </summary>
    /// <remarks>
    /// Each way out ends the shared planning under <see cref="_gate"/>, with what becomes of the place. So a
    /// run that has its place before then has this plan in it, and one that has it after plans anew (F552).
    /// </remarks>
    private async Task<PreparedQuery.ShapePlan?> MakeAndKeepAsync(
        string key, Place place, Func<Task<(PreparedQuery.ShapePlan Plan, bool Written)>> make)
    {
        lock (_gate)
        {
            // A run that looked just before this plan was kept, and came here just after it was made.
            if (Find(key) is { } kept)
            {
                _planning.TryRemove(key, out _);
                return kept;
            }
        }

        // Or had its place just before the planner went away, and came here just after (F523).
        if (IsBefore(ref _askFrom))
        {
            GiveUp(key, place);
            return null;
        }

        PreparedQuery.ShapePlan plan;
        bool written;
        try
        {
            (plan, written) = await make().ConfigureAwait(false);
        }
        catch
        {
            GiveUp(key, place);
            throw;
        }

        Keep(key, place, plan, written);
        return plan;
    }

    /// <summary>
    /// Keeps <paramref name="plan"/> in the place its shape has now, unless it has none. That may not be
    /// <paramref name="asked"/>, the place it was made for: a shape can lose its place while its plan is
    /// made, and have a new one from a later run, which waits for this plan.
    /// </summary>
    private void Keep(string key, Place asked, PreparedQuery.ShapePlan plan, bool written)
    {
        lock (_gate)
        {
            _planning.TryRemove(key, out _);
            if (!_byKey.TryGetValue(asked.Key, out var place))
            {
                return;
            }

            place.Lengths ??= asked.Lengths;
            if (written && _written.Count >= _mostWritten)
            {
                _written.Clear();
            }

            (written ? _written : _planned)[key] = new Kept(plan, place);
        }
    }

    /// <summary>
    /// Asks for no plan for a while: the planner could not be reached, and a run should not wait to find
    /// that out again. Called while the planning that found it out is still the one runs share, so that
    /// none starts another in between (F523).
    /// </summary>
    public void HoldOff() => HoldOff(ref _askFrom, Away);

    /// <summary>Moves the hand to the first place not used since it last passed, and gives that one up.</summary>
    private void GiveUpOne()
    {
        // Twice around clears every mark there was. Runs may set them again behind the hand, so the hand
        // stops there whatever it finds.
        for (var step = 0; step < 2 * _places.Count; step++)
        {
            if (_hand >= _places.Count)
            {
                _hand = 0;
            }

            if (!_places[_hand].Used)
            {
                break;
            }

            _places[_hand++].Used = false;
        }

        GiveUpAt(_hand < _places.Count ? _hand : 0);
    }

    /// <summary>
    /// Gives up the place that the shape of <paramref name="asked"/> has now, if it has no plan to keep, so
    /// that another shape may have it.
    /// </summary>
    private void GiveUp(string key, Place asked)
    {
        lock (_gate)
        {
            _planning.TryRemove(key, out _);
            if (_byKey.TryGetValue(asked.Key, out var place) && _planned.Values.All(kept => kept.Place != place))
            {
                GiveUpAt(_places.IndexOf(place));
            }
        }
    }

    private void GiveUpAt(int at)
    {
        var place = _places[at];
        _places.RemoveAt(at);
        if (at < _hand)
        {
            _hand--;
        }

        _byKey.TryRemove(place.Key, out _);
        _full = false;
        foreach (var plans in new[] { _planned, _written })
        {
            foreach (var (key, kept) in plans)
            {
                if (kept.Place == place)
                {
                    plans.TryRemove(key, out _);
                }
            }
        }
    }

    private bool IsBefore(ref long from) => Volatile.Read(ref from) is not 0 and var at && clock.GetTimestamp() < at;

    private void HoldOff(ref long from, TimeSpan time) =>
        Volatile.Write(ref from, clock.GetTimestamp() + (long)(time.TotalSeconds * clock.TimestampFrequency));

    /// <summary>A shape that keeps a plan, or a list's lengths that share one.</summary>
    internal sealed class Place(string key)
    {
        private volatile bool _used;
        private volatile PreparedQuery.PlannedLengths? _lengths;

        public string Key => key;

        /// <summary>Whether a run has had a plan of this place since the hand last passed it.</summary>
        public bool Used
        {
            get => _used;
            set => _used = value;
        }

        /// <summary>The plan the plans for a list's other lengths are written from (D409).</summary>
        public PreparedQuery.PlannedLengths? Lengths
        {
            get => _lengths;
            set => _lengths = value;
        }
    }

    private sealed record Kept(PreparedQuery.ShapePlan Plan, Place Place);
}
