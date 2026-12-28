using System.Globalization;
using System.Text.Encodings.Web;
using Chalk.FlightSql.Sessions;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sample.FlightSql;

/// <summary>
/// The OpenID Connect sign-in, handing ChalkQL the result (design 92 §5.3): the person, the attributes the
/// host wants back at connection time, and the provider's proof. ChalkQL checks the proof; a sign-in without
/// it makes no session, and the page says why.
/// </summary>
internal static class OidcSignIn
{
    public static OpenIdConnectEvents Events(ChalkSessionOptions sessions, string? acrValues, IReadOnlyList<string> attributes) => new()
    {
        OnRedirectToIdentityProvider = context =>
        {
            // A host that wants a fresh sign-in for every session sets MaxSignInAge, and asks the provider
            // for one; otherwise the provider owns how often a person proves themself.
            if (sessions.MaxSignInAge is { } age)
            {
                context.ProtocolMessage.MaxAge = ((long)age.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(acrValues))
            {
                context.ProtocolMessage.AcrValues = acrValues;
            }

            return Task.CompletedTask;
        },

        OnTokenValidated = async context =>
        {
            var user = context.Principal!;
            var subject = user.FindFirst("sub")?.Value ?? string.Empty;
            var grant = new SignInGrant
            {
                Subject = subject,
                UserName = user.FindFirst("preferred_username")?.Value
                    ?? user.FindFirst("email")?.Value
                    ?? user.FindFirst("name")?.Value
                    ?? subject,
                Amr = [.. user.FindAll("amr").Select(c => c.Value)],
                Acr = user.FindFirst("acr")?.Value,
                AuthTime = long.TryParse(user.FindFirst("auth_time")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                    : null,
                Attributes = attributes
                    .Select(name => (name, values: user.FindAll(name).Select(c => c.Value).ToList()))
                    .Where(a => a.values.Count > 0)
                    .ToDictionary(a => a.name, a => (IReadOnlyList<string>)a.values),
            };
            var signedIn = await context.HttpContext.RequestServices.GetRequiredService<ChalkSessions>()
                .SignInAsync(grant, context.HttpContext.Connection.RemoteIpAddress, context.HttpContext.RequestAborted);
            if (!signedIn.Accepted)
            {
                context.Fail(signedIn.Refusal!);
            }
        },

        OnRemoteFailure = async context =>
        {
            context.HandleResponse();
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(
                "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Not signed in</title></head><body>"
                + "<h1>Not signed in</h1><p>" + HtmlEncoder.Default.Encode(context.Failure?.Message ?? "The sign-in failed.") + "</p>"
                + "<p><a href=\"/sign-in\">Sign in again</a></p></body></html>");
        },
    };
}
