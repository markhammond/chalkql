using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests.Data;

/// <summary>The JSON a text column holds in these tests, and the record it reads as.</summary>
public sealed record JsonLine(string Sku, int Qty);

/// <summary>The source-generated metadata <c>GetFromJson</c> takes, so nothing is found by reflection.</summary>
[JsonSerializable(typeof(JsonLine))]
public sealed partial class AdoNetJsonContext : JsonSerializerContext;

/// <summary>
/// The reader's extensions (design 83 §11.1 to §11.3, D380): Arrow batches read whole, lists and
/// composites read as typed values, and JSON read from a text column's UTF-8 bytes, over in-process
/// tables, a database and an access policy.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetReaderExtensionTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public readonly record struct Priced(decimal Amount, DateOnly Day, DateTime At);

    public readonly record struct Misnamed(decimal Total);

    private sealed record Basket(int Id, int[] Items, int[]? Spare, string? Payload);

    private sealed record Posting(long Id, decimal Amount, DateOnly Effective);

    private static readonly Basket[] Baskets =
    [
        new(1, [7, 8], null, """{"Sku":"A1","Qty":3}"""),
        new(2, [], [5], null),
        new(3, [1, 2, 3], [9], "not json"),
    ];

    /// <summary>
    /// <c>ReadBatchAsync</c> hands over the result's batches whole, the caller's to dispose, through the
    /// command's statement cache like any read.
    /// </summary>
    [Fact]
    public async Task Batches_read_the_whole_result()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, batchSize: 4);
        await using var connection = desk.DataSource.OpenConnection();

        var ids = new List<int>();
        var batches = 0;
        for (var run = 0; run < 2; run++)
        {
            ids.Clear();
            batches = 0;
            await using var command = new ChalkCommand("SELECT Id, Symbol FROM trades ORDER BY Id", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadBatchAsync(Ct) is { } batch)
            {
                using (batch)
                {
                    batches++;
                    var column = (Int32Array)batch.Column(0);
                    for (var i = 0; i < batch.Length; i++)
                    {
                        ids.Add(column.GetValue(i)!.Value);
                    }
                }
            }

            Assert.Null(await reader.ReadBatchAsync(Ct));
        }

        Assert.Equal(Enumerable.Range(1, 12), ids);
        Assert.True(batches >= 3);
        Assert.Equal(1, desk.DataSource.CachedStatements);
        Assert.Equal(1, desk.DataSource.Statements.Hits);
    }

    /// <summary>
    /// A reader reads rows or batches, and refuses the other once one has begun; a reader opened for a
    /// single row reads rows; a look ahead with <c>HasRows</c> loses no batch.
    /// </summary>
    [Fact]
    public async Task A_reader_reads_rows_or_batches_not_both()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, batchSize: 4);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id FROM trades ORDER BY Id", connection);

        await using (var rows = command.ExecuteReader())
        {
            Assert.True(rows.Read());
            Assert.Contains("reading rows", Assert.Throws<InvalidOperationException>(() => rows.ReadBatch()).Message);
        }

        await using (var batches = command.ExecuteReader())
        {
            Assert.True(batches.HasRows);
            using var first = batches.ReadBatch()!;
            Assert.Equal(1, ((Int32Array)first.Column(0)).GetValue(0));
            Assert.Contains("reading batches", Assert.Throws<InvalidOperationException>(() => batches.Read()).Message);
        }

        await using var single = command.ExecuteReader(CommandBehavior.SingleRow);
        Assert.Contains("SingleRow", Assert.Throws<InvalidOperationException>(() => single.ReadBatch()).Message);
    }

    /// <summary>Under an access policy a batch holds only the rows the connection's principal may see.</summary>
    [Fact]
    public async Task Batches_under_an_access_policy_hold_only_the_principals_rows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar, entitlement: new TableEntitlementDescriptor { RowPredicate = "Desk = @ctx.desk" }, batchSize: 4);
        await using var entitled = desk.Engine.WithEntitlements().AsDataSource();
        await using var connection = entitled.OpenConnection();
        connection.Context = RequestContext.Empty.With("desk", 1);
        await using var command = new ChalkCommand("SELECT Id, Desk FROM trades", connection);

        var desks = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadBatchAsync(Ct) is { } batch)
        {
            using (batch)
            {
                var column = (Int32Array)batch.Column(1);
                for (var i = 0; i < batch.Length; i++)
                {
                    desks.Add(column.GetValue(i)!.Value);
                }
            }
        }

        Assert.Equal(6, desks.Count);
        Assert.All(desks, d => Assert.Equal(1, d));
    }

    /// <summary>Batches over a SQLite table behind ChalkQL.</summary>
    [Fact]
    public async Task Batches_over_a_database()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (source, keepAlive) = AdoNetDatabaseTests.Sqlite();
        await using var _ = keepAlive;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT id, symbol FROM fills ORDER BY id", connection);

        var rows = 0;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadBatchAsync(Ct) is { } batch)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        Assert.Equal(6, rows);
    }

    /// <summary>
    /// A list reads as <c>T[]</c> or <c>List&lt;T&gt;</c>, each element by the getters' rules: widened,
    /// or narrowed where it fits; an empty list as an empty array.
    /// </summary>
    [Fact]
    public async Task A_list_reads_as_a_typed_array_or_list()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await BasketsAsync();
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT items, spare, ARRAY['a', 'b'] AS tags, ARRAY[5000000000] AS big FROM baskets ORDER BY id", connection);
        await using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal([7, 8], reader.GetFieldValue<int[]>(0));
        Assert.Equal([7, 8], reader.GetFieldValue<List<int>>(0));
        Assert.Equal([7L, 8L], reader.GetFieldValue<long[]>(0));
        Assert.Equal([7.0, 8.0], reader.GetFieldValue<double[]>(0));
        Assert.Equal(["a", "b"], reader.GetFieldValue<string[]>(2));
        Assert.Equal([5_000_000_000L], reader.GetFieldValue<long[]>(3));
        Assert.Contains("Element 0 of column 'big'", Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<int[]>(3)).Message);
        Assert.Contains("is NULL in this row", Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<int[]>(1)).Message);
        Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<IReadOnlyList<int>>(0));
        Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<Guid[]>(0));

        Assert.True(reader.Read());
        Assert.Empty(reader.GetFieldValue<int[]>(0));
        Assert.Equal([5], reader.GetFieldValue<int[]>(1));
    }

    /// <summary>A NULL element reads only into a nullable element type, and is refused otherwise, naming it.</summary>
    [Fact]
    public async Task A_null_element_reads_only_into_a_nullable_element()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await BasketsAsync();
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT ARRAY[1, NULL, 3] AS v, ARRAY['a', NULL] AS w", connection);
        await using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal([1, null, 3], reader.GetFieldValue<int?[]>(0));
        Assert.Equal([1L, null, 3L], reader.GetFieldValue<List<long?>>(0));
        Assert.Equal(new[] { "a", null }, reader.GetFieldValue<string?[]>(1));
        var refused = Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<int[]>(0));
        Assert.Contains("Element 1 of column 'v' is NULL", refused.Message);
        Assert.Contains("Int32?[]", refused.Message);
    }

    /// <summary>
    /// A composite reads as a record whose members name its fields, through the batch's buffers; one that
    /// names none of them is refused, naming both.
    /// </summary>
    [Fact]
    public async Task A_composite_reads_as_a_record()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var priced = ChalkType.Composite(
        [
            new CompositeField("Amount", ChalkType.Decimal(18, 2)),
            new CompositeField("Day", ChalkType.Date()),
            new CompositeField("At", ChalkType.Timestamp(6)),
        ]);
        var source = new PocoSourceBuilder("mem")
            .AddTable("postings", new[] { new Posting(1, 2.50m, new DateOnly(2026, 12, 9)) })
            .AddFunction("price_on", f => f
                .Scalar()
                .Parameter("amount", ChalkType.Decimal(18, 2))
                .Parameter<DateOnly>("effective")
                .Returns(priced)
                .Strict()
                .Client())
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [source],
                Functions = registry => registry.AddScalar<decimal, DateOnly, Priced>(
                    "price_on", static (amount, day) => new(amount * 2, day.AddDays(1), day.ToDateTime(new TimeOnly(12, 30)))),
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT price_on(Amount, Effective) AS p FROM postings", connection);
        await using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal(new Priced(5.00m, new DateOnly(2026, 12, 10), new DateTime(2026, 12, 9, 12, 30, 0)), reader.GetFieldValue<Priced>(0));
        Assert.IsType<object?[]>(reader.GetValue(0));
        Assert.Contains("cannot be read from", Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<Misnamed>(0)).Message);
    }

    /// <summary>
    /// JSON in a text column reads from its UTF-8 bytes, by reflection or through source-generated
    /// metadata; NULL is the default; text that is not JSON throws <see cref="JsonException"/>; a column
    /// that is not text is refused.
    /// </summary>
    [Fact]
    public async Task Json_reads_from_a_text_columns_bytes()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await BasketsAsync();
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT id, payload FROM baskets ORDER BY id", connection);
        await using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal(new JsonLine("A1", 3), reader.GetFromJson<JsonLine>(1));
        Assert.Equal(new JsonLine("A1", 3), reader.GetFromJson(1, AdoNetJsonContext.Default.JsonLine));
        Assert.Equal(new JsonLine("A1", 3), reader.GetFromJson<JsonLine>(1, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Contains("GetFromJson", Assert.Throws<InvalidCastException>(() => reader.GetFromJson<JsonLine>(0)).Message);

        Assert.True(reader.Read());
        Assert.Null(reader.GetFromJson(1, AdoNetJsonContext.Default.JsonLine));

        Assert.True(reader.Read());
        Assert.ThrowsAny<JsonException>(() => reader.GetFromJson(1, AdoNetJsonContext.Default.JsonLine));
    }

    /// <summary>JSON in a SQLite text column, behind ChalkQL, reads the same way.</summary>
    [Fact]
    public async Task Json_reads_from_a_database_text_column()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (source, keepAlive) = AdoNetDatabaseTests.Sqlite();
        await using var _ = keepAlive;
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        await using var dataSource = engine.AsDataSource();
        await using var connection = dataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT '{\"Sku\":\"' || symbol || '\",\"Qty\":' || CAST(qty AS VARCHAR) || '}' AS line FROM fills WHERE id = 3",
            connection);
        await using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal(new JsonLine("EUR", 300), reader.GetFromJson(0, AdoNetJsonContext.Default.JsonLine));
    }

    /// <summary>
    /// The column schema is built once per statement and shared by its readers, since a column cannot
    /// change; another statement gets its own.
    /// </summary>
    [Fact]
    public async Task The_column_schema_is_built_once_per_statement()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand("SELECT Id, Symbol FROM trades", connection);
        await using var other = new ChalkCommand("SELECT Symbol, Id FROM trades", connection);

        System.Collections.ObjectModel.ReadOnlyCollection<System.Data.Common.DbColumn> first, second, third;
        await using (var reader = command.ExecuteReader(CommandBehavior.SchemaOnly)) first = reader.GetColumnSchema();
        await using (var reader = command.ExecuteReader()) second = reader.GetColumnSchema();
        await using (var reader = other.ExecuteReader(CommandBehavior.SchemaOnly)) third = reader.GetColumnSchema();

        Assert.Same(first[0], second[0]);
        Assert.NotSame(first[0], third[1]);
        Assert.Equal("Id", third[1].ColumnName);
    }

    /// <summary>
    /// The typed getters box nothing: reading a number, a date, a time, a timestamp of either kind or a UUID, by its
    /// own getter or by <c>GetFieldValue</c>, nullable or not, allocates nothing, so a host that maps rows pays only
    /// for its strings and its own objects.
    /// </summary>
    [Fact]
    public async Task The_typed_getters_allocate_nothing()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(
            "SELECT Id, Qty, Price, Score, Live, Day, At, Stamped, Ref, CAST(At AS TIME(6)) AS T FROM trades ORDER BY Id", connection);
        await using var reader = (ChalkDataReader)command.ExecuteReader();
        Assert.True(reader.Read());

        long Read()
        {
            return reader.GetInt32(0) + reader.GetInt64(1) + (long)reader.GetDecimal(2) + (long)reader.GetDouble(3)
                + (reader.GetBoolean(4) ? 1 : 0) + reader.GetFieldValue<DateOnly>(5).Day
                + reader.GetDateTime(6).Minute + reader.GetFieldValue<DateTime>(6).Minute + reader.GetFieldValue<DateTime?>(6)!.Value.Hour
                + reader.GetFieldValue<DateTimeOffset>(7).Minute + reader.GetDateTime(7).Minute
                + reader.GetFieldValue<DateTimeOffset?>(7)!.Value.Hour
                + reader.GetGuid(8).GetHashCode() + reader.GetFieldValue<Guid>(8).GetHashCode()
                + reader.GetFieldValue<TimeOnly>(9).Minute + reader.GetFieldValue<TimeSpan>(9).Minutes;
        }

        var sink = Read();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            sink += Read();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.NotEqual(0, sink);
    }

    private async Task<ChalkEngine> BasketsAsync() =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources =
                [
                    new PocoSourceBuilder("shop")
                        .NamingPolicy(PocoNamingPolicy.SnakeCase)
                        .AddTable("baskets", (IReadOnlyList<Basket>)Baskets)
                        .Build(),
                ],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
}
