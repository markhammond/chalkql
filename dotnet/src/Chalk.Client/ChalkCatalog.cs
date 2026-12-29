using Chalk.Catalog;
using Chalk.Sources;

namespace Chalk.Client;

/// <summary>
/// One of an engine's catalogs: sources whose policies and keys belong together, and which no other
/// catalog's data may reach.
/// </summary>
/// <param name="name">
/// What a statement may write before a table's source, as in <c>eu.sales.orders</c>. Unlike every
/// other catalog's name and every source's.
/// </param>
/// <param name="sources">Its sources, each in this catalog alone.</param>
public sealed class ChalkCatalog(string name, IReadOnlyList<ISourceRuntime> sources)
{
    public string Name { get; } =
        string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("a catalog needs a name", nameof(name))
            : name;

    public IReadOnlyList<ISourceRuntime> Sources { get; } =
        sources ?? throw new ArgumentNullException(nameof(sources));

    /// <summary>The engine's sources, each with the name of its catalog, which is empty where it was given no list.</summary>
    internal static IReadOnlyList<(string Catalog, ISourceRuntime Source)> Of(ChalkEngineOptions options)
    {
        if (options.Catalogs.Count == 0)
        {
            return options.Sources.Count == 0
                ? throw new ArgumentException("an engine needs at least one source", nameof(options))
                : [.. options.Sources.Select(source => (string.Empty, source))];
        }

        if (options.Sources.Count > 0)
        {
            throw new ArgumentException(
                "an engine takes Sources, which are one catalog, or Catalogs, and this one was given both. "
                + "Put each source in one of the catalogs.",
                nameof(options));
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var held = new List<(string Catalog, ISourceRuntime Source)>();
        foreach (var catalog in options.Catalogs)
        {
            if (!names.Add(catalog.Name))
            {
                throw new ArgumentException(
                    $"two catalogs are named '{catalog.Name}' (names match case-insensitively)", nameof(options));
            }

            if (catalog.Sources.Count == 0)
            {
                throw new ArgumentException(
                    $"the catalog '{catalog.Name}' has no source, and a catalog needs at least one", nameof(options));
            }

            foreach (var source in catalog.Sources)
            {
                if (held.Find(h => ReferenceEquals(h.Source, source)) is { Source: not null } other)
                {
                    throw new ArgumentException(
                        $"the source '{source.SourceId}' is in the catalog '{other.Catalog}' and again in "
                        + $"'{catalog.Name}', and a source is in one. Two catalogs that read one database take a "
                        + "source each.",
                        nameof(options));
                }

                if (held.Find(h => h.Source.SourceId == source.SourceId) is { Source: not null } same)
                {
                    throw new ArgumentException(
                        $"a source of the catalog '{same.Catalog}' and one of '{catalog.Name}' share the id "
                        + $"'{source.SourceId}', and every source of an engine has its own. Give one of them another "
                        + "where it is built, as the first argument of its builder: "
                        + $"new PocoSourceBuilder(\"{catalog.Name}_{source.SourceId}\").",
                        nameof(options));
                }

                held.Add((catalog.Name, source));
            }
        }

        return held;
    }
}
