using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Chalk.FlightSql.Sessions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;

namespace Chalk.Sample.FlightSql;

/// <summary>
/// The sign-in page and the key page, on the same port as the endpoint (design 92 §6): sign in with a second
/// factor, create a connection key for Excel (shown once), see and revoke keys, sign out.
/// </summary>
internal static class SignInPages
{
    private static readonly HtmlEncoder Html = HtmlEncoder.Default;

    public static void Map(WebApplication app, bool development)
    {
        app.MapGet("/", async (HttpContext http, ChalkSessions sessions) =>
        {
            var user = http.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                return Page(development, "ChalkQL for Excel", "<p>Sign in to use ChalkQL from Excel, or to create a connection key.</p><p><a href=\"/sign-in\">Sign in</a></p>");
            }

            var live = await LiveHereAsync(http, sessions);
            var status = live is { } session
                ? $"<p>Signed in for Excel from this address until {Html.Encode(session.Expires.ToString("u", CultureInfo.InvariantCulture))}. Refresh your workbook.</p>"
                : "<p>Not signed in for Excel from this address. <a href=\"/sign-in\">Sign in again</a>.</p>";
            return Page(development, "ChalkQL for Excel", $"<p>Hello, {Html.Encode(user.FindFirst("name")?.Value ?? user.FindFirst("sub")?.Value ?? "")}.</p>{status}<p><a href=\"/keys\">Connection keys</a></p>{SignOutForm(http)}");
        });

        app.MapGet("/sign-in", () => Results.Challenge(
            new AuthenticationProperties { RedirectUri = "/keys" },
            [OpenIdConnectDefaults.AuthenticationScheme]));

        app.MapGet("/keys", async (HttpContext http, ChalkSessions sessions) =>
        {
            var subject = Subject(http.User);
            var rows = string.Concat((await sessions.ListKeysAsync(subject, http.RequestAborted)).Select(k =>
                $"<tr><td>{Html.Encode(k.Label)}</td><td>{Html.Encode(k.Id)}</td><td>{When(k.Created)}</td><td>{When(k.Expires)}</td><td>{When(k.LastUsed)}</td>"
                + $"<td>{(k.Revoked is { } revoked ? "revoked " + When(revoked) : RevokeForm(http, k.Id))}</td></tr>"));
            return Page(
                development,
                "Connection keys",
                "<p>Excel keeps a connection key as its password. It works only while you are signed in here, from the same address.</p>"
                + "<table><thead><tr><th>Label</th><th>Id</th><th>Created</th><th>Expires</th><th>Last used</th><th></th></tr></thead>"
                + $"<tbody>{rows}</tbody></table>"
                + $"<form method=\"post\" action=\"/keys\">{Token(http)}<label>Label (for example, the machine it is for) <input name=\"label\" maxlength=\"200\" required></label> <button>Create a key</button></form>"
                + "<p><a href=\"/\">Home</a></p>");
        }).RequireAuthorization();

        app.MapPost("/keys", async (HttpContext http, ChalkSessions sessions, [FromForm] string label) =>
        {
            CreatedConnectionKey created;
            try
            {
                created = await sessions.CreateKeyAsync(Subject(http.User), UserName(http.User), label.Trim(), http.RequestAborted);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                return Page(development, "No key created", $"<p>{Html.Encode(e.Message)}</p><p><a href=\"/keys\">Back</a></p>");
            }

            // Shown once, here, and never again: the server keeps only its hash.
            http.Response.Headers.CacheControl = "no-store";
            return Page(
                development,
                "Your new connection key",
                "<p>Copy it into Excel now. It is not shown again.</p>"
                + $"<p>User name: <code>{Html.Encode(created.Record.UserName)}</code></p>"
                + $"<p>Connection key (the password): <code>{Html.Encode(created.Key)}</code></p>"
                + $"<p>It expires {When(created.Record.Expires)}.</p><p><a href=\"/keys\">Done</a></p>");
        }).RequireAuthorization();

        app.MapPost("/keys/revoke", async (HttpContext http, ChalkSessions sessions, [FromForm] string id) =>
        {
            await sessions.RevokeKeyAsync(Subject(http.User), id, http.RequestAborted);
            return Results.Redirect("/keys");
        }).RequireAuthorization();

        app.MapPost("/sign-out", async (HttpContext http, ChalkSessions sessions, [FromForm] string? reason) =>
        {
            if (http.Connection.RemoteIpAddress is { } address)
            {
                await sessions.SignOutAsync(Subject(http.User), address, http.RequestAborted);
            }

            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/");
        }).RequireAuthorization();
    }

    private static async Task<SignInRecord?> LiveHereAsync(HttpContext http, ChalkSessions sessions)
    {
        var now = (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var here = http.Connection.RemoteIpAddress is { } address ? AddressText(address) : null;
        return (await sessions.ListSignInsAsync(Subject(http.User), http.RequestAborted))
            .Where(s => s.Ended is null && s.Expires > now && s.Address == here)
            .OrderByDescending(s => s.SignedIn)
            .FirstOrDefault();
    }

    private static string AddressText(System.Net.IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    private static string Subject(ClaimsPrincipal user) =>
        user.FindFirst("sub")?.Value ?? throw new InvalidOperationException("The signed-in person has no subject.");

    private static string UserName(ClaimsPrincipal user) =>
        user.FindFirst("preferred_username")?.Value ?? user.FindFirst("email")?.Value ?? user.FindFirst("name")?.Value ?? Subject(user);

    private static string When(DateTimeOffset? instant) =>
        instant is { } at ? Html.Encode(at.ToString("u", CultureInfo.InvariantCulture)) : "never";

    private static string Token(HttpContext http)
    {
        var tokens = http.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);
        return $"<input type=\"hidden\" name=\"{Html.Encode(tokens.FormFieldName)}\" value=\"{Html.Encode(tokens.RequestToken ?? "")}\">";
    }

    private static string RevokeForm(HttpContext http, string id) =>
        $"<form method=\"post\" action=\"/keys/revoke\">{Token(http)}<input type=\"hidden\" name=\"id\" value=\"{Html.Encode(id)}\"><button>Revoke</button></form>";

    private static string SignOutForm(HttpContext http) =>
        $"<form method=\"post\" action=\"/sign-out\">{Token(http)}<button>Sign out</button></form>";

    private static IResult Page(bool development, string title, string body) =>
        Results.Content(
            $"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{Html.Encode(title)}</title></head><body>"
            + (development ? $"<p role=\"alert\"><strong>{Html.Encode(DevIdentityProvider.Banner)}</strong></p>" : "")
            + $"<h1>{Html.Encode(title)}</h1>{body}</body></html>",
            "text/html; charset=utf-8");
}
