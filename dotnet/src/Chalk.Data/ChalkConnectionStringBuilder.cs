using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Chalk.Data;

/// <summary>
/// A ChalkQL connection string: <c>Data Source=name</c>, the registered data source to open on, and
/// nothing else. An engine's sources, planner and policy are the host's to build, and cannot be
/// written into a string.
/// </summary>
public sealed class ChalkConnectionStringBuilder : DbConnectionStringBuilder
{
    private const string DataSourceKey = "Data Source";

    public ChalkConnectionStringBuilder()
    {
    }

    public ChalkConnectionStringBuilder(string? connectionString)
    {
        ConnectionString = connectionString ?? string.Empty;
    }

    /// <summary>The name a data source is registered under.</summary>
    [AllowNull]
    public string DataSource
    {
        get => TryGetValue(DataSourceKey, out var value) ? value as string ?? string.Empty : string.Empty;
        set => base[DataSourceKey] = value ?? string.Empty;
    }

    /// <summary><c>Data Source</c> (or <c>DataSource</c>, <c>Server</c>); any other key is refused.</summary>
    [AllowNull]
    public override object this[string keyword]
    {
        get => base[Canonical(keyword)];
        set => base[Canonical(keyword)] = value!;
    }

    private static string Canonical(string keyword) => keyword?.Trim().ToUpperInvariant() switch
    {
        "DATA SOURCE" or "DATASOURCE" or "SERVER" => DataSourceKey,
        _ => throw new ArgumentException(
            $"A ChalkQL connection string names a registered data source with 'Data Source=name', and "
            + $"has no key '{keyword}'. An engine's sources, planner and policy are built in code.",
            nameof(keyword)),
    };
}
