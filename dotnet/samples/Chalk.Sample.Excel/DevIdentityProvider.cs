using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Chalk.Sample.Excel;

/// <summary>A person the development provider can sign in, and their desk, if they have one.</summary>
internal sealed record DevUser(string Subject, string UserName, string Name, string? Desk);

/// <summary>
/// A small OpenID Connect provider for development: discovery, keys, an authorize page that
/// picks a user and offers a second-factor step, and the code exchange with PKCE. It asserts <c>mfa</c> only
/// when the step was taken, so both paths can be shown.
/// </summary>
/// <remarks>
/// It starts only in the Development environment and only when every address the host listens on is
/// loopback, refuses any request that does not come from loopback, and says so on every page. Its signing
/// key is made when it starts and never leaves the process but as its public half. Production points the
/// same sign-in code at Entra ID, Okta, Keycloak or Ping by configuration.
/// </remarks>
internal sealed class DevIdentityProvider
{
    public const string Path = "/dev-idp";
    public const string ClientId = "chalk-sample";

    public const string Banner =
        "Development identity provider: for development on this machine only. It signs anyone in as anyone. "
        + "Never use it for real people or real data.";

    public static readonly IReadOnlyList<DevUser> Users =
    [
        new("u-alice", "alice@example.com", "Alice Example", "1"),
        new("u-bob", "bob@example.com", "Bob Example", "2"),

        // No desk claim, so the host gives her no request context: her connection is refused at the handshake.
        new("u-carol", "carol@example.com", "Carol Example", null),
    ];

