using Apache.Arrow.Flight;
using Chalk.Client;
using Chalk.Sources.Poco;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// Failures as a Flight SQL client sees them (design 92 §3.3): a status by kind, ChalkQL's own message,
/// and its code and SQLSTATE as trailers; anything else <c>Internal</c>, with a correlation id and no
/// detail, which is logged.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ErrorTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_syntax_error_is_InvalidArgument_with_its_code_and_SQLSTATE()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql().ExecuteAsync("SELEKT Id FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Equal(ChalkErrorCodes.SqlSyntax, Trailer(refused, "chalkql-code"));
        Assert.Equal("42601", Trailer(refused, "chalkql-sqlstate"));
        Assert.Contains("SQL parse error", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_table_is_InvalidArgument()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql().ExecuteAsync("SELECT Id FROM fills", cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Equal(ChalkErrorCodes.SqlValidation, Trailer(refused, "chalkql-code"));
    }

    /// <summary>
    /// A source that fails is the server's problem, and its message may quote what the source said: the
    /// client is given the code and a correlation id, and the detail goes to the log under that id.
    /// </summary>
    [Fact]
    public async Task A_failing_source_is_Internal_and_its_detail_is_only_logged()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var fuse = new Fuse();
        var source = new PocoSourceBuilder("brittle").AddTable("rows", new[] { new Brittle(1, fuse) }, t => t.Ignore(b => b.Fuse)).Build();
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
        fuse.Armed = true;
        await using var host = await EndpointHost.StartAsync(engine);

        var info = await host.Sql().ExecuteAsync("SELECT Id, Secret FROM rows", cancellationToken: Ct);
        var refused = await FailsAsync(() => ReadAsync(host.Flight(), info));

        Assert.Equal(StatusCode.Internal, refused.StatusCode);
        Assert.DoesNotContain(Brittle.Detail, refused.Status.Detail, StringComparison.Ordinal);
        var correlation = Trailer(refused, "chalkql-correlation-id");
        Assert.NotNull(correlation);
        Assert.Contains(correlation, refused.Status.Detail, StringComparison.Ordinal);
        Assert.Contains(host.Log.Lines, l => l.Text.Contains(correlation, StringComparison.Ordinal) && l.Text.Contains(Brittle.Detail, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_ticket_this_server_did_not_issue_is_InvalidArgument()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var call = host.Flight().GetStream(new FlightTicket("not a ticket"));
        var refused = await FailsAsync(() => call.ResponseStream.MoveNext(Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
    }

    [Theory]
    [InlineData(ChalkErrorCodes.SqlSyntax, StatusCode.InvalidArgument)]
    [InlineData(ChalkErrorCodes.SqlValidation, StatusCode.InvalidArgument)]
    [InlineData(ChalkErrorCodes.UnsupportedSql, StatusCode.InvalidArgument)]
    [InlineData(ChalkErrorCodes.ParameterBinding, StatusCode.InvalidArgument)]
    [InlineData(ChalkErrorCodes.Redacted, StatusCode.PermissionDenied)]
    [InlineData(ChalkErrorCodes.PopulationOnly, StatusCode.PermissionDenied)]
    [InlineData(ChalkErrorCodes.NoVisibleRows, StatusCode.PermissionDenied)]
    [InlineData(ChalkErrorCodes.ContextRequired, StatusCode.PermissionDenied)]
    [InlineData(ChalkErrorCodes.PolicyIndeterminate, StatusCode.PermissionDenied)]
    [InlineData(ChalkErrorCodes.CommandTimeout, StatusCode.DeadlineExceeded)]
    [InlineData(ChalkErrorCodes.SourceTimeout, StatusCode.DeadlineExceeded)]
    [InlineData(ChalkErrorCodes.MemoryBudgetExceeded, StatusCode.ResourceExhausted)]
    [InlineData(ChalkErrorCodes.PlannerUnavailable, StatusCode.Unavailable)]
    [InlineData(ChalkErrorCodes.SourceFailed, StatusCode.Internal)]
    [InlineData(ChalkErrorCodes.ExecutionFailed, StatusCode.Internal)]
    [InlineData(ChalkErrorCodes.PlanBreaksEntitlements, StatusCode.Internal)]
    public void Each_code_has_the_status_of_its_kind(string code, StatusCode expected) =>
        Assert.Equal(expected, Errors.StatusOf(code));

    [Fact]
    public void A_cancel_is_Cancelled_and_a_passed_deadline_DeadlineExceeded()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));

        var cancelled = Errors.ToRpc(new OperationCanceledException(), new Call(clock.GetUtcNow().UtcDateTime.AddMinutes(1)), clock, NullLogger.Instance);
        var late = Errors.ToRpc(new OperationCanceledException(), new Call(clock.GetUtcNow().UtcDateTime.AddSeconds(-1)), clock, NullLogger.Instance);

        Assert.Equal(StatusCode.Cancelled, cancelled.StatusCode);
        Assert.Equal(StatusCode.DeadlineExceeded, late.StatusCode);
    }

    [Fact]
    public void Anything_else_is_Internal_with_a_correlation_id_and_no_detail()
    {
        var clock = TimeProvider.System;
        var failure = Errors.ToRpc(new InvalidOperationException("the inside of the server"), new Call(DateTime.MaxValue), clock, NullLogger.Instance);

        Assert.Equal(StatusCode.Internal, failure.StatusCode);
        Assert.DoesNotContain("inside", failure.Status.Detail, StringComparison.Ordinal);
        Assert.NotNull(Trailer(failure, "chalkql-correlation-id"));
    }

    /// <summary>
    /// A row whose second column fails when it is read, once armed, with a detail no client may see. The
    /// source reads every row when it is built, for its statistics, so it is armed after that.
    /// </summary>
    public sealed class Brittle(int id, Fuse fuse)
    {
        public const string Detail = "the vault code is 4711";

        public int Id { get; } = id;

        public Fuse Fuse { get; } = fuse;

        public string Secret => Fuse.Armed ? throw new InvalidOperationException(Detail) : "fine";
    }

    public sealed class Fuse
    {
        public volatile bool Armed;
    }

    /// <summary>A call context with a deadline, and nothing else.</summary>
    private sealed class Call(DateTime deadline) : ServerCallContext
    {
        protected override string MethodCore => "test";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "test";
        protected override DateTime DeadlineCore => deadline;
        protected override Metadata RequestHeadersCore => [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
