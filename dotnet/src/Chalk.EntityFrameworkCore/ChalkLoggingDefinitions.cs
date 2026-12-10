using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Chalk.EntityFrameworkCore;

/// <summary>EF Core's relational log messages, with none of the provider's own.</summary>
internal sealed class ChalkLoggingDefinitions : RelationalLoggingDefinitions;
