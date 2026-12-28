using System.Net;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.FlightSql;
using Chalk.FlightSql.Sessions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;

namespace Chalk.Sample.FlightSql;

/// <summary>What a test changes about the sample host; a real run changes nothing.</summary>
internal sealed class SampleHostOptions
{
    /// <summary>A planner to plan with; null starts the sample's own, from the jar built into ChalkQL.</summary>
    public IQueryPlanner? Planner { get; init; }

    /// <summary>Changes to the builder before anything is read from it: the environment, settings, the server.</summary>
    public Action<WebApplicationBuilder>? Configure { get; init; }

    /// <summary>Middleware to run first, before the forwarded headers and authentication.</summary>
    public Action<WebApplication>? First { get; init; }
}

/// <summary>
/// The sample host (design 92 §2, §6): one process and one port serving the Flight SQL endpoint and the
/// sign-in page, over a ChalkQL engine with an access policy, with OpenID Connect sign-in, sessions, and a
/// connection key store that outlives a restart.
/// </summary>
internal static class SampleHost
{
    public static async Task<WebApplication> BuildAsync(string[] args, SampleHostOptions? options = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        options?.Configure?.Invoke(builder);
        var config = builder.Configuration;
        var publicUrl = new Uri(config["FlightSql:PublicUrl"] ?? "https://localhost:5443");
        var development = string.IsNullOrWhiteSpace(config["Oidc:Authority"]);
        DevIdentityProvider? provider = null;
        if (development)
        {
            // Refused before anything starts, outside Development or off loopback.
            DevIdentityProvider.RequireDevelopmentOnLoopback(builder.Environment.IsDevelopment(), ListeningUrls(config));
            provider = new DevIdentityProvider(publicUrl, TimeProvider.System);
        }

        // The planner and the engine, owned by the host and stopped with it; a planner started for a host
        // that then fails to build is stopped too.
        PlannerProcess? planner = null;
        ChalkEngine? engine = null;
        try
        {
            IQueryPlanner queryPlanner;
            if (options?.Planner is { } given)
            {
                queryPlanner = given;
            }
            else
            {
                planner = await PlannerProcess.StartAsync();
                queryPlanner = planner.CreatePlanner();
            }

            engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
            {
                ContextId = "flight-sql-sample",
                Sources = [SampleData.Source()],
                Planner = queryPlanner,
            });
            var owned = new OwnedResources(engine, planner);
            builder.Services.AddHostedService(_ => owned);

            // Tickets, handles, bearers and cookies are sealed with this key ring: it must outlive a restart.
            builder.Services.AddDataProtection()
                .SetApplicationName("Chalk.Sample.FlightSql")
                .PersistKeysToFileSystem(new DirectoryInfo(config["DataProtection:Keys"] ?? DataPath("data-protection")));

            // The one durable store: keys outlive a restart. Live sign-ins do not, and a person signs in again.
            builder.Services.AddSingleton<IConnectionKeyStore>(new SqliteConnectionKeyStore(config["Keys:Database"] ?? DataPath("keys.db")));
            builder.Services.AddSingleton<ISignInStore, InMemorySignInStore>();

            var sessions = new ChalkSessionOptions
            {
                SignInUrl = new Uri(publicUrl, "/sign-in"),
                MaxSignInAge = config.GetValue<TimeSpan?>("Sessions:MaxSignInAge"),
                IPv4PrefixLength = config.GetValue("Sessions:IPv4PrefixLength", 32),
                IPv6PrefixLength = config.GetValue("Sessions:IPv6PrefixLength", 128),
                CheckAddress = config.GetValue("Sessions:CheckAddress", true),
            };
            var attributes = config.GetSection("Sessions:Attributes").Get<string[]>() ?? ["desk"];
            builder.Services
                .AddAuthentication(o =>
                {
                    o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                    o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                })
                .AddCookie(o =>
                {
                    o.Cookie.Name = "chalk.sample";
                    o.Cookie.HttpOnly = true;
                    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                    o.Cookie.SameSite = SameSiteMode.Lax;
                    o.ExpireTimeSpan = sessions.SessionLifetime;
                    o.SlidingExpiration = false;
                    o.LoginPath = "/sign-in";
                })
                .AddOpenIdConnect(o =>
                {
                    o.Authority = provider?.Issuer ?? config["Oidc:Authority"];
                    o.ClientId = provider is null ? config["Oidc:ClientId"] : DevIdentityProvider.ClientId;
                    o.ClientSecret = provider is null ? config["Oidc:ClientSecret"] : null;
                    o.ResponseType = "code";
                    o.UsePkce = true;
                    o.MapInboundClaims = false;
                    o.SaveTokens = false;
                    o.GetClaimsFromUserInfoEndpoint = false;
                    o.Scope.Clear();
                    foreach (var scope in (config["Oidc:Scopes"] ?? "openid profile").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        o.Scope.Add(scope);
                    }

                    o.TokenValidationParameters.NameClaimType = "name";
                    o.Events = OidcSignIn.Events(sessions, config["Oidc:AcrValues"], attributes);
                })
                .AddChalkSessions(sessions);
            builder.Services.AddAuthorization();
            builder.Services.AddAntiforgery();

            builder.Services.AddChalkFlightSql(engine.WithEntitlements(), new ChalkFlightSqlOptions
            {
                AuthenticationSchemes = [ChalkSessionDefaults.AuthenticationScheme],
                ContextFor = (caller, _) => ValueTask.FromResult(SampleData.ContextFor(caller.User)),
                AllowInsecureTransport = config.GetValue("FlightSql:AllowInsecureTransport", false),
            });

            var app = builder.Build();
            options?.First?.Invoke(app);

            // Behind a proxy, the forwarded headers give the caller's address and whether the outer hop was
            // TLS, believed only from the proxies named here. The sign-in page and the endpoint must be
            // reached by the same path, or the addresses never match.
            var proxies = config.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
            if (proxies.Length > 0)
            {
                var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
                forwarded.KnownProxies.Clear();
                forwarded.KnownIPNetworks.Clear();
                foreach (var proxy in proxies)
                {
                    forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
                }

                app.UseForwardedHeaders(forwarded);
            }

            app.UseAuthentication();
            app.UseAuthorization();
            app.UseAntiforgery();
            provider?.Map(app);
            SignInPages.Map(app, development);
            app.MapChalkFlightSql();
            return app;
        }
        catch
        {
            if (engine is not null)
            {
                await engine.DisposeAsync();
            }

            if (planner is not null)
            {
                await planner.DisposeAsync();
            }

            throw;
        }
    }

    /// <summary>Every address the host is configured to listen on: <c>urls</c>, and each Kestrel endpoint.</summary>
    internal static IEnumerable<string> ListeningUrls(IConfiguration config)
    {
        foreach (var url in (config["urls"] ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return url;
        }

        foreach (var endpoint in config.GetSection("Kestrel:Endpoints").GetChildren())
        {
            if (endpoint["Url"] is { } url)
            {
                yield return url;
            }
        }
    }

    private static string DataPath(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chalk.Sample.FlightSql", name);

    /// <summary>The engine and the planner, stopped when the host is.</summary>
    private sealed class OwnedResources(ChalkEngine engine, PlannerProcess? planner) : IHostedService, IAsyncDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            await engine.DisposeAsync();
            if (planner is not null)
            {
                await planner.DisposeAsync();
            }
        }
    }
}
