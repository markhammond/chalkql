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
    /// Two principals on one data source read their own rows, through one plan prepared for their
    /// shared shape.
    /// </summary>
    [Fact]
    public async Task Each_principal_reads_its_own_rows_through_one_plan()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;
        Assert.True(entitled.IsEntitled);

        var odd = await IdsAsync(entitled, DeskOf(1));
        var even = await IdsAsync(entitled, DeskOf(0));

        Assert.Equal([1, 7], odd);
        Assert.Equal([4, 10], even);
        Assert.Equal(1, entitled.CachedStatements);
    }

    /// <summary>
    /// A connection that prepares for the context itself folds its values into the plan: one plan per
    /// principal, with the same rows.
    /// </summary>
    [Fact]
    public async Task Preparing_for_the_values_gives_each_principal_a_plan_of_its_own()
    {
        var (desk, entitled) = await DeskAsync();
        await using var _ = desk;
        await using var __ = entitled;

        Assert.Equal([1, 7], await IdsAsync(entitled, DeskOf(1), foldValues: true));
        Assert.Equal([4, 10], await IdsAsync(entitled, DeskOf(0), foldValues: true));
        Assert.Equal(2, entitled.CachedStatements);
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

    private static async Task<List<int>> IdsAsync(ChalkDataSource source, RequestContext context, bool foldValues = false)
    {
        await using var connection = await source.OpenConnectionAsync(Ct);
        connection.Context = context;
        if (foldValues)
        {
            connection.PreparedFor = context;
        }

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
