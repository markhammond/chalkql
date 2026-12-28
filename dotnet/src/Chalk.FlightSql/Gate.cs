using System.Security.Claims;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Chalk.FlightSql;

/// <summary>
/// The check every call passes before it does anything: over TLS, authenticated by one of the host's
/// schemes, with a subject, and with the request context the host's delegate gives it.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint authenticates each call itself rather than through ASP.NET Core's authorization
/// middleware, so that a refusal reaches the client as a gRPC status with a message it can show: the
/// middleware answers with a bare HTTP 401. A scheme that refuses a call with a status of its own, as the
/// session scheme does when a sign-in has lapsed, fails authentication with that <see cref="RpcException"/>,
/// and the gate passes it on.
/// </para>
/// <para>
/// A call not over TLS is refused before any credential is read, unless the host allowed it. Behind a
/// proxy that terminates TLS, the forwarded-headers middleware tells ASP.NET Core what the outer hop was.
/// </para>
/// </remarks>
internal sealed class Gate(EndpointState state)
{
    public async Task<Caller> AdmitAsync(ServerCallContext call, string name)
    {
        var http = call.GetHttpContext();
        RequireTransport(http, name);
        var user = await AuthenticateAsync(http, name, http.Connection.RemoteIpAddress).ConfigureAwait(false);
        return await AdmitAsync(call, name, user).ConfigureAwait(false);
    }

    /// <summary>Refuses a call not over TLS, unless the host allowed it, before any credential is read.</summary>
    public void RequireTransport(HttpContext http, string name)
    {
        if (!state.Options.AllowInsecureTransport && !http.Request.IsHttps)
        {
            EndpointLog.CallRefused(state.Log, name, http.Connection.RemoteIpAddress, "not over TLS");
            throw Errors.Refuse(
                StatusCode.FailedPrecondition,
                "This endpoint takes calls only over TLS. Connect with encryption on (the ODBC driver's "
                + "useEncryption=true, its default).");
        }
    }

    /// <summary>Admits <paramref name="user"/>, already authenticated: its subject, its connection and its context.</summary>
    public async Task<Caller> AdmitAsync(ServerCallContext call, string name, ClaimsPrincipal user)
    {
        var http = call.GetHttpContext();
        var address = http.Connection.RemoteIpAddress;
        var subject = (state.Options.SubjectOf ?? DefaultSubject)(user);
        if (string.IsNullOrEmpty(subject))
        {
            EndpointLog.CallRefused(state.Log, name, address, "no subject");
            throw Errors.Refuse(
                StatusCode.Unauthenticated,
                "The call was authenticated, but names no subject: the server cannot bind what it issues to the caller.");
        }

        Chalk.Client.RequestContext? context = null;
        if (state.Options.ContextFor is { } contextFor)
        {
            context = await contextFor(
                new FlightSqlCaller { User = user, Subject = subject, Address = address },
                call.CancellationToken).ConfigureAwait(false);
            if (context is null)
            {
                EndpointLog.CallRefused(state.Log, name, address, "no request context");
                throw Errors.Refuse(
                    StatusCode.PermissionDenied,
                    "The server gives this caller no request context, so nothing can be run for it.");
            }
        }

        return new Caller
        {
            User = user,
            Subject = subject,
            Connection = user.FindFirst(Caller.ConnectionClaim)?.Value ?? subject,
            Address = address,
            Context = context,
            Native = string.Equals(
                http.Request.Headers[Wire.NativeHeader].ToString(), Wire.Unchanged, StringComparison.OrdinalIgnoreCase),
        };
    }

    private async Task<ClaimsPrincipal> AuthenticateAsync(HttpContext http, string name, System.Net.IPAddress? address)
    {
        RpcException? refusal = null;
        string?[] schemes = state.Options.AuthenticationSchemes.Count > 0
            ? [.. state.Options.AuthenticationSchemes]
            : [null];
        foreach (var scheme in schemes)
        {
            var result = scheme is null
                ? await http.AuthenticateAsync().ConfigureAwait(false)
                : await http.AuthenticateAsync(scheme).ConfigureAwait(false);
            if (result.Succeeded && result.Principal is { } principal)
            {
                http.User = principal;
                return principal;
            }

            refusal ??= result.Failure as RpcException;
        }

        EndpointLog.CallRefused(state.Log, name, address, refusal?.Status.StatusCode.ToString() ?? "not authenticated");
        throw refusal ?? Errors.Refuse(StatusCode.Unauthenticated, "The call was not authenticated.");
    }

    /// <summary>The <c>sub</c> claim, else the name identifier: a stable identifier, never a display name.</summary>
    internal static string? DefaultSubject(ClaimsPrincipal user) =>
        user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
}
