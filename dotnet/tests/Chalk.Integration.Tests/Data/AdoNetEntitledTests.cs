using System.Data;
using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// ChalkQL through ADO.NET under an access policy (design 83 §2.10, D379): the data source wraps the
/// entitled engine, the connection carries the principal's context, and each command is prepared for
/// its shape, so every principal of one shape shares one plan and reads only its own rows.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetEntitledTests(SharedSidecar sidecar)
{
    private const string BySymbol = "SELECT Id, Symbol FROM trades WHERE Symbol <> @skip AND MOD(Id, 3) = 1 ORDER BY Id";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RequestContext DeskOf(int desk) => RequestContext.Empty.With("desk", desk);

    private async Task<(AdoNetDesk Desk, ChalkDataSource Entitled)> DeskAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = await AdoNetDesk.CreateAsync(
            sidecar, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" });
        return (desk, desk.Engine.WithEntitlements().AsDataSource());
    }

    /// <summary>
    /// Two principals on one data source read their own rows, each through a plan made for their context; told to
    /// share, through one plan made for their shared shape.
    /// </summary>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task Each_principal_reads_its_own_rows(bool share, int plans)
    {
        var (desk, asItIs) = await DeskAsync();
        await using var _ = desk;
        await using var __ = asItIs;
        await using var shared = desk.Engine.WithEntitlements().AsDataSource(
            new ChalkDataSourceOptions { CanonicalContext = context => context.Shape() });
        var entitled = share ? shared : asItIs;
        Assert.True(entitled.IsEntitled);

        var odd = await IdsAsync(entitled, DeskOf(1));
        var even = await IdsAsync(entitled, DeskOf(0));

        Assert.Equal([1, 7], odd);
        Assert.Equal([4, 10], even);
        Assert.Equal(plans, entitled.CachedStatements);
    }

    /// <summary>
    /// A connection may choose for itself: one that prepares for its context's shape shares a plan with others
    /// that do, on a data source that plans for each context.
    /// </summary>
    [Fact]
    public async Task A_connection_may_share_a_plan_for_the_shape()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;

        Assert.Equal([1, 7], await IdsAsync(entitled, DeskOf(1), shape: true));
        Assert.Equal([4, 10], await IdsAsync(entitled, DeskOf(0), shape: true));
        Assert.Equal(1, entitled.CachedStatements);
    }

    /// <summary>
    /// The context may change between commands on one connection: each command runs with the context
    /// the connection holds when it starts.
    /// </summary>
    [Fact]
    public async Task The_context_may_change_between_commands()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;
        await using var connection = entitled.OpenConnection();
        await using var command = new ChalkCommand("SELECT COUNT(*) FROM trades", connection);

        connection.Context = DeskOf(1);
        Assert.Equal(6L, command.ExecuteScalar());
        connection.Context = DeskOf(0);
        Assert.Equal(6L, command.ExecuteScalar());
        connection.Context = DeskOf(7);
        Assert.Equal(0L, command.ExecuteScalar());
    }

    /// <summary>
    /// A plan that carries one principal's values is refused to the next. Left on the connection when its context
    /// changed, it once gave the second the first's rows.
    /// </summary>
    [Fact]
    public async Task A_plan_set_for_another_principal_is_refused()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;
        await using var connection = entitled.OpenConnection();
        connection.Context = connection.PreparedFor = DeskOf(1);
        Assert.Equal([1, 7], await IdsAsync(connection));

        connection.Context = DeskOf(0);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => IdsAsync(connection));
        Assert.StartsWith("ChalkConnection.PreparedFor gives 'desk' values that are not the caller's", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith("Set it again whenever Context changes, or set it to null. Nothing was run.", refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, entitled.CachedStatements);

        connection.Context = DeskOf(0).With("team", 5);
        refused = await Assert.ThrowsAsync<InvalidOperationException>(() => IdsAsync(connection));
        Assert.Contains("PreparedFor", refused.Message, StringComparison.Ordinal);

        connection.PreparedFor = null;
        connection.Context = DeskOf(0);
        Assert.Equal([4, 10], await IdsAsync(connection));
    }

    /// <summary>With the context cleared there is nobody to run for, and the plan does not run as the last principal.</summary>
    [Fact]
    public async Task A_plan_set_for_a_principal_is_refused_once_the_context_is_cleared()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;
        await using var connection = entitled.OpenConnection();
        connection.Context = connection.PreparedFor = DeskOf(1);
        Assert.Equal([1, 7], await IdsAsync(connection));

        connection.Context = null;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => IdsAsync(connection));
        Assert.StartsWith("ChalkConnection.PreparedFor gives 'desk', which the caller's context does not bind", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same values are the same principal: in another object, and with a list's rows in another order or
    /// repeated, since a host may tidy a list so that more principals share a plan.
    /// </summary>
    [Fact]
    public async Task A_plan_set_for_the_same_values_runs()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk IN (@ctx.desks)" });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        await using var connection = entitled.OpenConnection();
        connection.Context = DesksOf(1, 0);
        connection.PreparedFor = DesksOf(0, 1);
        Assert.Equal([1, 4, 7, 10], await IdsAsync(connection));
        connection.PreparedFor = DesksOf(0, 1, 1);
        Assert.Equal([1, 4, 7, 10], await IdsAsync(connection));

        connection.PreparedFor = DesksOf(0);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => IdsAsync(connection));
        Assert.Contains("'desks'", refused.Message, StringComparison.Ordinal);
        connection.PreparedFor = DesksOf(0, 1, 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => IdsAsync(connection));
    }

    /// <summary>
    /// Each run is audited with its own actor and purpose. A plan that carries its values serves every request
    /// with the same ones, and once put the first request's name to them all.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_run_of_a_shared_plan_is_audited_as_who_ran_it(bool carriesValues)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var audit = new RecordingAudit();
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk IN (@ctx.desks)" });
        await using var entitled = desk.Engine.WithEntitlements(audit: audit).AsDataSource();
        await using var connection = entitled.OpenConnection();
        foreach (var (actor, purpose) in new[] { ("alice", "billing"), ("bob", "a fraud review"), ("", "") })
        {
            var context = connection.Context = DesksOf([1], actor, purpose);
            connection.PreparedFor = carriesValues ? context : null;
            Assert.Equal([1, 7], await IdsAsync(connection));
        }

        Assert.Equal(1, entitled.CachedStatements);
        Assert.Equal(
            [("alice", "billing", 1), ("bob", "a fraud review", 1), ("", "", 1)],
            audit.Events.Select(e => (e.Actor, e.Purpose, e.ContextListRowCounts["desks"])));
    }

    /// <summary>
    /// A statement over a table the policy reads the context for is refused without one, as a
    /// <see cref="DbException"/> carrying the code a host branches on.
    /// </summary>
    [Fact]
    public async Task A_statement_without_the_context_it_needs_is_refused_as_a_DbException()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;
        await using var connection = entitled.OpenConnection();
        await using var command = new ChalkCommand("SELECT COUNT(*) FROM trades", connection);

        var refused = Assert.ThrowsAny<ChalkException>(() => command.ExecuteScalar());
        Assert.IsAssignableFrom<DbException>(refused);
        Assert.NotNull(refused.Code);
        Assert.Equal(0, entitled.CachedStatements);
    }

    /// <summary>
    /// The catalog's tables, columns and keys are refused under a policy, since nothing yet says which
    /// a context may read across the catalog; a statement's own shape is there with <c>SchemaOnly</c>.
    /// </summary>
    [Fact]
    public async Task The_catalog_collections_are_refused_and_a_statement_shape_is_given()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;
        await using var connection = entitled.OpenConnection();
        connection.Context = DeskOf(1);

        foreach (var collection in new[] { "Tables", "Columns", "Indexes" })
        {
            Assert.Contains("refused under an access policy", Assert.Throws<InvalidOperationException>(() => connection.GetSchema(collection)).Message);
        }

        Assert.NotEmpty(connection.GetSchema().Rows);
        Assert.NotEmpty(connection.GetSchema("DataTypes").Rows);
        await using var command = new ChalkCommand("SELECT Id, Symbol FROM trades", connection);
        await using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        Assert.Equal(["Id", "Symbol"], reader.GetColumnSchema().Select(c => c.ColumnName));
    }

    private static RequestContext DesksOf(params int[] desks) => DesksOf(desks, actor: "", purpose: "");

    private static RequestContext DesksOf(int[] desks, string actor, string purpose) => new()
    {
        Lists = new Dictionary<string, ContextRelation>
        {
            ["desks"] = new()
            {
                Columns = ["desk"],
                Rows = [.. desks.Select(d => (IReadOnlyList<object?>)[d])],
                ColumnTypes = [ChalkType.Int32()],
            },
        },
        Actor = actor,
        Purpose = purpose,
    };

    private sealed class RecordingAudit : IEntitlementsAudit
    {
        public List<EntitlementsAuditEvent> Events { get; } = [];

        public void Executed(EntitlementsAuditEvent audited) => Events.Add(audited);
    }

    private static async Task<List<int>> IdsAsync(ChalkDataSource source, RequestContext context, bool shape = false)
    {
        await using var connection = await source.OpenConnectionAsync(Ct);
        connection.Context = context;
        if (shape)
        {
            connection.PreparedFor = context.Shape();
        }

        return await IdsAsync(connection);
    }

    private static async Task<List<int>> IdsAsync(ChalkConnection connection)
    {
        await using var command = new ChalkCommand(BySymbol, connection);
        command.Parameters.AddWithValue("skip", "GBP");
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }
}
