using Chalk.Client;

namespace Chalk.Data;

/// <summary>How a <see cref="ChalkDataSource"/> prepares and keeps its commands' statements.</summary>
public sealed record ChalkDataSourceOptions
{
    /// <summary>
    /// How many prepared statements the data source keeps, the least recently used dropped first.
    /// 0 keeps none, so every execution prepares. 256 by default.
    /// </summary>
    public int StatementCacheSize { get; init; } = 256;

    /// <summary>
    /// The options every statement is prepared with: its SQL conformance, function libraries, pushdown
    /// and the rest. <see cref="PrepareOptions.ParameterTypes"/> must be left unset, since each command
    /// declares its own from its parameters.
    /// </summary>
    public PrepareOptions Prepare { get; init; } = new();
}
