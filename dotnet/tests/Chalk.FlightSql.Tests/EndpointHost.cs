using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Flight.Sql.Client;
using Chalk.Client;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// The endpoint in an ASP.NET Core host on the in-memory test server: no port is opened, and every call
/// goes through the host's whole pipeline. The test brings its own authentication scheme, which names the
/// caller from a request header, and its own clock.
/// </summary>
public sealed class EndpointHost : IAsyncDisposable
{
    public const string SubjectHeader = "x-test-subject";
    public const string AddressHeader = "x-test-address";

    private readonly WebApplication _app;
    private readonly TestServer _server;
    private readonly List<GrpcChannel> _channels = [];

    private EndpointHost(WebApplication app, FakeTimeProvider clock, CapturedLog log, IDataProtectionProvider protection)
    {
        _app = app;
        _server = app.GetTestServer();
        Clock = clock;
        Log = log;
        Protection = protection;
    }

    public FakeTimeProvider Clock { get; }

    public CapturedLog Log { get; }

    /// <summary>The host's Data Protection, so a second host can share its key ring, as instances behind one name do.</summary>
    public IDataProtectionProvider Protection { get; }

    public IServiceProvider Services => _app.Services;

    public static Task<EndpointHost> StartAsync(
        Chalk.Entitlements.EntitledEngine entitled,
        ChalkFlightSqlOptions options,
        Action<IServiceCollection>? services = null,
        Action<WebApplication>? beforeMap = null,
        IDataProtectionProvider? sharedKeys = null,
        FakeTimeProvider? clock = null) =>
        StartAsync(s => s.AddChalkFlightSql(entitled, options), services, beforeMap, sharedKeys, clock);

    public static Task<EndpointHost> StartAsync(
        ChalkEngine engine,
        ChalkFlightSqlOptions? options = null,
        Action<IServiceCollection>? services = null,
        Action<WebApplication>? beforeMap = null,
        IDataProtectionProvider? sharedKeys = null,
        FakeTimeProvider? clock = null) =>
        StartAsync(s => s.AddChalkFlightSql(engine, options ?? new ChalkFlightSqlOptions()), services, beforeMap, sharedKeys, clock);

    private static async Task<EndpointHost> StartAsync(
        Action<IServiceCollection> endpoint,
        Action<IServiceCollection>? services = null,
        Action<WebApplication>? beforeMap = null,
        IDataProtectionProvider? sharedKeys = null,
        FakeTimeProvider? clock = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        clock ??= new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var log = new CapturedLog();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(log);
        builder.Services.AddSingleton<TimeProvider>(clock);
        // A key ring of the test's own, in memory: never the profile's. A second host may share it, as
        // instances behind one name share theirs.
        builder.Services.AddSingleton(sharedKeys ?? new EphemeralDataProtectionProvider());

        builder.Services
            .AddAuthentication(HeaderScheme.Name)
            .AddScheme<AuthenticationSchemeOptions, HeaderScheme>(HeaderScheme.Name, _ => { });
        endpoint(builder.Services);
        services?.Invoke(builder.Services);

        var app = builder.Build();
        // Stands in for the network: the address a call comes from, which the in-memory server has none of.
        app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue(AddressHeader, out var address))
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(address.ToString());
            }

            return next(context);
        });
        beforeMap?.Invoke(app);
        app.MapChalkFlightSql();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new EndpointHost(app, clock, log, app.Services.GetRequiredService<IDataProtectionProvider>());
    }

    /// <summary>A Flight SQL client calling as <paramref name="subject"/> from <paramref name="address"/>, over TLS unless asked not to.</summary>
    public FlightSqlClient Sql(string? subject = "alice", string address = "203.0.113.7", bool tls = true, IReadOnlyDictionary<string, string>? headers = null) =>
        new(Flight(subject, address, tls, headers));

    /// <summary>A Flight client calling as <paramref name="subject"/>, for the calls the Flight SQL client does not make.</summary>
    public FlightClient Flight(string? subject = "alice", string address = "203.0.113.7", bool tls = true, IReadOnlyDictionary<string, string>? headers = null)
    {
        var all = new Dictionary<string, string>(headers ?? new Dictionary<string, string>()) { [AddressHeader] = address };
        if (subject is not null)
        {
            all[SubjectHeader] = subject;
        }

        var channel = GrpcChannel.ForAddress(
            tls ? "https://localhost" : "http://localhost",
            new GrpcChannelOptions
            {
                HttpHandler = new HeaderHandler(_server.CreateHandler(), all),
                MaxReceiveMessageSize = null,
            });
        _channels.Add(channel);
        return new FlightClient(channel);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var channel in _channels)
        {
            channel.Dispose();
        }

        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
    }

    /// <summary>Adds the test's headers to every request, as a client's call options would.</summary>
    private sealed class HeaderHandler(HttpMessageHandler inner, IReadOnlyDictionary<string, string> headers) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>The test's own scheme: the caller is whoever <see cref="EndpointHost.SubjectHeader"/> names.</summary>
public sealed class HeaderScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "TestHeader";

    /// <summary>A subject that authenticates but carries no <c>sub</c> claim.</summary>
    public const string Nameless = "(nameless)";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(EndpointHost.SubjectHeader, out var subject))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        Claim[] claims = subject == Nameless ? [new Claim(ClaimTypes.Name, "someone")] : [new Claim("sub", subject.ToString())];
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Name)));
    }
}

/// <summary>Every log line the host writes, with its category and any exception, for tests that read them.</summary>
public sealed class CapturedLog : ILoggerProvider
{
    private readonly ConcurrentQueue<(string Category, LogLevel Level, string Text)> _lines = new();

    public IReadOnlyList<(string Category, LogLevel Level, string Text)> Lines => [.. _lines];

    /// <summary>Every line's text, its exception's included, as one string to search.</summary>
    public string All => string.Join("\n", _lines.Select(l => $"{l.Category} {l.Level}: {l.Text}"));

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturedLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._lines.Enqueue((category, logLevel, formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception)));
    }
}
