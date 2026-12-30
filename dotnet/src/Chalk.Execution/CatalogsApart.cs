using Chalk.Catalog;
using Chalk.Ir;
using Google.Protobuf;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Execution;

/// <summary>
/// That a plan over several catalogs asks each one for itself: every read of a source stands in the
/// part of that source's catalog, and no part reads another or its rows. The planner writes them so;
/// this is what keeps a mistake there from being run.
/// </summary>
internal static class CatalogsApart
{
    /// <summary>Whether the plan's statement reads several catalogs, each in a part of its own.</summary>
    public static bool HasParts(Plan plan)
    {
        for (var i = 0; i < plan.Shared.Count; i++)
        {
            if (plan.Shared[i].Catalog.Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    public static void Check(Plan plan, CatalogContext catalog)
    {
        // Every schema names its catalog or none does.
        if (catalog.Schemas.Count == 0 || catalog.Schemas[0].Catalog.Length == 0)
        {
            return;
        }

        var catalogs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var schema in catalog.Schemas)
        {
            catalogs.TryAdd(schema.SourceId, schema.Catalog);
        }

        // Outside a catalog's part there are reads only where the statement has one catalog.
        var loose = new HashSet<string>(StringComparer.Ordinal);
        Walk(plan.Root, "root", (source, path) => loose.Add(CatalogOf(source, path)), parts: null);
        foreach (var shared in plan.Shared)
        {
            var path = $"shared#{shared.Id}";
            if (shared.Catalog.Length == 0)
            {
                Walk(shared.Rel, path, (source, at) => loose.Add(CatalogOf(source, at)), parts: null);
                continue;
            }

            Walk(
                shared.Rel,
                path,
                (source, at) =>
                {
                    if (CatalogOf(source, at) is var read && read != shared.Catalog)
                    {
                        throw Mixed(at, $"the part of the catalog '{shared.Catalog}' reads the source '{source}' of '{read}'");
                    }
                },
                parts: shared.Catalog);
        }

        if (loose.Count > 1 || (loose.Count == 1 && HasParts(plan)))
        {
            throw Mixed("root", $"a source of {string.Join(" and ", loose.Order().Select(c => $"'{c}'"))} is read outside its catalog's part");
        }

        string CatalogOf(string source, string path) =>
            catalogs.TryGetValue(source, out var name)
                ? name
                : throw Mixed(path, $"it reads the source '{source}', which is in no catalog of this engine");
    }

    /// <summary>
    /// Every source named under <paramref name="message"/>, whatever kind of relation or expression
    /// names it, so one added later is not missed.
    /// </summary>
    private static void Walk(IMessage? message, string path, Action<string, string> read, string? parts)
    {
        if (message is null)
        {
            return;
        }

        if (parts is not null && message is SharedRef other)
        {
            throw Mixed(path, $"the part of the catalog '{parts}' reads the rows of the shared plan {other.Id}");
        }

        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            if (field.IsMap)
            {
                continue;
            }

            var value = field.Accessor.GetValue(message);
            if (field.Name == "source_id" && value is string { Length: > 0 } source)
            {
                read(source, path);
            }
            else if (field.IsRepeated && field.FieldType == Google.Protobuf.Reflection.FieldType.Message)
            {
                foreach (IMessage item in (System.Collections.IEnumerable)value)
                {
                    Walk(item, path, read, parts);
                }
            }
            else if (value is IMessage inner)
            {
                Walk(inner, path, read, parts);
            }
        }
    }

    private static InvalidPlanException Mixed(string path, string what) =>
        new(
            "I-IR-4",
            path,
            $"{what}, and what a catalog is asked depends on the statement and on that catalog alone");
}
