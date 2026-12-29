using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Chalk.Sessions.Tests;

/// <summary>Sessions, their stores and their clock, as a host's container builds them.</summary>
internal sealed class World : IDisposable
{
    public const string SignInPage = "https://chalk.example/sign-in";
    public static readonly IPAddress Home = IPAddress.Parse("203.0.113.7");

    private readonly ServiceProvider _services;

    public World(ChalkSessionOptions? options = null, int maxFailures = 10, FaultyKeys? keys = null, ISignInStore? signIns = null)
    {
        Keys = keys ?? Keys;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IConnectionKeyStore>(Keys);
        services.AddSingleton(signIns ?? new InMemorySignInStore());
        services.AddSingleton<ILoggerFactory>(LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(Log)));
        services.AddChalkSessions(options ?? new ChalkSessionOptions { SignInUrl = new Uri(SignInPage) });
        _services = services.BuildServiceProvider();
        Sessions = _services.GetRequiredService<ChalkSessions>();
        _authenticator = new ConnectionAuthenticator(
            new ConnectionAuthentication
            {
                Identify = [new ConnectionKeyModule()],
                Require = [new LiveSignInRequirement()],
                MaxFailures = maxFailures,
            },
            options?.Environment ?? string.Empty,
            _services);
    }

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));

    public FaultyKeys Keys { get; } = new();

    public CapturedLog Log { get; } = new();

    public ChalkSessions Sessions { get; }

    private readonly ConnectionAuthenticator _authenticator;

    /// <summary>What the endpoint's own check says: null to admit.</summary>
    public string? Admits { get; set; }

    /// <summary>The person as the endpoint's own check was last handed them.</summary>
    public System.Security.Claims.ClaimsPrincipal? Seen { get; private set; }

    public Task<LoginDecision> LogInAsync(string userName, string key, IPAddress address) =>
        _authenticator.LogInAsync(
            new ConnectionAttempt { Credential = new PasswordCredential(userName, key), Address = address, Environment = _authenticator.Environment, Services = _services }, AdmitAsync, TestContext.Current.CancellationToken);

    public Task<string?> AgainAsync(AuthenticatedConnection connection, IPAddress address) =>
        _authenticator.AgainAsync(connection, address, AdmitAsync, TestContext.Current.CancellationToken);

    private ValueTask<string?> AdmitAsync(System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        Seen = user;
        return ValueTask.FromResult(Admits);
    }

    public Task<ChalkSignIn> SignInAsync(
        string subject = "alice", IPAddress? address = null, IReadOnlyList<string>? amr = null, string? acr = null, DateTimeOffset? authTime = null) =>
        Sessions.SignInAsync(
            new SignInGrant
            {
                Subject = subject,
                UserName = subject + "@example.com",
                Amr = amr ?? ["pwd", "mfa"],
                Acr = acr,
                AuthTime = authTime,
                Attributes = new Dictionary<string, IReadOnlyList<string>> { ["tenant"] = ["t-" + subject] },
            },
            address ?? Home,
            TestContext.Current.CancellationToken);

    public Task<CreatedConnectionKey> KeyAsync(string subject = "alice") =>
        Sessions.CreateKeyAsync(subject, subject + "@example.com", "laptop", TestContext.Current.CancellationToken);

    public void Dispose() => _services.Dispose();
}

/// <summary>A key store in memory that counts its lookups by key, and fails when told to.</summary>
internal sealed class FaultyKeys : IConnectionKeyStore
{
    private readonly InMemoryConnectionKeyStore _inner = new();
    private int _lookups;

    public Exception? Fail { get; set; }

    public int Lookups => Volatile.Read(ref _lookups);

    public ValueTask AddAsync(ConnectionKeyRecord key, CancellationToken ct) => _inner.AddAsync(key, ct);

    public ValueTask<ConnectionKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> hash, CancellationToken ct)
    {
        Interlocked.Increment(ref _lookups);
        return Fail is null ? _inner.FindByHashAsync(hash, ct) : throw Fail;
    }

    public ValueTask<ConnectionKeyRecord?> FindAsync(string id, CancellationToken ct) =>
        Fail is null ? _inner.FindAsync(id, ct) : throw Fail;

    public ValueTask<IReadOnlyList<ConnectionKeyRecord>> ListAsync(string subject, CancellationToken ct) => _inner.ListAsync(subject, ct);

    public ValueTask UpdateAsync(ConnectionKeyRecord key, CancellationToken ct) => _inner.UpdateAsync(key, ct);
}

/// <summary>Every log line, for tests that read them.</summary>
internal sealed class CapturedLog : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public string All => string.Join("\n", _lines);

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
            owner._lines.Enqueue($"{category} {logLevel}: {formatter(state, exception)}{(exception is null ? string.Empty : "\n" + exception)}");
    }
}
