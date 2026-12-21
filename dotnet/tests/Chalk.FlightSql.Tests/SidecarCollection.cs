using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.FlightSql.Tests;

/// <summary>One planner sidecar for the whole assembly, as the integration suite has it.</summary>
public sealed class SharedSidecar : IAsyncLifetime
{
    private SidecarFixture? _sidecar;

    public SidecarFixture Sidecar =>
        _sidecar ?? throw new InvalidOperationException("the sidecar fixture has not been initialised");

    /// <summary>Non-null when no sidecar could be started; tests report it instead of failing.</summary>
    public string? SkipReason => Sidecar.SkipReason;

    public async ValueTask InitializeAsync() => _sidecar = await SidecarFixture.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (_sidecar is not null)
        {
            await _sidecar.DisposeAsync();
        }
    }

    /// <summary>A planner talking to the shared sidecar. The caller disposes it.</summary>
    public IQueryPlanner CreatePlanner() => Sidecar.CreatePlanner();
}

[CollectionDefinition(Name)]
public sealed class SidecarCollection : ICollectionFixture<SharedSidecar>
{
    public const string Name = "sidecar";
}
