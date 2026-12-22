using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// A timestamp parameter finer than a microsecond reaches the database as the host gave it. ChalkQL
/// converted it back to a <see cref="DateTime"/> through a <c>double</c>, and a nanosecond count of
/// today is past 2^53, where a double cannot hold every tick: <c>.1234567</c> was sent as
/// <c>.1234568</c>, so an equality sent to Oracle matched nothing.
/// </summary>
/// <remarks>
/// SQLite under the ANSI profile, which keeps nanoseconds, so the comparison is sent; a fetch that
/// records what it is handed stands between the source and the driver.
/// </remarks>
public sealed class TimestampParameterTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    private static readonly DateTime Wall = new DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1_234_567);

    public static TheoryData<int> Precisions => [7, 9];

    [Theory]
    [MemberData(nameof(Precisions))]
    public async Task A_timestamp_parameter_is_sent_to_the_tick(int precision)
    {
        var sent = await SentAsync(ChalkType.Timestamp(precision, nullable: true), Wall);

        Assert.Equal(Wall, sent);
    }

    [Fact]
    public async Task An_instant_parameter_is_sent_to_the_tick()
    {
        var instant = new DateTimeOffset(Wall, TimeSpan.Zero);

        var sent = await SentAsync(ChalkType.TimestampTz(9, nullable: true), instant);

        Assert.Equal(instant, sent);
    }

    /// <summary>Before 1970 the count is negative, and the tick is still the host's.</summary>
    [Fact]
    public async Task A_timestamp_before_1970_is_sent_to_the_tick()
    {
        var early = new DateTime(1901, 7, 8, 9, 10, 11).AddTicks(9_876_543);

        var sent = await SentAsync(ChalkType.Timestamp(9, nullable: true), early);

        Assert.Equal(early, sent);
    }

    private async Task<object?> SentAsync(ChalkType type, object value)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var name = "stamps-" + Guid.NewGuid().ToString("N");
        var connectionString = $"Data Source={name};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(ct);
        await using (var create = keepAlive.CreateCommand())
        {
            create.CommandText = "CREATE TABLE stamps (id INTEGER NOT NULL, ts TEXT)";
            await create.ExecuteNonQueryAsync(ct);
        }

        // ANSI keeps nanoseconds, so the comparison is sent; Microsoft.Data.Sqlite takes `$name`.
        var profile = DialectProfiles.With(DialectProfiles.Ansi, parameterPlaceholder: ParameterPlaceholder.NamedDollar);
        var recorder = new Recorder();
        var source = new AdoSourceBuilder("db", SqliteFactory.Instance, connectionString, "db")
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .Fetch(recorder)
            .AddTable("stamps", [
                new ColumnDescriptor { Name = "id", Type = ChalkType.Int64() },
                new ColumnDescriptor { Name = "ts", Type = type },
            ])
            .Build();

        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "timestamp-parameters",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });
        var prepared = await engine.PrepareAsync("SELECT id FROM db.stamps WHERE ts = ?", ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[value], ct: ct);
        await foreach (var batch in run.Batches)
        {
            batch.Dispose();
        }

        return Assert.Single(Assert.Single(recorder.Parameters));
    }

    /// <summary>The default reader, recording the parameters each query is handed.</summary>
    private sealed class Recorder : IRemoteFetch
    {
        public List<IReadOnlyList<object?>> Parameters { get; } = [];

        public string Name => "recorder";

        public IAsyncEnumerable<RecordBatch> FetchAsync(RemoteFetchRequest request, CancellationToken ct)
        {
            Parameters.Add(request.Parameters);
            return DbDataReaderFetch.Instance.FetchAsync(request, ct);
        }
    }
}
