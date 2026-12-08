using Chalk.Client;
using Chalk.Entitlements;

namespace Chalk.Data;

/// <summary>An engine as an ADO.NET data source (D379).</summary>
public static class ChalkDataSourceExtensions
{
    /// <summary>A data source over <paramref name="engine"/>, which stays the host's to dispose.</summary>
    public static ChalkDataSource AsDataSource(this ChalkEngine engine) => AsDataSource(engine, new ChalkDataSourceOptions());

    /// <summary>A data source over <paramref name="engine"/>, which stays the host's to dispose.</summary>
    public static ChalkDataSource AsDataSource(this ChalkEngine engine, ChalkDataSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return new ChalkDataSource(StatementHost.Of(engine), options);
    }

    /// <summary>
    /// A data source over an engine an access policy wraps: every statement is prepared under the policy,
    /// with the context of the connection it runs on.
    /// </summary>
    public static ChalkDataSource AsDataSource(this EntitledEngine engine) => AsDataSource(engine, new ChalkDataSourceOptions());

    /// <inheritdoc cref="AsDataSource(EntitledEngine)"/>
    public static ChalkDataSource AsDataSource(this EntitledEngine engine, ChalkDataSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return new ChalkDataSource(StatementHost.Of(engine), options);
    }
}
