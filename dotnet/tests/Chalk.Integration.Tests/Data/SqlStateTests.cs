using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// Every ChalkQL error answers <see cref="DbException.SqlState"/> from its code (design 83 §11.7, D380):
/// the class a tool, a retry policy or OpenTelemetry reads, through the engine and through ADO.NET; and
/// a host's own error that carries a SQLSTATE passes through.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SqlStateTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A refusal through ADO.NET answers its code's SQLSTATE: syntax, an unknown name, a value.</summary>
    [Fact]
    public async Task A_refusal_through_ADO_NET_answers_its_codes_sqlstate()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();

        Assert.Equal(("SqlSyntax", "42601"), Refused(connection, "SELEC Id FROM trades"));
        Assert.Equal(("SqlValidation", "42000"), Refused(connection, "SELECT nope FROM trades"));
        Assert.Equal(("ParameterBinding", "22023"), Refused(connection, "SELECT Id FROM trades WHERE Id = @id", ("id", "seven")));
    }

    /// <summary>Every access refusal is <c>42501</c>, whichever rule refused it; the code says which.</summary>
    [Fact]
    public async Task An_access_refusal_is_42501()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar,
            entitlement: new TableEntitlementDescriptor
            {
                Columns =
                [
                    new ColumnEntitlementDescriptor
                    {
                        Column = 2,
                        Otherwise = Disclosure.AggregateOnly,
                        AggregateOnlyFunctions = ["SUM"],
                    },
                ],
            });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        await using var connection = entitled.OpenConnection();
        connection.Context = RequestContext.Empty.With("desk", 1);

        var (code, state) = Refused(connection, "SELECT Id, Qty FROM trades");

        Assert.Equal("42501", state);
        Assert.Equal(ChalkErrorCodes.PopulationOnly, code);
    }

    /// <summary>
    /// A host function's own error passes its SQLSTATE through the execution's error, as a database
    /// provider's would; one that carries none answers <c>38000</c>, an external routine's failure.
    /// </summary>
    [Fact]
    public async Task A_host_errors_own_sqlstate_passes_through()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources =
                [
                    new PocoSourceBuilder("mem")
                        .AddTable("items", Enumerable.Range(1, 4).Select(i => new Item(i)).ToArray())
                        .AddFunction("checked", f => f.Scalar<int, int>("x").Strict().Client())
                        .Build(),
                ],
                Functions = registry => registry.AddScalar<int, int>("checked", Checked),
                Planner = sidecar.CreatePlanner(),
            },
            Ct);

        var own = await Assert.ThrowsAnyAsync<ChalkException>(() => RunAsync(engine, "SELECT checked(Id) FROM items WHERE Id = 3"));
        var plain = await Assert.ThrowsAnyAsync<ChalkException>(() => RunAsync(engine, "SELECT checked(Id) FROM items WHERE Id = 4"));

        Assert.Equal(ChalkErrorCodes.ExecutionFailed, own.Code);
        Assert.Equal("P0001", own.SqlState);
        Assert.Equal(ChalkErrorCodes.ExecutionFailed, plain.Code);
        Assert.Equal("38000", plain.SqlState);
    }

    /// <summary>
    /// The errors raised outside a statement answer theirs too, and the two that derive from framework
    /// types carry theirs as a property.
    /// </summary>
    [Fact]
    public void Errors_raised_outside_a_statement_answer_theirs()
    {
        Assert.Equal("08006", new PlannerUnavailableException("unix:/tmp/none.sock", "refused").SqlState);
        Assert.Equal("57014", new CommandTimeoutException(TimeSpan.FromSeconds(1), null).SqlState);
        Assert.Equal("28000", new ContextRequiredException(["user"]).SqlState);
        Assert.Equal("57014", new PlanningCancelledException(PlanningState.Unknown, CancellationToken.None).SqlState);
        Assert.Equal("42501", new Chalk.Sources.PolicyIndeterminateException("main.trades", Guid.NewGuid(), null).SqlState);
        Assert.Equal("22012", new Chalk.Sources.PolicyIndeterminateException("main.trades", Guid.NewGuid(), "22012").SqlState);
    }

    private static (string? Code, string? SqlState) Refused(
        ChalkConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new ChalkCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var refused = Assert.ThrowsAny<ChalkException>(() => command.ExecuteScalar());
        Assert.IsAssignableFrom<DbException>(refused);
        return (refused.Code, refused.SqlState);
    }

    private static async Task RunAsync(ChalkEngine engine, string sql)
    {
        await foreach (var batch in engine.QueryAsync(sql, ct: Ct))
        {
            batch.Dispose();
        }
    }

    private static int Checked(int x) => x switch
    {
        3 => throw new ProviderError("P0001", "raised by the host"),
        4 => throw new InvalidOperationException("refused by the host"),
        _ => x,
    };

    private sealed record Item(int Id);

    /// <summary>A provider's error, as a database driver raises one: a <see cref="DbException"/> with a SQLSTATE.</summary>
    private sealed class ProviderError(string sqlState, string message) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }
}
