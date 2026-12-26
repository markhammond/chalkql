using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Ir;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// ChalkQL runs queries, so a statement that changes data is refused in ChalkQL's words wherever it is sent
/// (F407): to the engine, to the entitled engine, and as an ADO.NET command that is read. Before, the
/// planner looked for a way to run it and answered with Calcite's list of rules that did not apply.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class DataChangeRefusalTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Changes => new()
    {
        { "INSERT", "INSERT INTO trades (Id, Symbol) VALUES (100, 'X')" },
        { "INSERT", "INSERT INTO trades (Id, Symbol) SELECT Id + 100, Symbol FROM trades" },
        { "UPDATE", "UPDATE trades SET Symbol = 'X' WHERE Id = 1" },
        { "DELETE", "DELETE FROM trades WHERE Id = @id" },
        { "MERGE", "MERGE INTO trades AS t USING trades AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET Symbol = s.Symbol" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_statement_that_changes_data_is_refused_by_name(string name, string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);

        Refused(name, await Assert.ThrowsAsync<PlanningException>(() => desk.Engine.PrepareAsync(sql, ct: Ct).AsTask()));
        Refused(name, await ReadAsync(desk.DataSource, sql, RequestContext.Empty));
    }

    /// <summary>
    /// Under a policy too, and the same whether or not the table is there, so the refusal says nothing of it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_statement_that_changes_data_is_refused_by_name_under_a_policy(string name, string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" });
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        var context = RequestContext.Empty.With("desk", 1);

        var known = await ReadAsync(entitled, sql, context);
        var unknown = await ReadAsync(entitled, sql.Replace("trades", "nowhere", StringComparison.Ordinal), context);

        Refused(name, known);
        Assert.Equal(known.Message, unknown.Message);
    }

    /// <summary>A query over the same rows still runs.</summary>
    [Fact]
    public async Task A_query_still_runs()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("WITH t AS (SELECT Id FROM trades) SELECT COUNT(*) FROM t", connection);

        Assert.True(Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture) > 0);
    }

    private static void Refused(string name, Exception failure)
    {
        var refusal = Assert.IsAssignableFrom<PlanningException>(failure);
        Assert.Equal(ChalkErrorCodes.UnsupportedStatement, refusal.Code);
        Assert.Contains($"The {name} statement is not supported", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("never changes data", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rules", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>What reading the statement as a command raises: the planner's refusal, which is a <see cref="DbException"/>.</summary>
    private static async Task<Exception> ReadAsync(ChalkDataSource source, string sql, RequestContext context)
    {
        await using var connection = source.CreateConnection();
        connection.Context = context;
        await connection.OpenAsync(Ct);
        await using var command = new ChalkCommand(sql, connection);
        if (sql.Contains("@id", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("id", 1);
        }

        var raised = await Assert.ThrowsAnyAsync<DbException>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(Ct);
        });
        Assert.Equal("0A000", raised.SqlState);
        return raised;
    }
}
