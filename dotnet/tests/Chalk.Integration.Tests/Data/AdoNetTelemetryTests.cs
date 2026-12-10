using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Chalk.Client;
using Chalk.Data;
using Microsoft.Extensions.Logging;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// ChalkQL's traces, metrics and the provider's logging (design 83 §11.5, §11.6, D380): a span for each
/// prepare and execution with its plan, rows and failure, metrics a listener can read, query text only
/// as ChalkQL's redacted SQL, and the provider's lines reaching the engine's logger, by code and digest.
/// </summary>
/// <remarks>
/// A listener hears the whole process, so each test keeps the spans of its own statement, by its plan's
/// digest, and reads metrics as counts it can only have raised.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetTelemetryTests(SharedSidecar sidecar)
{
    private const string BySymbol = "SELECT Id FROM trades WHERE Symbol = @symbol";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A command's prepare and each execution are spans of their own, with the plan, the rows and whether
    /// the statement cache held the statement; the duration, rows and cache metrics are recorded.
    /// </summary>
    [Fact]
    public async Task A_command_is_traced_and_measured()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        var digest = Digest((await desk.Engine.PrepareAsync(BySymbol, ct: Ct)).PlanDigest);
        using var heard = new Heard();

        await using var connection = desk.DataSource.OpenConnection();
        for (var run = 0; run < 2; run++)
        {
            await using var command = new ChalkCommand(BySymbol, connection);
            command.Parameters.AddWithValue("symbol", "EUR");
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
            }
        }

        var spans = heard.Spans(digest);
        var prepare = Assert.Single(spans, s => s.OperationName == "PREPARE");
        var executions = spans.Where(s => s.OperationName == "EXECUTE").ToList();
        Assert.Equal(2, executions.Count);
        Assert.Equal("chalkql", prepare.GetTagItem("db.system.name"));
        Assert.Equal(ActivityKind.Client, executions[0].Kind);
        Assert.Equal([false, true], executions.Select(s => (bool)s.GetTagItem("chalkql.statement_cache.hit")!));
        Assert.All(executions, s => Assert.Equal(4L, s.GetTagItem("db.response.returned_rows")));
        Assert.All(spans, s => Assert.Null(s.GetTagItem("db.query.text")));
        Assert.All(spans, s => Assert.Equal(ActivityStatusCode.Unset, s.Status));

        Assert.True(heard.Count("db.client.operation.duration", "db.operation.name", "EXECUTE") >= 2);
        Assert.True(heard.Count("db.client.operation.duration", "db.operation.name", "PREPARE") >= 1);
        Assert.Contains(4L, heard.Values("db.client.response.returned_rows"));
        Assert.True(heard.Sum("chalkql.statement_cache.misses") >= 1);
        Assert.True(heard.Sum("chalkql.statement_cache.hits") >= 1);
    }

    /// <summary>
    /// With redaction on, a span's query text is ChalkQL's redacted SQL: a literal is a pseudonym and a
    /// parameter its name, and no tag carries a value.
    /// </summary>
    [Fact]
    public async Task A_span_carries_redacted_sql_and_no_value()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(
            sidecar,
            redaction: new RedactionOptions { IncludeRedactedSql = true, Salt = Encoding.UTF8.GetBytes("telemetry-test") });
        const string Sql = "SELECT Id FROM trades WHERE Symbol = 'EUR' AND Id > @after";
        var prepared = await desk.Engine.PrepareAsync(Sql, ct: Ct);
        using var heard = new Heard();

        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(Sql, connection);
        command.Parameters.AddWithValue("after", 7);
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
            }
        }

        var spans = heard.Spans(Digest(prepared.PlanDigest));
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s => Assert.Equal(prepared.RedactedSql, s.GetTagItem("db.query.text")));
        Assert.Contains("REDACTED-", prepared.RedactedSql);
        Assert.Contains("@after", prepared.RedactedSql);
        Assert.All(spans.SelectMany(s => s.TagObjects), tag => Assert.DoesNotContain("EUR", tag.Value?.ToString() ?? string.Empty));
    }

    /// <summary>A failure marks its span: an error status, the code as its type and the SQLSTATE.</summary>
    [Fact]
    public async Task A_failure_is_marked_on_its_span()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        var digest = Digest((await desk.Engine.PrepareAsync(BySymbol, ct: Ct)).PlanDigest);
        using var heard = new Heard();

        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(BySymbol, connection);
        command.Parameters.AddWithValue("symbol", 42);
        Assert.Throws<ParameterBindingException>(() => command.ExecuteReader());

        var failed = Assert.Single(heard.Spans(digest), s => s.OperationName == "EXECUTE");
        Assert.Equal(ActivityStatusCode.Error, failed.Status);
        Assert.Equal(ChalkErrorCodes.ParameterBinding, failed.GetTagItem("error.type"));
        Assert.Equal("22023", failed.GetTagItem("db.response.status_code"));
        Assert.True(heard.Count("db.client.operation.duration", "error.type", ChalkErrorCodes.ParameterBinding) >= 1);
    }

    /// <summary>
    /// A failure while the batches are read, after the call that executed returned, marks the execution's span
    /// too: its code as its type, and an error status.
    /// </summary>
    [Fact]
    public async Task A_failure_while_reading_is_marked_on_its_span()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        const string Sql = "SELECT 100 / (Id - Id) AS boom FROM trades";
        var digest = Digest((await desk.Engine.PrepareAsync(Sql, ct: Ct)).PlanDigest);
        using var heard = new Heard();

        await using var connection = desk.DataSource.OpenConnection();
        await using var command = new ChalkCommand(Sql, connection);
        var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
            }
        });

        var failed = Assert.Single(heard.Spans(digest), s => s.OperationName == "EXECUTE");
        Assert.Equal(ActivityStatusCode.Error, failed.Status);
        Assert.NotNull(failed.GetTagItem("error.type"));
        Assert.Equal(failure is ChalkException chalk ? chalk.Code : failure.GetType().FullName, failed.GetTagItem("error.type"));
    }

    /// <summary>
    /// The provider logs through the engine's logger, under <c>Chalk.Data</c>: a statement prepared and
    /// prepared again, a refusal by its code and SQLSTATE, and a timeout, never a message or a value.
    /// </summary>
    [Fact]
    public async Task The_provider_logs_by_code_and_digest()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var loggers = new CapturingLoggers();
        await using var desk = await AdoNetDesk.CreateAsync(sidecar, AdoNetDesk.Trades(400), batchSize: 2, loggers: loggers);
        await using var connection = desk.DataSource.OpenConnection();

        await using (var command = new ChalkCommand(BySymbol, connection))
        {
            command.Parameters.AddWithValue("symbol", "EUR");
            await CountAsync(command);
            await CountAsync(command);
        }

        await desk.Engine.RefreshAsync(r => r.Replace(desk.Source, "trades", AdoNetDesk.Trades(4_000)), Ct);
        await using (var command = new ChalkCommand(BySymbol, connection))
        {
            command.Parameters.AddWithValue("symbol", "EUR");
            await CountAsync(command);
            command.Parameters["symbol"].Value = 7;
            await Assert.ThrowsAsync<ParameterBindingException>(() => CountAsync(command));
        }

        await using (var slow = new ChalkCommand("SELECT Id FROM trades", connection))
        {
            await slow.PrepareAsync(Ct);
            slow.CommandTimeout = 1;
            await using var reader = await slow.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
            await Assert.ThrowsAsync<CommandTimeoutException>(async () =>
            {
                while (await reader.ReadAsync(Ct))
                {
                }
            });
        }

        var lines = loggers.Lines.Where(l => l.Category == "Chalk.Data").ToList();
        Assert.Equal(2, lines.Count(l => l.Event == 1 && l.Level == LogLevel.Debug && l.Message.Contains("missing the statement cache")));
        Assert.Single(lines, l => l.Event == 2 && l.Message.Contains("again"));
        var refused = Assert.Single(lines, l => l.Event == 4);
        Assert.Equal("a command was refused: ParameterBinding, SQLSTATE 22023", refused.Message);
        Assert.Single(lines, l => l.Event == 3 && l.Level == LogLevel.Warning && l.Message.Contains("CommandTimeout of 1s"));
        Assert.All(lines, l => Assert.DoesNotContain("trades", l.Message));
    }

    private static string Digest(ulong digest) => digest.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<object?> CountAsync(ChalkCommand command)
    {
        var rows = 0L;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows++;
        }

        return rows;
    }

    /// <summary>What a listener of ChalkQL's spans and metrics heard while it was open.</summary>
    private sealed class Heard : IDisposable
    {
        private readonly ActivityListener _spans;
        private readonly MeterListener _metrics = new();
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ConcurrentQueue<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> _measured = new();

        public Heard()
        {
            _spans = new ActivityListener
            {
                ShouldListenTo = source => source.Name == ChalkTelemetry.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Enqueue,
            };
            ActivitySource.AddActivityListener(_spans);
            _metrics.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ChalkTelemetry.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _metrics.SetMeasurementEventCallback<long>((instrument, value, tags, _) => _measured.Enqueue((instrument.Name, value, tags.ToArray())));
            _metrics.SetMeasurementEventCallback<double>((instrument, value, tags, _) => _measured.Enqueue((instrument.Name, value, tags.ToArray())));
            _metrics.Start();
        }

        public List<Activity> Spans(string digest) =>
            [.. _stopped.Where(s => digest.Equals(s.GetTagItem("chalkql.plan.digest") as string, StringComparison.Ordinal))];

        public int Count(string instrument, string tag, string value) =>
            _measured.Count(m => m.Name == instrument && m.Tags.Any(t => t.Key == tag && Equals(t.Value, value)));

        public List<long> Values(string instrument) => [.. _measured.Where(m => m.Name == instrument).Select(m => (long)m.Value)];

        public double Sum(string instrument) => _measured.Where(m => m.Name == instrument).Sum(m => m.Value);

        public void Dispose()
        {
            _spans.Dispose();
            _metrics.Dispose();
        }
    }

    /// <summary>A logger factory that keeps every line.</summary>
    private sealed class CapturingLoggers : ILoggerFactory
    {
        public ConcurrentQueue<(string Category, LogLevel Level, int Event, string Message)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggers owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue((category, logLevel, eventId.Id, formatter(state, exception)));
        }
    }
}
