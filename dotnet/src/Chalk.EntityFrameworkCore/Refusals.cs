namespace Chalk.EntityFrameworkCore;

/// <summary>
/// What the provider refuses, each by name, with what to do instead (design 83 §3.6): ChalkQL reads
/// across its sources and changes none of them.
/// </summary>
internal static class Refusals
{
    /// <summary>What a refused write says, at <c>SaveChanges</c> or when <c>ExecuteUpdate</c> is translated.</summary>
    public const string NoWrites =
        "ChalkQL has no statements that change data. Change data through its source, with a DbContext on "
        + "the source's own provider; this one reads across every source.";

    public static NotSupportedException SaveChanges() =>
        new($"SaveChanges has changes to send, and {NoWrites}");

    public static NotSupportedException Migrations() =>
        new("ChalkQL has no migrations: its tables are its sources' own, and change in them. Migrate the "
            + "source through its own provider.");

    public static NotSupportedException Schema(string what) =>
        new($"ChalkQL has no schema to {what}: its tables are its sources' own. Create or delete them "
            + "through the source's own provider.");

    public static InvalidOperationException ArrayParameters() =>
        new("ChalkQL binds a list as one parameter per element, so ParameterTranslationMode.Parameter, a list "
            + "as one array parameter, is not supported. Leave the default, MultipleParameters, or use "
            + "Constant.");

    public static ArgumentException NotAChalkConnection(Type type) =>
        new($"UseChalk takes a ChalkConnection, made by a ChalkDataSource, and was given a {type.Name}. Pass "
            + "the data source, or a connection it made.",
            "connection");

    public static InvalidOperationException NoDataSource() =>
        new("The ChalkQL provider has neither a data source nor a connection: configure it with "
            + "UseChalk(dataSource) or UseChalk(connection).");
}
