using System.Data;
using System.Data.Common;
using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// A provider that refuses a parameter's value or <see cref="DbType"/> outright gets the classic one
/// that means the same, as ODP.NET needs: it refuses a <c>DateOnly</c>, a <c>TimeOnly</c>, an
/// <c>sbyte</c> and <see cref="DbType.DateTime2"/>, so before this a date, time, tiny integer or
/// timestamp parameter could not be sent to Oracle at all.
/// </summary>
public sealed class ParameterStandInTests
{
    private static readonly IReadOnlyList<ColumnDescriptor> Columns =
    [
        new() { Name = "id", Type = ChalkType.Int64() },
        new() { Name = "v", Type = ChalkType.Int64() },
    ];

    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

    /// <summary>
    /// The host's path: a query sent with a timestamp, a date, a time and a tiny integer, to a provider
    /// that refuses all four as they are. Each is bound as its classic stand-in, value for value, and the
    /// query runs.
    /// </summary>
    [Fact]
    public async Task A_query_sent_to_a_provider_that_refuses_the_modern_shapes_binds_their_classic_ones()
    {
        var provider = new FakeProvider { RefusesModernParameters = true, Rows = [[1L, 10L]] };
        var source = Build(provider);
        var stamp = Stamp.AddTicks(1_234_567);

        var rows = await PushAsync(
            source,
            Request(
                "SELECT id, v FROM t WHERE ts >= ? AND d = ? AND tm < ? AND tiny = ?",
                [stamp, new DateOnly(2026, 3, 1), new TimeOnly(13, 30, 15), (sbyte)-5],
                [ChalkType.Timestamp(9), ChalkType.Date(), ChalkType.Time(6), new ChalkType(TypeKind.I8, false)]));

        Assert.Equal(1, rows);
        var bound = Assert.Single(provider.Bound);
        Assert.Equal((stamp, DbType.DateTime), (bound[0].Value, bound[0].DbType));
        Assert.Equal((new DateTime(2026, 3, 1), DbType.Date), (bound[1].Value, bound[1].DbType));
        Assert.Equal((new TimeSpan(13, 30, 15), DbType.Time), (bound[2].Value, bound[2].DbType));
        Assert.Equal(((short)-5, DbType.Int16), (bound[3].Value, bound[3].DbType));
    }

    /// <summary>
    /// A provider that takes the modern shapes is bound with them, unchanged: the stand-ins are only
    /// for one that refused, so Npgsql keeps its <c>DateOnly</c> and SqlClient its
    /// <see cref="DbType.DateTime2"/>.
    /// </summary>
    [Fact]
    public async Task A_provider_that_takes_the_modern_shapes_is_bound_with_them()
    {
        var provider = new FakeProvider { Rows = [[1L, 10L]] };
        var source = Build(provider);

        await PushAsync(
            source,
            Request(
                "SELECT id, v FROM t WHERE ts >= ? AND d = ? AND tm < ? AND tiny = ?",
                [Stamp, new DateOnly(2026, 3, 1), new TimeOnly(13, 30, 15), (sbyte)-5],
                [ChalkType.Timestamp(9), ChalkType.Date(), ChalkType.Time(6), new ChalkType(TypeKind.I8, false)]));

        var bound = Assert.Single(provider.Bound);
        Assert.Equal((Stamp, DbType.DateTime2), (bound[0].Value, bound[0].DbType));
        Assert.Equal((new DateOnly(2026, 3, 1), DbType.Date), (bound[1].Value, bound[1].DbType));
        Assert.Equal((new TimeOnly(13, 30, 15), DbType.Time), (bound[2].Value, bound[2].DbType));
        Assert.Equal(((sbyte)-5, DbType.SByte), (bound[3].Value, bound[3].DbType));
    }

    /// <summary>
    /// A refusal is the provider's fixed behaviour, so it is learned once: a second binding of the
    /// same shapes goes straight to the stand-ins, and the provider refuses nothing more.
    /// </summary>
    [Fact]
    public void A_refusal_is_learned_once()
    {
        var provider = new FakeProvider { RefusesModernParameters = true };
        IReadOnlyList<object?> values = [Stamp, new DateOnly(2026, 3, 1)];
        IReadOnlyList<ChalkType> types = [ChalkType.Timestamp(9), ChalkType.Date()];

        using (var first = provider.Connect().CreateCommand())
        {
            AdoParameters.Bind(first, ["p0", "p1"], values, types);
        }

        var refusals = provider.Refusals;
        using var second = provider.Connect().CreateCommand();
        AdoParameters.Bind(second, ["p0", "p1"], values, types);

        Assert.Equal(refusals, provider.Refusals);
        Assert.Equal(DbType.DateTime, second.Parameters[0].DbType);
        Assert.Equal(new DateTime(2026, 3, 1), second.Parameters[1].Value);
    }

    /// <summary>
    /// A value with no classic stand-in that means the same — a <c>Guid</c>, which a database may hold
    /// as 16 bytes or as text — fails as the provider failed it, rather than being bound as a guess.
    /// </summary>
    [Fact]
    public void A_value_with_no_stand_in_fails_as_the_provider_failed_it()
    {
        var provider = new FakeProvider { RefusesModernParameters = true };
        using var command = provider.Connect().CreateCommand();

        Assert.Throws<ArgumentException>(() =>
            AdoParameters.Bind(command, ["p0"], [Guid.NewGuid()], [new ChalkType(TypeKind.Uuid, false)]));
    }

    /// <summary>A null binds as <see cref="DBNull"/> with no type, whatever the provider refuses.</summary>
    [Fact]
    public void A_null_binds_as_dbnull_on_a_provider_that_refuses_the_modern_shapes()
    {
        var provider = new FakeProvider { RefusesModernParameters = true };
        using var command = provider.Connect().CreateCommand();

        AdoParameters.Bind(command, ["p0"], [null], [ChalkType.Date(nullable: true)]);

        Assert.Equal(DBNull.Value, command.Parameters[0].Value);
    }

    private static AdoSource Build(FakeProvider provider) =>
        new AdoSourceBuilder("fake", provider.Connect, "main")
            .Dialect(DialectProfiles.Ansi)
            .AddTable("t", Columns)
            .Build();

    private static RemoteQueryRequest Request(
        string sql, IReadOnlyList<object?> parameters, IReadOnlyList<ChalkType> types) => new()
    {
        QueryText = sql,
        PushedPlan = new Rel(),
        Parameters = parameters,
        ParameterTypes = types,
        OutputSchema = ArrowTypeMapping.ToArrowSchema(Columns),
        BatchSize = 4,
    };

    private static async Task<int> PushAsync(AdoSource source, RemoteQueryRequest request)
    {
        using var arena = new ExecutionArena();
        var rows = 0;
        await foreach (var batch in source.ExecuteQueryAsync(
            request, new ScanContext { Stats = new ExecutionStats(), Arena = arena }, TestContext.Current.CancellationToken))
        {
            rows += batch.Length;
            batch.Dispose();
        }

        return rows;
    }
}
