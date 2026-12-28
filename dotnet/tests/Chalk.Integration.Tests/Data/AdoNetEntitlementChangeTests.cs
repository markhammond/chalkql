using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// The policy over a table changes while the data source holds plans made before. The next command on an open
/// connection runs under the policy that holds now, and nobody has to say that anything changed.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetEntitlementChangeTests(SharedSidecar sidecar)
{
    private const string Ids = "SELECT Id FROM trades ORDER BY Id";

    private static readonly int?[] Odd = [1, 3, 5, 7, 9, 11];

    private static readonly TableEntitlementDescriptor ByDesk = new() { RowPredicate = "Desk IN (@ctx.desks)" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What a host prepares for: the context's shape, its values, or its values with the user left open.</summary>
    public static TheoryData<string> PreparedFor => ["shape", "values", "user open"];

    private static void Set(ChalkConnection connection, string preparedFor)
    {
        var caller = connection.Context = Caller(1);
        connection.PreparedFor = preparedFor switch
        {
            "shape" => null,
            "values" => caller,
            _ => caller.Shape(["user"]),
        };
    }

    private static RequestContext Caller(params int[] desks) => new()
    {
        Scalars = new Dictionary<string, object?> { ["user"] = 1 },
        Lists = new Dictionary<string, ContextRelation>
        {
            ["desks"] = new()
            {
                Columns = ["desk"],
                Rows = [.. desks.Select(d => (IReadOnlyList<object?>)[d])],
                ColumnTypes = [ChalkType.Int32()],
            },
        },
    };

    /// <summary>
    /// The policy over a table changes in a refresh, for a caller whose context does not: what was planned under
    /// the old one is never run again.
    /// </summary>
    [Theory]
    [MemberData(nameof(PreparedFor))]
    public async Task A_change_of_policy_takes_effect_at_the_next_command(string preparedFor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new Governed(new PocoSourceBuilder("desk").AddTable("trades", AdoNetDesk.Trades(12)).Build()) { ["trades"] = ByDesk };
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var data = engine.WithEntitlements().AsDataSource();
        await using var connection = await data.OpenConnectionAsync(Ct);
        await using var command = new ChalkCommand(Ids, connection);
        Set(connection, preparedFor);
        Assert.Equal(Odd, await ReadAsync(command));

        // Narrower: the first four trades alone.
        source["trades"] = new() { RowPredicate = "Desk IN (@ctx.desks) AND Id <= 4" };
        await engine.RefreshAsync(Ct);
        Assert.Equal([1, 3], await ReadAsync(command));

        // Narrower in its columns: the id is nobody's, and is NULL in each row.
        source["trades"] = new()
        {
            RowPredicate = "Desk IN (@ctx.desks)",
            Columns = [new ColumnEntitlementDescriptor { Column = 0, Otherwise = Disclosure.None }],
        };
        await engine.RefreshAsync(Ct);
        Assert.Equal(new int?[6], await ReadAsync(command));

        // And back.
        source["trades"] = ByDesk;
        await engine.RefreshAsync(Ct);
        Assert.Equal(Odd, await ReadAsync(command));
    }

    private static async Task<List<int?>> ReadAsync(ChalkCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<int?>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.IsDBNull(0) ? null : reader.GetFieldValue<int>(0));
        }

        return values;
    }

    private sealed record Fill(int Id, int Book);

    private sealed record Book(int Id, string Region);

    /// <summary>
    /// A fill is seen where its book is. Under a policy that gives every book, the plan of a statement over fills
    /// need not read the books at all: narrowing the books' policy must put it out of use all the same.
    /// </summary>
    [Theory]
    [MemberData(nameof(PreparedFor))]
    public async Task A_change_of_a_parents_policy_takes_effect_on_what_is_seen_through_it(string preparedFor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var rows = new PocoSourceBuilder("books")
            .AddTable("books", (Book[])[new(1, "north"), new(2, "south")], t => t.UniqueKey(x => x.Id))
            .AddTable("fills", (Fill[])[new(1, 1), new(2, 2), new(3, 1), new(4, 2)], t => t.UniqueKey(x => x.Id).ForeignKey(x => x.Book, to: "books", parentColumn: "Id", verify: true))
            .Build();
        var source = new Governed(rows)
        {
            ["books"] = new() { RowPredicate = "TRUE" },
            ["fills"] = new() { Through = [new ParentVisibilityDescriptor { Column = 1, ParentTable = "books", ParentColumn = 0 }] },
        };
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var data = engine.WithEntitlements().AsDataSource();
        await using var connection = await data.OpenConnectionAsync(Ct);
        await using var command = new ChalkCommand("SELECT Id FROM fills ORDER BY Id", connection);
        Set(connection, preparedFor);
        Assert.Equal([1, 2, 3, 4], await ReadAsync(command));

        source["books"] = new() { RowPredicate = "Region = 'north'" };
        await engine.RefreshAsync(Ct);
        Assert.Equal([1, 3], await ReadAsync(command));
    }

    /// <summary>
    /// A policy that gives a caller nothing leaves a plan that reads no table, and nothing a later policy could be
    /// said to have changed. Given rows, the caller is given them.
    /// </summary>
    [Theory]
    [MemberData(nameof(PreparedFor))]
    public async Task A_policy_that_gave_nothing_gives_rows_once_it_changes(string preparedFor)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new Governed(new PocoSourceBuilder("desk").AddTable("trades", AdoNetDesk.Trades(12)).Build())
        {
            ["trades"] = new() { RowPredicate = "FALSE" },
        };
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var data = engine.WithEntitlements().AsDataSource();
        await using var connection = await data.OpenConnectionAsync(Ct);
        await using var command = new ChalkCommand(Ids, connection);
        Set(connection, preparedFor);
        Assert.Empty(await ReadAsync(command));

        source["trades"] = ByDesk;
        await engine.RefreshAsync(Ct);
        Assert.Equal(Odd, await ReadAsync(command));
    }

    /// <summary>A host's own source, whose tables are described under the policies the host has now.</summary>
    private sealed class Governed(ISourceRuntime rows) : ISourceRuntime
    {
        private readonly Dictionary<string, TableEntitlementDescriptor> _policies = [];

        public TableEntitlementDescriptor this[string table]
        {
            set => _policies[table] = value;
        }

        public string SourceId => rows.SourceId;

        public SchemaDescriptor DescribeSchema()
        {
            var schema = rows.DescribeSchema();
            return new SchemaDescriptor
            {
                SourceId = schema.SourceId,
                Name = schema.Name,
                Kind = schema.Kind,
                Capabilities = SourceCapabilities.None,
                Tables =
                [
                    .. schema.Tables.Select(t => new TableDescriptor
                    {
                        Name = t.Name,
                        Columns = t.Columns,
                        RowCount = t.RowCount,
                        UniqueKeys = t.UniqueKeys,
                        ForeignKeys = t.ForeignKeys,
                        Entitlement = _policies.GetValueOrDefault(t.Name),
                    }),
                ],
            };
        }

        public IAsyncEnumerable<RecordBatch> ScanAsync(ScanRequest request, ScanContext context, CancellationToken ct) =>
            rows.ScanAsync(request, context, ct);
    }
}
