using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Chalk.TestKit;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sample.Excel.Tests;

/// <summary>One planner, one certificate and one private folder for a test class's sample hosts.</summary>
public sealed class SampleFixture : IAsyncLifetime
{
    private SidecarFixture? _sidecar;

    public string Folder { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        _sidecar = await SidecarFixture.StartAsync(TestContext.Current.CancellationToken);
        Folder = Directory.CreateTempSubdirectory("chalk-excel-").FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        WriteCertificate();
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

    /// <summary>
    /// The sample host as a person runs it, in Development, its stores in the private folder: the page on a Unix
    /// socket there, and the SQL Server endpoint on 127.0.0.1, at a port the system picks.
    /// </summary>
    public async Task<WebApplication> StartAsync(params (string Key, string Value)[] settings)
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
                    builder.Configuration["SignInPage:PublicUrl"] = "https://localhost";
                    builder.Configuration["DataProtection:Keys"] = Path.Combine(Folder, "data-protection");
                    builder.Configuration["Keys:Database"] = Path.Combine(Folder, $"keys-{Guid.NewGuid():N}.db");
                    builder.Configuration["Kestrel:Endpoints:Https:Url"] = $"https://unix:{Path.Combine(Folder, $"{Guid.NewGuid():N}"[..8] + ".sock")}";
                    builder.Configuration["SqlServer:Listen"] = "127.0.0.1:0";
                    foreach (var section in new[] { "Kestrel:Certificates:Default", "SqlServer:Certificate" })
                    {
                        builder.Configuration[section + ":Path"] = Path.Combine(Folder, "server.crt");
                        builder.Configuration[section + ":KeyPath"] = Path.Combine(Folder, "server.key");
                    }

                    foreach (var (key, value) in settings)
                    {
                        builder.Configuration[key] = value;
                    }

                    // The provider's discovery, keys and token endpoint are the host's own, on the same socket.
                    builder.Services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
                        o.BackchannelHttpHandler = new SampleHarness.Deferred(() => SampleHarness.Page(built!)));
                },
                // A Unix socket has no address, and the browser is on this machine.
                First = a => a.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
                    return next(context);
                }),
            });
        built = app;
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    /// <summary>A certificate for localhost, made for the run and signed by nobody, in the two files a deployment has.</summary>
    private void WriteCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        File.WriteAllText(Path.Combine(Folder, "server.crt"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(Folder, "server.key"), key.ExportPkcs8PrivateKeyPem());
    }
}

/// <summary>A person at the sample: their browser, and Excel's connection, made with Microsoft's SQL Server client.</summary>
internal static class SampleHarness
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Signs <paramref name="user"/> in with the second step and creates a connection key: the key.</summary>
    public static async Task<string> CreateKeyAsync(WebApplication app, string user)
    {
        var browser = new Browser(app);
        var keys = await browser.SignInAsync(user, secondFactor: true);
        var created = await browser.PostFormAsync("/keys", keys, new() { ["label"] = "laptop" });
        var key = Regex.Match(created, "<code>(cqk_[A-Za-z0-9_-]{43})</code>").Groups[1].Value;
        Assert.NotEmpty(key);
        return key;
    }

    /// <summary>Connects as Excel does, with <paramref name="userName"/> and <paramref name="key"/> as its <em>Database</em> credentials.</summary>
    public static async Task<SqlConnection> ConnectAsync(WebApplication app, string userName, string key)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"127.0.0.1,{Port(app)}",
            InitialCatalog = "chalk",
            UserID = userName,
            Password = key,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectRetryCount = 0,
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(Ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Reaches the host's page over its Unix socket, trusting the certificate made for the run.</summary>
    public static SocketsHttpHandler Page(WebApplication app)
    {
        var socket = Addresses(app).Single(a => a.Contains("unix:", StringComparison.Ordinal));
        var path = socket[(socket.IndexOf("unix:", StringComparison.Ordinal) + "unix:".Length)..];
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            ConnectCallback = async (_, ct) =>
            {
                var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await connection.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                return new NetworkStream(connection, ownsSocket: true);
            },
        };
    }

    private static int Port(WebApplication app) =>
        new Uri(Addresses(app).Single(a => a.Contains("127.0.0.1", StringComparison.Ordinal))).Port;

    private static ICollection<string> Addresses(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;

    /// <summary>A handler made when first used: the page has an address only once the host has started.</summary>
    public sealed class Deferred(Func<HttpMessageHandler> make) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            InnerHandler ??= make();
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>A browser on the host's page: it keeps cookies, follows redirects one at a time, and posts forms.</summary>
    public sealed class Browser(WebApplication app)
    {
        private readonly CookieContainer _cookies = new();
        private readonly HttpClient _client = new(Page(app)) { BaseAddress = new Uri("https://localhost") };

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
