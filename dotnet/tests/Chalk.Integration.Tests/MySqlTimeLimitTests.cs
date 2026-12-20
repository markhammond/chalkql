using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using MySqlConnector;

namespace Chalk.Integration.Tests;

/// <summary>
/// D397 over MySQL 8.4 and 9.7, set up as a host sets up its pool. MySqlConnector's time limits carry
/// only its own error codes — <c>CommandTimeoutExpired</c> for its <c>Default Command Timeout</c>, and
/// <c>QueryTimeout</c> (3024, SQLSTATE HY000) for the server's <c>max_execution_time</c> — so ChalkQL,
/// which names no provider, reports them as the connection's limit only with the host's classifier.
/// A view over a three-way cross join of <c>information_schema.COLUMNS</c> stands in for a slow
/// statement.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class MySqlTimeLimitTests(SharedSidecar sidecar, SharedMySql mysql)
{
    /// <summary>What the guide gives a MySqlConnector host.</summary>
    private static readonly AdoProviderTraits Classified = new()
    {
        IsTimeout = e => e is MySqlException
        {
            ErrorCode: MySqlErrorCode.CommandTimeoutExpired or MySqlErrorCode.QueryTimeout,
        },
    };

    public static TheoryData<string> Lines()
    {
        var lines = new TheoryData<string>();
        foreach (var line in MySqlFixture.Lines)
        {
            lines.Add(line);
        }

        return lines;
    }

    /// <summary>
    /// <c>Default Command Timeout</c> in the connection string governs with no <c>QueryTimeout</c> (before
    /// D397 ChalkQL set thirty seconds over it). Without the classifier it is a provider failure with the
    /// driver's code inside; with it, the connection's limit.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lines))]
    public async Task The_drivers_command_timeout_is_the_connections_with_the_hosts_classifier(string line)
    {
        var (ct, connectionString) = await DatabaseAsync(line);

        var plain = await FailAsync(connectionString + ";Default Command Timeout=1", traits: null, ct);
        var classified = await FailAsync(connectionString + ";Default Command Timeout=1", Classified, ct);

        var failure = Assert.IsType<SourceExecutionException>(plain);
        Assert.Contains(Chain(failure), e => e is MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired });
        Assert.Equal(SourceTimeLimit.Connection, Assert.IsType<SourceTimeoutException>(classified).Limit);
    }

    /// <summary>
    /// The server's <c>max_execution_time</c>, a server default for every new session, raises 3024, which
    /// the classifier makes the connection's limit. Reset afterwards: the server is the fixture's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lines))]
    public async Task The_servers_max_execution_time_is_the_connections_with_the_hosts_classifier(string line)
    {
        var (ct, connectionString) = await DatabaseAsync(line);
        await RunAsync(connectionString, "SET GLOBAL max_execution_time = 500", ct);
        try
        {
            var failure = Assert.IsType<SourceTimeoutException>(await FailAsync(connectionString, Classified, ct));

            Assert.Equal(SourceTimeLimit.Connection, failure.Limit);
            Assert.Null(failure.Timeout);
            Assert.Contains(Chain(failure), e => e is MySqlException { ErrorCode: MySqlErrorCode.QueryTimeout });
        }
        finally
        {
            await RunAsync(connectionString, "SET GLOBAL max_execution_time = 0", CancellationToken.None);
        }
    }

    private async Task<(CancellationToken Ct, string ConnectionString)> DatabaseAsync(string line)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = mysql.Fixture(line);
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        var connectionString = server.CreateDatabase("chalk_time_limit");
        await RunAsync(
            connectionString,
            "DROP VIEW IF EXISTS waits; DROP TABLE IF EXISTS items;"
            + " CREATE TABLE items (id INT NOT NULL PRIMARY KEY);"
            + " INSERT INTO items VALUES (1), (2), (3);"
            + " CREATE VIEW waits AS SELECT i.id FROM items AS i WHERE (SELECT COUNT(*)"
            + " FROM information_schema.COLUMNS AS a, information_schema.COLUMNS AS b, information_schema.COLUMNS AS c) >= 0;",
            ct);
        return (ct, connectionString);
    }

    private async Task<Exception> FailAsync(string connectionString, AdoProviderTraits? traits, CancellationToken ct)
    {
        var profile = MySqlConformanceKitTests.Profile(StringCollation.Locale, equality: false, like: false);
        var builder = new AdoSourceBuilder("my", MySqlConnectorFactory.Instance, connectionString, "my")
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .AddTable("waits", [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }]);
        if (traits is not null)
        {
            builder.Provider(traits);
        }

        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "mysql-time-limit",
            Sources = [builder.Build()],
            Planner = sidecar.CreatePlanner(),
        });
        try
        {
            var prepared = await engine.PrepareAsync("SELECT id FROM waits", ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, ct: ct);
            await foreach (var batch in run.Batches)
            {
                batch.Dispose();
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return failure;
        }

        throw new Xunit.Sdk.XunitException("the statement was not stopped");
    }

    private static async Task RunAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString + ";Allow User Variables=true");
        await connection.OpenAsync(ct);
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static IEnumerable<Exception> Chain(Exception failure)
    {
        for (var at = failure; at is not null; at = at.InnerException)
        {
            yield return at;
        }
    }
}
