using Chalk.Client;
using Chalk.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql;

/// <summary>
/// What every call of the endpoint shares: the data source statements run through, the engine underneath
/// it, the tables of prepared statements and running results, and the options.
/// </summary>
internal sealed class EndpointState : IAsyncDisposable
{
    public EndpointState(
        ChalkEngine engine,
        ChalkFlightSqlOptions options,
        IDataProtectionProvider protection,
        TimeProvider clock,
        ILoggerFactory loggers)
    {
        Engine = engine;
        Options = options;
        Clock = clock;
        DataSource = options.DataSource is { } dataSource ? engine.AsDataSource(dataSource) : engine.AsDataSource();
        PrepareOptions = (options.DataSource ?? new ChalkDataSourceOptions()).Prepare;
        Handles = new Handles(protection, clock);
        Prepared = new PreparedStatements(options.MaxPreparedStatements, clock);
        Results = new ResultSlots(options.MaxConcurrentResults);
        Log = loggers.CreateLogger(EndpointLog.Category);
    }

    /// <summary>The engine statements are prepared on and run by.</summary>
    public ChalkEngine Engine { get; }

    public ChalkFlightSqlOptions Options { get; }

    public TimeProvider Clock { get; }

    /// <summary>The ADO.NET data source every statement runs through: one statement cache, one set of rules.</summary>
    public ChalkDataSource DataSource { get; }

    /// <summary>The prepare options the data source gives every statement, for the one prepare it cannot make.</summary>
    public PrepareOptions PrepareOptions { get; }

    public Handles Handles { get; }

    public PreparedStatements Prepared { get; }

    public ResultSlots Results { get; }

    public ILogger Log { get; }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();
}
