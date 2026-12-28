using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Apache.Arrow.Flight.Client;
using Chalk.TestKit;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sample.FlightSql.Tests;

/// <summary>One planner and one private folder for a test class's sample hosts.</summary>
public sealed class SampleFixture : IAsyncLifetime
{
    private SidecarFixture? _sidecar;

    public string Folder { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        _sidecar = await SidecarFixture.StartAsync(TestContext.Current.CancellationToken);
        Folder = Directory.CreateTempSubdirectory("chalk-flight-sample-").FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_sidecar is not null)
        {
            await _sidecar.DisposeAsync();
        }

        if (Folder.Length > 0)
        {
            Directory.Delete(Folder, recursive: true);
        }
    }

    /// <summary>The sample host on the in-memory server, in Development, its stores in the private folder.</summary>
    public async Task<WebApplication> StartAsync()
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
                    builder.Configuration["DataProtection:Keys"] = Path.Combine(Folder, "data-protection");
                    builder.Configuration["Keys:Database"] = Path.Combine(Folder, $"keys-{Guid.NewGuid():N}.db");
                    builder.Configuration["Kestrel:Endpoints:Https:Url"] = "https://localhost:5443";
                    // The provider's discovery, keys and token endpoint, reached through the in-memory server.
                    builder.Services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
                        o.BackchannelHttpHandler = new SampleHarness.Deferred(() => built!.GetTestServer().CreateHandler()));
                },
                // Stands in for the network: the browser and Excel are on this machine.
                First = a => a.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                    return next(context);
                }),
            });
        built = app;
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}

/// <summary>A person at the sample: their browser, and Excel's connection.</summary>
internal static class SampleHarness
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Signs <paramref name="user"/> in with the second step, creates a key, and connects with it: the bearer.</summary>
    public static async Task<string> ConnectAsync(WebApplication app, string user, string userName) =>
        await HandshakeAsync(app, userName, await CreateKeyAsync(app, user));

    /// <summary>Signs <paramref name="user"/> in with the second step and creates a connection key: the key.</summary>
    public static async Task<string> CreateKeyAsync(WebApplication app, string user)
    {
        var browser = new Browser(app.GetTestServer());
        var keys = await browser.SignInAsync(user, secondFactor: true);
        var created = await browser.PostFormAsync("/keys", keys, new() { ["label"] = "laptop" });
        var key = Regex.Match(created, "<code>(cqk_[A-Za-z0-9_-]{43})</code>").Groups[1].Value;
        Assert.NotEmpty(key);
        return key;
    }

    /// <summary>The ODBC driver's handshake with <paramref name="userName"/> and <paramref name="key"/>: the bearer.</summary>
    public static async Task<string> HandshakeAsync(WebApplication app, string userName, string key)
    {
        var call = Flight(app).Handshake(new Metadata { { "authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(userName + ":" + key)) } });
        await call.RequestStream.CompleteAsync();
        while (await call.ResponseStream.MoveNext(Ct))
        {
        }

        return (await call.ResponseHeadersAsync).GetValue("authorization")!;
    }

    public static FlightClient Flight(WebApplication app, string? bearer = null)
    {
        var handler = new Headers(app.GetTestServer().CreateHandler(), bearer is null ? [] : new() { ["authorization"] = bearer });
        return new FlightClient(GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions { HttpHandler = handler, MaxReceiveMessageSize = null }));
    }

    /// <summary>A handler made when first used: the in-memory server exists only once the host is built.</summary>
    public sealed class Deferred(Func<HttpMessageHandler> make) : DelegatingHandler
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
    public sealed class Browser(TestServer server)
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
