using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Flight.Sql.Client;
using Chalk.Client;
using Chalk.Sources.Poco;
using Grpc.Core;

namespace Chalk.FlightSql.Tests;

/// <summary>A trade, with one column of each type the endpoint sends, converted or not.</summary>
public sealed record Trade(
    int Id,
    string Symbol,
    long Qty,
    decimal Price,
    double Score,
    bool Live,
    DateOnly Day,
    DateTime At,
    DateTimeOffset Stamped,
    Guid Ref,
    string? Note,
    TimeSpan Span,
    int[] Tags,
    int Desk);

/// <summary>An engine over in-process trades.</summary>
public static class Desk
{
    public static readonly DateTime Open = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Unspecified);

    public static IReadOnlyList<Trade> Trades(int count) =>
        [.. Enumerable.Range(1, count).Select(i => new Trade(
            Id: i,
            Symbol: (i % 3) switch { 0 => "EUR", 1 => "JPY", _ => "GBP" },
            Qty: i * 100L,
            Price: 1.25m + i,
            Score: i / 4.0,
            Live: i % 2 == 0,
            Day: new DateOnly(2026, 12, 1).AddDays(i % 5),
            At: Open.AddMinutes(i),
            Stamped: new DateTimeOffset(Open.AddMinutes(i), TimeSpan.Zero),
            Ref: new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)i]),
            Note: i % 4 == 0 ? null : "n" + i,
            Span: TimeSpan.FromSeconds(90_061.5 * i),
            Tags: [i, i * 10],
            Desk: i % 2))];

    public static async Task<ChalkEngine> EngineAsync(SharedSidecar sidecar, int count = 12, int batchSize = 4096)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var source = new PocoSourceBuilder("desk")
            .AddTable("trades", Trades(count), t => t.UniqueKey(x => x.Id))
            .Build();
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { BatchSize = batchSize },
            },
            TestContext.Current.CancellationToken);
    }
}

/// <summary>Reading results and failures the way a test states them.</summary>
public static class Calls
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every batch of <paramref name="info"/>'s one endpoint, and the schema its stream declared.</summary>
    public static async Task<(Schema Schema, List<RecordBatch> Batches)> ReadAsync(FlightClient client, FlightInfo info)
    {
        var endpoint = Assert.Single(info.Endpoints);
        Assert.Empty(endpoint.Locations);
        var call = client.GetStream(endpoint.Ticket);
        var batches = new List<RecordBatch>();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            batches.Add(call.ResponseStream.Current);
        }

        return (await call.ResponseStream.Schema, batches);
    }

    public static int Rows(IEnumerable<RecordBatch> batches) => batches.Sum(b => b.Length);

    /// <summary>Column <paramref name="name"/> of every batch, each cell as the getter of its type reads it.</summary>
    public static List<object?> Column(IEnumerable<RecordBatch> batches, string name)
    {
        var values = new List<object?>();
        foreach (var batch in batches)
        {
            var array = batch.Column(batch.Schema.GetFieldIndex(name));
            for (var i = 0; i < batch.Length; i++)
            {
                values.Add(array.IsNull(i) ? null : array switch
                {
                    StringArray s => s.GetString(i),
                    Int32Array a => a.GetValue(i),
                    Int64Array a => a.GetValue(i),
                    DoubleArray a => a.GetValue(i),
                    BooleanArray a => a.GetValue(i),
                    Decimal128Array a => a.GetValue(i),
                    Date32Array a => a.GetDateOnly(i),
                    TimestampArray a => a.GetTimestamp(i),
                    _ => array.GetType().Name,
                });
            }
        }

        return values;
    }

    /// <summary>The status a call failed with, unwrapped from the client's own exception where it wraps one.</summary>
    public static async Task<RpcException> FailsAsync(Func<Task> call)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(call);
        for (Exception? e = failure; e is not null; e = e.InnerException)
        {
            if (e is RpcException rpc)
            {
                return rpc;
            }
        }

        throw new Xunit.Sdk.XunitException($"expected an RpcException, and the call failed with {failure}");
    }

    public static string? Trailer(RpcException failure, string key) => failure.Trailers.GetValue(key);

    /// <summary>A statement's rows through Flight SQL: the info, then its one ticket.</summary>
    public static async Task<(Schema Schema, List<RecordBatch> Batches)> QueryAsync(EndpointHost host, string sql, string subject = "alice", IReadOnlyDictionary<string, string>? headers = null)
    {
        var info = await host.Sql(subject, headers: headers).ExecuteAsync(sql, cancellationToken: Ct);
        return await ReadAsync(host.Flight(subject, headers: headers), info);
    }
}
