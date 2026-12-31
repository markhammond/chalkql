using System.Globalization;
using Chalk.Incremental;

namespace Chalk.Integration.Tests;

/// <summary>Standing views of a number, <c>k</c>, and two short values, <c>v</c> and <c>w</c>, over a <see cref="CatalogWorld"/>.</summary>
internal static class CatalogViews
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static ViewOptions<int, Pair> Options(
        ViewMaintenance maintenance,
        ViewPlanSwap swap = ViewPlanSwap.AtNextUpdate,
        IReadOnlyDictionary<string, object?>? rebindable = null) => new()
    {
        Key = ["k"],
        Parameters = rebindable,
        Rebindable = rebindable is null ? null : [.. rebindable.Keys.Select(name => new RebindableParameter(name))],
        LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
        DatabaseReads = ViewDatabaseReads.WhenRefreshed,
        Maintenance = maintenance,
        PlanSwap = swap,
        Map = static (in ViewRow row, out int key, out Pair value) =>
        {
            key = Convert.ToInt32(row.GetValue(0), CultureInfo.InvariantCulture);
            value = new Pair { V = Packed(row.GetValue(1)), W = Packed(row.GetValue(2)) };
        },
    };

    /// <summary>A value of eight characters or fewer as a number: a view's row holds no reference.</summary>
    private static ulong Packed(object? value)
    {
        var text = Convert.ToString(value ?? "NULL", CultureInfo.InvariantCulture)!;
        Assert.InRange(text.Length, 1, 8);
        return text.Aggregate(0UL, (packed, letter) => (packed << 8) | (byte)letter);
    }

    private static string Unpacked(ulong packed) =>
        string.Concat(Enumerable.Range(0, 8).Select(at => (char)((packed >> (56 - (at * 8))) & 0xFF)).Where(letter => letter != 0));

    /// <summary>The view's rows, by key.</summary>
    public static string[] Held(StandingView<int, Pair> view)
    {
        var rows = new Rows();
        var cursor = ViewCursor.Start;
        Assert.Equal(DrainOutcome.Complete, view.Drain(ref cursor, rows));
        return [.. rows.Held.Select(row => $"{row.Key}|{Unpacked(row.Value.V)}|{Unpacked(row.Value.W)}")];
    }

    internal struct Pair
    {
        public ulong V;
        public ulong W;
    }

    private sealed class Rows : IViewSink<int, Pair>
    {
        public SortedDictionary<int, Pair> Held { get; } = [];

        public void Reset() => Held.Clear();

        public void Upsert(in int key, in Pair row) => Held[key] = row;

        public void Delete(in int key) => Held.Remove(key);

        public void Commit(long version, uint checksum)
        {
        }
    }
}