    private static readonly HtmlEncoder Html = HtmlEncoder.Default;

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly string _keyId = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(12));
    private readonly ConcurrentDictionary<string, Grant> _codes = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public DevIdentityProvider(Uri publicUrl, TimeProvider clock)
    {
        Issuer = new Uri(publicUrl, Path).ToString();
        RedirectUri = new Uri(publicUrl, "/signin-oidc").ToString();
        _clock = clock;
    }

    /// <summary>The provider's issuer and authority: <c>{public URL}/dev-idp</c>.</summary>
    public string Issuer { get; }

    /// <summary>The one redirect address it sends a code to: the sample's own callback.</summary>
    public string RedirectUri { get; }

    /// <summary>
    /// Refuses to start the provider outside Development or on any address that is not loopback: it signs
    /// anyone in as anyone, so it must never be reachable from another machine.
    /// </summary>
    public static void RequireDevelopmentOnLoopback(bool development, IEnumerable<string> urls)
    {
        if (!development)
        {
            throw new InvalidOperationException(
                "The development identity provider starts only in the Development environment. Set Oidc:Authority "
                + "to your identity provider, or run with ASPNETCORE_ENVIRONMENT=Development on this machine.");
        }

        foreach (var url in urls)
        {
            if (url.Contains("://unix:/", StringComparison.Ordinal))
            {
                // A Unix socket: only this machine reaches it.
                continue;
            }

            if (!Uri.TryCreate(url.Replace("://*", "://wildcard", StringComparison.Ordinal).Replace("://+", "://wildcard", StringComparison.Ordinal), UriKind.Absolute, out var uri)
                || !IsLoopbackHost(uri.Host))
            {
                throw new InvalidOperationException(
                    $"The development identity provider starts only when the host listens on loopback, and it is "
                    + $"configured to listen on {url}. Listen on localhost, 127.0.0.1 or [::1], or set Oidc:Authority.");
            }
        }
    }

    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    public void Map(WebApplication app)
    {
        var group = app.MapGroup(Path).AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || !IsLoopbackHost(http.Request.Host.Host))
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        group.MapGet("/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = Issuer,
            ["authorization_endpoint"] = Issuer + "/authorize",
            ["token_endpoint"] = Issuer + "/token",
            ["jwks_uri"] = Issuer + "/jwks",
            ["response_types_supported"] = new[] { "code" },
            ["subject_types_supported"] = new[] { "public" },
            ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["scopes_supported"] = new[] { "openid", "profile" },
            ["claims_supported"] = new[] { "sub", "name", "preferred_username", "amr", "acr", "auth_time", "desk" },
        }));

        group.MapGet("/jwks", () =>
        {
            var key = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_rsa.ExportParameters(includePrivateParameters: false)) { KeyId = _keyId });
            return Results.Json(new
            {
                keys = new[] { new { kty = key.Kty, use = "sig", alg = "RS256", kid = key.Kid, n = key.N, e = key.E } },
            });
        });

        group.MapGet("/authorize", (HttpRequest request) =>
        {
            if (Check(request.Query) is { } problem)
            {
                return Page("Sign-in refused", $"<p>{Html.Encode(problem)}</p>");
            }

            var hidden = Hidden(request.Query);
            var choices = string.Concat(Users.Select(u =>
                $"<p><button name=\"user\" value=\"{Html.Encode(u.Subject)}\">{Html.Encode(u.Name)} ({Html.Encode(u.UserName)}, {Html.Encode(u.Desk is null ? "no desk" : "desk " + u.Desk)})</button></p>"));
            return Page("Who are you?", $"<form method=\"post\" action=\"{Path}/authorize/first\">{hidden}{choices}</form>");
        });

        group.MapPost("/authorize/first", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (Check(form) is { } problem || Users.FirstOrDefault(u => u.Subject == form["user"]) is not { } user)
            {
                return Page("Sign-in refused", "<p>That request is not one this provider issued a page for.</p>");
            }

            var hidden = Hidden(form) + $"<input type=\"hidden\" name=\"user\" value=\"{Html.Encode(user.Subject)}\">";
            return Page(
                "The second step",
                $"<p>Signed in as {Html.Encode(user.Name)} with a password. A real provider would now ask for a second factor.</p>"
                + $"<form method=\"post\" action=\"{Path}/authorize/complete\">{hidden}"
                + "<p><button name=\"mfa\" value=\"true\">Complete the second step</button></p>"
                + "<p><button name=\"mfa\" value=\"false\">Skip it (the sign-in then shows no second factor)</button></p></form>");
        });

        group.MapPost("/authorize/complete", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (Check(form) is not null || Users.FirstOrDefault(u => u.Subject == form["user"]) is not { } user)
            {
                return Page("Sign-in refused", "<p>That request is not one this provider issued a page for.</p>");
            }

            var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            _codes[code] = new Grant(
                user,
                form["mfa"] == "true",
                form["acr_values"].ToString(),
                form["code_challenge"].ToString(),
                form["nonce"].ToString(),
                _clock.GetUtcNow(),
                _clock.GetUtcNow().AddMinutes(2));
            var state = form["state"].ToString();
            return Results.Redirect($"{RedirectUri}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
        });

        group.MapPost("/token", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (form["grant_type"] != "authorization_code" || form["client_id"] != ClientId || form["redirect_uri"] != RedirectUri)
            {
                return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
            }

            // A code is used once: taken out before it is checked, so a second exchange finds nothing.
            if (!_codes.TryRemove(form["code"].ToString(), out var grant) || grant.Expires <= _clock.GetUtcNow())
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
            }

            var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(grant.Challenge)))
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
            }

            var now = _clock.GetUtcNow();
            var claims = new List<Claim>
            {
                new("sub", grant.User.Subject),
                new("name", grant.User.Name),
                new("preferred_username", grant.User.UserName),
                new("auth_time", grant.AuthTime.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
                new("amr", "pwd"),
            };
            if (grant.User.Desk is { } desk)
            {
                claims.Add(new Claim("desk", desk));
            }

            // Asked for a policy by name, it answers as PingOne documents: acr names the policy completed, and
            // amr is not promised to say mfa. Asked for none, it answers in the usual way.
            if (grant.Policy.Length > 0)
            {
                claims.Add(new Claim("acr", grant.SecondFactor ? grant.Policy : "Single_Factor"));
            }
            else if (grant.SecondFactor)
            {
                claims.Add(new Claim("amr", "mfa"));
            }

            if (!string.IsNullOrEmpty(grant.Nonce))
            {
                claims.Add(new Claim("nonce", grant.Nonce));
            }

            var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = ClientId,
                Subject = new ClaimsIdentity(claims),
                IssuedAt = now.UtcDateTime,
                NotBefore = now.UtcDateTime,
                Expires = now.AddMinutes(5).UtcDateTime,
                SigningCredentials = new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = _keyId }, SecurityAlgorithms.RsaSha256),
            });
            return Results.Json(new
            {
                id_token = idToken,
                access_token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
                token_type = "Bearer",
                expires_in = 300,
            });
        });
    }

    /// <summary>Why an authorization request is not one to answer, or null.</summary>
    private string? Check(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> parameters)
    {
        var p = parameters.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
        if (p.GetValueOrDefault("client_id") != ClientId)
        {
            return "The client is not one this provider knows.";
        }

        if (p.GetValueOrDefault("redirect_uri") != RedirectUri)
        {
            return "The redirect address is not the one registered for the client.";
        }

        if (p.GetValueOrDefault("response_type") != "code")
        {
            return "This provider answers only the authorization code flow.";
        }

        if (p.GetValueOrDefault("code_challenge_method") != "S256" || string.IsNullOrEmpty(p.GetValueOrDefault("code_challenge")))
        {
            return "This provider requires PKCE with S256.";
        }

        return null;
    }

    private static string Hidden(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> parameters)
    {
        string[] kept = ["client_id", "redirect_uri", "response_type", "scope", "state", "nonce", "code_challenge", "code_challenge_method", "acr_values"];
        return string.Concat(parameters
            .Where(kv => kept.Contains(kv.Key, StringComparer.Ordinal))
            .Select(kv => $"<input type=\"hidden\" name=\"{Html.Encode(kv.Key)}\" value=\"{Html.Encode(kv.Value.ToString())}\">"));
    }

    private static IResult Page(string title, string body) =>
        Results.Content(
            $"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{Html.Encode(title)}</title></head><body>"
            + $"<p role=\"alert\"><strong>{Html.Encode(Banner)}</strong></p><h1>{Html.Encode(title)}</h1>{body}</body></html>",
            "text/html; charset=utf-8");

    private sealed record Grant(DevUser User, bool SecondFactor, string Policy, string Challenge, string Nonce, DateTimeOffset AuthTime, DateTimeOffset Expires);
}
