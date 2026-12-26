using System.Security.Claims;
using Apache.Arrow.Flight;
using Chalk.Client;
using Chalk.Entitlements;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// What every call passes first (design 92 §5.5 rule 1, §8 step 1): TLS, an authenticated caller from one
/// of the host's schemes, and a subject. And what the host is refused at registration rather than at the
/// first call.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class GateTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_call_not_over_TLS_is_refused_before_any_credential_is_read()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql(tls: false).ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("only over TLS", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_host_may_allow_a_call_not_over_TLS()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine, new ChalkFlightSqlOptions { AllowInsecureTransport = true });

        await host.Sql(tls: false).ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct);
    }

    [Fact]
    public async Task An_unauthenticated_call_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql(subject: null).ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
    }

    [Fact]
    public async Task A_caller_without_a_subject_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var refused = await FailsAsync(() => host.Sql(subject: HeaderScheme.Nameless).ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
        Assert.Contains("names no subject", refused.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_host_may_say_where_the_subject_is()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine, new ChalkFlightSqlOptions { SubjectOf = u => u.FindFirst(ClaimTypes.Name)?.Value });

        await host.Sql(subject: HeaderScheme.Nameless).ExecuteAsync("SELECT Id FROM trades", cancellationToken: Ct);
    }

    [Fact]
    public async Task Without_the_session_scheme_a_handshake_says_the_caller_is_admitted()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var admitted = host.Flight().Handshake();
        await admitted.RequestStream.CompleteAsync();
        Assert.False(await admitted.ResponseStream.MoveNext(Ct));

        var refused = host.Flight(subject: null).Handshake();
        await refused.RequestStream.CompleteAsync();
        Assert.Equal(StatusCode.Unauthenticated, (await FailsAsync(() => refused.ResponseStream.MoveNext(Ct))).StatusCode);
    }

    [Fact]
    public void Options_out_of_range_are_refused_at_registration()
    {
        var engine = (ChalkEngine)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ChalkEngine));
        ChalkFlightSqlOptions[] wrong =
        [
            new() { MaxPreparedStatements = 0 },
            new() { MaxConcurrentResults = 0 },
            new() { HandleLifetime = TimeSpan.Zero },
            new() { StatementTimeout = TimeSpan.Zero },
            new() { AuthenticationSchemes = [" "] },
        ];

        foreach (var options in wrong)
        {
            Assert.Throws<ArgumentException>(() => new ServiceCollection().AddChalkFlightSql(engine, options));
            Assert.Throws<ArgumentException>(() => new ServiceCollection().AddChalkFlightSql(engine.WithEntitlements(), new ChalkFlightSqlOptions
            {
                ContextFor = (_, _) => ValueTask.FromResult<RequestContext?>(RequestContext.Empty),
                MaxPreparedStatements = options.MaxPreparedStatements,
                MaxConcurrentResults = options.MaxConcurrentResults,
                HandleLifetime = options.HandleLifetime,
                StatementTimeout = options.StatementTimeout,
                AuthenticationSchemes = options.AuthenticationSchemes,
            }));
        }

        var twice = new ServiceCollection().AddChalkFlightSql(engine);
        Assert.Throws<InvalidOperationException>(() => twice.AddChalkFlightSql(engine));
    }

    [Fact]
    public async Task Mapping_is_refused_when_no_scheme_could_authenticate_a_call()
    {
        await using var engine = await Desk.EngineAsync(sidecar);

        await using var missing = BuildApp(b =>
        {
            b.Services.AddAuthentication(HeaderScheme.Name).AddScheme<AuthenticationSchemeOptions, HeaderScheme>(HeaderScheme.Name, _ => { });
            b.Services.AddChalkFlightSql(engine, new ChalkFlightSqlOptions { AuthenticationSchemes = ["Missing"] });
        });
        Assert.Contains("'Missing'", Assert.Throws<InvalidOperationException>(() => missing.MapChalkFlightSql()).Message, StringComparison.Ordinal);

        await using var none = BuildApp(b => b.Services.AddChalkFlightSql(engine));
        Assert.Throws<InvalidOperationException>(() => none.MapChalkFlightSql());

        // Two schemes and no default: nothing says which would authenticate a call.
        await using var noDefault = BuildApp(b =>
        {
            b.Services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, HeaderScheme>("One", _ => { })
                .AddScheme<AuthenticationSchemeOptions, HeaderScheme>("Two", _ => { });
            b.Services.AddChalkFlightSql(engine);
        });
        Assert.Contains("default authenticate scheme", Assert.Throws<InvalidOperationException>(() => noDefault.MapChalkFlightSql()).Message, StringComparison.Ordinal);

        await using var notAdded = BuildApp(b =>
            b.Services.AddAuthentication(HeaderScheme.Name).AddScheme<AuthenticationSchemeOptions, HeaderScheme>(HeaderScheme.Name, _ => { }));
        Assert.Contains("AddChalkFlightSql", Assert.Throws<InvalidOperationException>(() => notAdded.MapChalkFlightSql()).Message, StringComparison.Ordinal);
    }

    private static WebApplication BuildApp(Action<WebApplicationBuilder> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        configure(builder);
        return builder.Build();
    }
}
