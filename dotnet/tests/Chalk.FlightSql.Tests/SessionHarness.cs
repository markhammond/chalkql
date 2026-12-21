using System.Net;
using System.Text;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Flight.Sql.Client;
using Chalk.Client;
using Chalk.FlightSql.Sessions;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// The endpoint with sessions on (design 92 §5): stores the test can reach, a sign-in page's calls through
/// <see cref="ChalkSessions"/>, and a client that hands its key over as Apache's ODBC driver does, once, as
/// HTTP Basic in <c>Handshake</c>, then sends the bearer it is given on every call.
/// </summary>
public sealed class SessionHarness : IAsyncDisposable
{
    public const string SignInPage = "https://chalk.example/sign-in";
    public const string Home = "203.0.113.7";

    private readonly List<string> _keys = [];

    private SessionHarness(EndpointHost host, IConnectionKeyStore keys, ISignInStore signIns)
    {
        Host = host;
        KeyStore = keys;
        SignInStore = signIns;
        Sessions = host.Services.GetRequiredService<ChalkSessions>();
    }

    public EndpointHost Host { get; }

    public ChalkSessions Sessions { get; }

    public IConnectionKeyStore KeyStore { get; }

    public ISignInStore SignInStore { get; }

    /// <summary>Every key the harness created, so that a test can say none of them reached a log or a message.</summary>
    public IReadOnlyList<string> Keys => _keys;

    public static async Task<SessionHarness> StartAsync(
        ChalkEngine engine,
        ChalkSessionOptions? sessions = null,
        IConnectionKeyStore? keys = null,
        ISignInStore? signIns = null,
        Func<FlightSqlCaller, CancellationToken, ValueTask<RequestContext?>>? contextFor = null,
        Action<WebApplication>? beforeMap = null,
        bool allowInsecureTransport = false)
    {
        keys ??= new InMemoryConnectionKeyStore();
        signIns ??= new InMemorySignInStore();
        var host = await EndpointHost.StartAsync(
            engine,
            new ChalkFlightSqlOptions
            {
                AuthenticationSchemes = [ChalkSessionDefaults.AuthenticationScheme],
                ContextFor = contextFor,
                AllowInsecureTransport = allowInsecureTransport,
            },
            services: s =>
            {
                s.AddSingleton(keys);
                s.AddSingleton(signIns);
                s.AddAuthentication().AddChalkSessions(sessions ?? new ChalkSessionOptions { SignInUrl = new Uri(SignInPage) });
            },
            beforeMap: beforeMap);
        return new SessionHarness(host, keys, signIns);
    }

    /// <summary>A sign-in with a second factor, from <paramref name="address"/>, as the sign-in page would make it.</summary>
    public async Task<ChalkSignIn> SignInAsync(string subject = "alice", string address = Home, IReadOnlyList<string>? amr = null, string? acr = null, DateTimeOffset? authTime = null)
    {
        var grant = new SignInGrant
        {
            Subject = subject,
            UserName = subject + "@example.com",
            Amr = amr ?? ["pwd", "mfa"],
            Acr = acr,
            AuthTime = authTime,
            Attributes = new Dictionary<string, IReadOnlyList<string>> { ["tenant"] = ["t-" + subject] },
        };
        return await Sessions.SignInAsync(grant, IPAddress.Parse(address), Ct);
    }

    public async Task<CreatedConnectionKey> KeyAsync(string subject = "alice")
    {
        var created = await Sessions.CreateKeyAsync(subject, subject + "@example.com", "laptop", Ct);
        _keys.Add(created.Key);
        return created;
    }

    /// <summary>The handshake, as the ODBC driver makes it with <c>uid</c> and <c>pwd</c>: the bearer from the reply's headers.</summary>
    public async Task<string> HandshakeAsync(string userName, string key, string address = Home, bool tls = true)
    {
        _keys.Add(key);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(userName + ":" + key));
        return await HandshakeWithAsync("Basic " + basic, address, tls);
    }

    public async Task<string> HandshakeWithAsync(string authorization, string address = Home, bool tls = true)
    {
        var client = Host.Flight(subject: null, address: address, tls: tls);
        var call = client.Handshake(new Metadata { { "authorization", authorization } });
        await call.RequestStream.CompleteAsync();
        while (await call.ResponseStream.MoveNext(Ct))
        {
        }

        var headers = await call.ResponseHeadersAsync;
        var bearer = headers.GetValue("authorization");
        Assert.NotNull(bearer);
        Assert.StartsWith("Bearer ", bearer, StringComparison.Ordinal);
        return bearer;
    }

    /// <summary>A Flight SQL client sending <paramref name="bearer"/> on every call, from <paramref name="address"/>.</summary>
    public FlightSqlClient Sql(string bearer, string address = Home) =>
        Host.Sql(subject: null, address: address, headers: new Dictionary<string, string> { ["authorization"] = bearer });

    public FlightClient Flight(string bearer, string address = Home) =>
        Host.Flight(subject: null, address: address, headers: new Dictionary<string, string> { ["authorization"] = bearer });

    /// <summary>A connected bearer for a fresh signed-in person with a fresh key.</summary>
    public async Task<string> ConnectAsync(string subject = "alice", string address = Home)
    {
        await SignInAsync(subject, address);
        var key = await KeyAsync(subject);
        return await HandshakeAsync(subject + "@example.com", key.Key, address);
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}
