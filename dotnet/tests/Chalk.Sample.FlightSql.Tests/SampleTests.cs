using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Flight.Sql.Client;
using Chalk.FlightSql.Sessions;
using Chalk.TestKit;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sample.FlightSql.Tests;

/// <summary>
/// The sample host (design 92 §5.6, §8 step 4): the reference provider starts only in Development and on
/// loopback; and on ASP.NET Core's in-memory server, a person signs in with a second factor, creates a key,
/// and Excel's handshake with it reads their own desk's trades.
/// </summary>
public sealed class SampleTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SidecarFixture? _sidecar;
    private string? _folder;

    public async ValueTask InitializeAsync()
    {
        _sidecar = await SidecarFixture.StartAsync(Ct);
        _folder = Directory.CreateTempSubdirectory("chalk-flight-sample-").FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_sidecar is not null)
        {
            await _sidecar.DisposeAsync();
        }

        if (_folder is not null)
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("Production", "https://localhost:5443")]
    [InlineData("Staging", "https://localhost:5443")]
    [InlineData("Development", "https://0.0.0.0:5443")]
    [InlineData("Development", "https://*:5443")]
    [InlineData("Development", "https://+:5443")]
    [InlineData("Development", "https://chalk.example:5443")]
    [InlineData("Development", "https://localhost:5443;https://192.0.2.10:5443")]
    public async Task The_reference_provider_will_not_start_outside_Development_or_off_loopback(string environment, string urls)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SampleHost.BuildAsync(["--environment", environment, "--urls", urls]));

        Assert.Contains("development identity provider", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://localhost:5443")]
    [InlineData("https://127.0.0.1:5443")]
    [InlineData("https://[::1]:5443")]
    [InlineData("http://localhost:5000;https://localhost:5443")]
    public void The_reference_provider_starts_in_Development_on_loopback(string urls) =>
        DevIdentityProvider.RequireDevelopmentOnLoopback(development: true, urls.Split(';'));

    [Fact]
    public async Task Keys_outlive_a_restart_in_the_durable_store()
    {
        var path = Path.Combine(_folder!, "keys.db");
        var key = new ConnectionKeyRecord
        {
            Id = "k1",
            Subject = "u-alice",
            UserName = "alice@example.com",
            Label = "laptop",
            Hash = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
            Created = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000),
            Expires = DateTimeOffset.FromUnixTimeSeconds(1_807_776_000),
        };
        await new SqliteConnectionKeyStore(path).AddAsync(key, Ct);

        var again = new SqliteConnectionKeyStore(path);
        Assert.Equal(key, await again.FindByHashAsync(key.Hash, Ct) is { } found ? found with { Hash = key.Hash } : null);
        Assert.Equal(key.Hash.ToArray(), (await again.FindAsync("k1", Ct))!.Hash.ToArray());
        await again.UpdateAsync(key with { Revoked = key.Created.AddDays(1) }, Ct);
        Assert.Equal(key.Created.AddDays(1), (await new SqliteConnectionKeyStore(path).ListAsync("u-alice", Ct)).Single().Revoked);
        Assert.Null(await again.FindByHashAsync(new byte[32], Ct));
    }

    /// <summary>
    /// The whole path a person takes: sign in at the page through the provider, with the second step;
    /// create a key; and Excel connects with it, reading their own desk's trades and no one else's.
    /// </summary>
    [Fact]
    public async Task A_person_signs_in_with_a_second_factor_creates_a_key_and_Excel_reads_their_desk()
    {
        await using var app = await StartAsync();
        var browser = new Browser(app.GetTestServer());

        var keys = await browser.SignInAsync("u-alice", secondFactor: true);
        var created = await browser.PostFormAsync("/keys", keys, new() { ["label"] = "laptop" });
        var key = Regex.Match(created, "<code>(cqk_[A-Za-z0-9_-]{43})</code>").Groups[1].Value;
        Assert.NotEmpty(key);

        var bearer = await HandshakeAsync(app, "alice@example.com", key);
        var sql = new FlightSqlClient(Flight(app, bearer));
        var info = await sql.ExecuteAsync("SELECT DISTINCT Desk FROM trades", cancellationToken: Ct);
        var desks = new List<int>();
        await foreach (var batch in sql.DoGetAsync(info.Endpoints[0].Ticket, cancellationToken: Ct))
        {
            var column = (Int32Array)batch.Column(0);
            desks.AddRange(Enumerable.Range(0, batch.Length).Select(i => column.GetValue(i)!.Value));
        }

        Assert.Equal([1], desks);
    }

    [Fact]
    public async Task A_sign_in_without_the_second_factor_makes_no_session()
    {
        await using var app = await StartAsync();
        var browser = new Browser(app.GetTestServer());

        var refused = await browser.SignInAsync("u-bob", secondFactor: false, expect: HttpStatusCode.Forbidden);

        Assert.Contains("second factor", refused, StringComparison.Ordinal);
        Assert.Empty(await app.Services.GetRequiredService<ChalkSessions>().ListSignInsAsync("u-bob", Ct));
    }

    // ------------------------------------------------------------------

    private async Task<WebApplication> StartAsync()
    {
        Assert.SkipWhen(!_sidecar!.IsAvailable, _sidecar.SkipReason ?? string.Empty);
        WebApplication? built = null;
        var app = await SampleHost.BuildAsync(
            ["--environment", "Development"],
            new SampleHostOptions
            {
                Planner = _sidecar.CreatePlanner(),
                Configure = builder =>
                {
                    builder.WebHost.UseTestServer();
                    builder.Configuration["FlightSql:PublicUrl"] = "https://localhost";
                    builder.Configuration["DataProtection:Keys"] = Path.Combine(_folder!, "data-protection");
                    builder.Configuration["Keys:Database"] = Path.Combine(_folder!, $"keys-{Guid.NewGuid():N}.db");
                    builder.Configuration["Kestrel:Endpoints:Https:Url"] = "https://localhost:5443";
                    // The provider's discovery, keys and token endpoint, reached through the in-memory server.
                    builder.Services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
                        o.BackchannelHttpHandler = new Deferred(() => built!.GetTestServer().CreateHandler()));
                },
                // Stands in for the network: the browser and Excel are on this machine.
                First = a => a.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                    return next(context);
                }),
            });
        built = app;
        await app.StartAsync(Ct);
        return app;
    }

    private static FlightClient Flight(WebApplication app, string? bearer = null)
    {
        var handler = new Headers(app.GetTestServer().CreateHandler(), bearer is null ? [] : new() { ["authorization"] = bearer });
        return new FlightClient(GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions { HttpHandler = handler, MaxReceiveMessageSize = null }));
    }

    private static async Task<string> HandshakeAsync(WebApplication app, string userName, string key)
    {
        var call = Flight(app).Handshake(new Metadata { { "authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(userName + ":" + key)) } });
        await call.RequestStream.CompleteAsync();
        while (await call.ResponseStream.MoveNext(Ct))
        {
        }

        return (await call.ResponseHeadersAsync).GetValue("authorization")!;
    }

    /// <summary>A handler made when first used: the in-memory server exists only once the host is built.</summary>
    private sealed class Deferred(Func<HttpMessageHandler> make) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            InnerHandler ??= make();
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Headers(HttpMessageHandler inner, Dictionary<string, string> headers) : DelegatingHandler(inner)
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

    /// <summary>A browser on the in-memory server: it keeps cookies, follows redirects one at a time, and posts forms.</summary>
    private sealed class Browser(TestServer server)
    {
        private readonly CookieContainer _cookies = new();
        private readonly HttpClient _client = new(server.CreateHandler()) { BaseAddress = new Uri("https://localhost") };

        /// <summary>Signs in as <paramref name="user"/> through the provider, and returns the page it lands on.</summary>
        public async Task<string> SignInAsync(string user, bool secondFactor, HttpStatusCode expect = HttpStatusCode.OK)
        {
            var authorize = await GetAsync("/sign-in");
            var first = await PostFormAsync("/dev-idp/authorize/first", authorize, new() { ["user"] = user });
            return await PostFormAsync("/dev-idp/authorize/complete", first, new() { ["mfa"] = secondFactor ? "true" : "false" }, expect);
        }

        public async Task<string> GetAsync(string path, HttpStatusCode expect = HttpStatusCode.OK) =>
            await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), expect);

        /// <summary>Posts the form on <paramref name="page"/> to <paramref name="action"/>, its hidden fields and <paramref name="fields"/>.</summary>
        public async Task<string> PostFormAsync(string action, string page, Dictionary<string, string> fields, HttpStatusCode expect = HttpStatusCode.OK)
        {
            var form = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match hidden in Regex.Matches(page, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">"))
            {
                form[WebUtility.HtmlDecode(hidden.Groups[1].Value)] = WebUtility.HtmlDecode(hidden.Groups[2].Value);
            }

            foreach (var (name, value) in fields)
            {
                form[name] = value;
            }

            return await SendAsync(new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) }, expect);
        }

        private async Task<string> SendAsync(HttpRequestMessage request, HttpStatusCode expect)
        {
            for (var hop = 0; hop < 10; hop++)
            {
                var uri = new Uri(_client.BaseAddress!, request.RequestUri!);
                request.RequestUri = uri;
                if (_cookies.GetCookieHeader(uri) is { Length: > 0 } cookie)
                {
                    request.Headers.Add("Cookie", cookie);
                }

                using var response = await _client.SendAsync(request, Ct);
                if (response.Headers.TryGetValues("Set-Cookie", out var set))
                {
                    foreach (var value in set)
                    {
                        _cookies.SetCookies(uri, value);
                    }
                }

                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    request = new HttpRequestMessage(HttpMethod.Get, location.IsAbsoluteUri ? location : new Uri(uri, location));
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(Ct);
                Assert.True(expect == response.StatusCode, $"{request.Method} {uri.PathAndQuery}: {(int)response.StatusCode}\n{body}");
                return body;
            }

            throw new InvalidOperationException("too many redirects");
        }
    }
}
