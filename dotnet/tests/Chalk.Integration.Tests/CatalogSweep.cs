using System.Globalization;

namespace Chalk.Integration.Tests;

/// <summary>
/// How much of the rule the catalogs are kept apart by is checked in a run. Checking every statement
/// against every variation, however it is run, takes about half an hour, so a run checks a part that has
/// each variation, each way and every statement in it.
/// </summary>
/// <remarks>
/// Set <c>CHALK_CATALOG_SWEEP=1</c> to check it all, which a change to how a statement over several
/// catalogs is planned should be. <c>CHALK_CATALOG_SWEEP=11,12</c> does the same, with random statements
/// written from those seeds.
/// </remarks>
internal static class CatalogSweep
{
    private static readonly string Asked = Environment.GetEnvironmentVariable("CHALK_CATALOG_SWEEP") ?? string.Empty;

    public static bool Whole => Asked.Length > 0;

    /// <summary>The seeds asked for, or none.</summary>
    public static int[] Seeds =>
        Asked is "" or "1" ? [] : [.. Asked.Split(',').Select(seed => int.Parse(seed, CultureInfo.InvariantCulture))];

    /// <summary>All of <paramref name="every"/> in a whole sweep, and otherwise each <paramref name="nth"/>, from one place or another.</summary>
    public static T[] Some<T>(IReadOnlyList<T> every, int nth, int from = 0) =>
        Whole ? [.. every] : [.. every.Where((_, at) => at % nth == from % nth)];
}
