using System.Globalization;
using System.Net;
using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql.Sessions;

/// <summary>
/// The handshake that turns a connection key into a connection (design 92 §5.5): the ODBC driver sends the
/// user name and the key once, as HTTP Basic, and every later call presents the bearer it is given back.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>Not over TLS: refused, unless the host allowed it, before the credential is read.</item>
/// <item>
/// The key is unknown, expired or revoked, or the user name is not its owner's: <c>Unauthenticated</c>, with
/// one message for all four, and never the key. Each counts against the address; past the limit the next is
/// refused unread.
/// </item>
/// <item>
/// No live sign-in for the key's owner from this address: <c>FailedPrecondition</c>, "Sign in at {url}, then
/// refresh." The key was right, so the client should show the message and not ask for credentials again.
/// </item>
/// <item>The host's delegate gives the owner no request context: refused here, not at the first query.</item>
/// <item>Otherwise the reply's <c>authorization</c> header carries a bearer, expiring with the sign-in.</item>
/// </list>
/// A store that fails refuses the handshake: it is never let through.
/// </remarks>
internal sealed class SessionHandshake(ChalkSessions sessions, SessionBearers bearers, FailedHandshakes failures, ILoggerFactory loggers)
{
    public const string KeyNotAccepted = "The user name or connection key was not accepted.";

    private readonly ILogger _log = loggers.CreateLogger(SessionLog.Category);

    /// <summary>Whether the call carries HTTP Basic credentials: the session handshake's to answer.</summary>
    public static bool IsBasic(ServerCallContext call) =>
        call.GetHttpContext().Request.Headers.Authorization.ToString().StartsWith("Basic ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks the Basic credentials, and writes the bearer into the reply's headers.</summary>
    public async Task AcceptAsync(ServerCallContext call, Gate gate)
    {
        var http = call.GetHttpContext();
        var address = http.Connection.RemoteIpAddress;
        gate.RequireTransport(http, "Handshake");
        if (failures.Exhausted(address))
        {
            SessionLog.HandshakeRefused(_log, null, null, address, "too many failed handshakes from this address");
            throw Errors.Refuse(
                StatusCode.ResourceExhausted,
                "Too many sign-ins with a wrong user name or connection key came from this address. Wait, then try again.");
        }

        if (!TryReadBasic(http, out var userName, out var key))
        {
            Refused(null, null, address, "malformed Basic credentials");
        }

        var (record, reason) = await Guarded(() => sessions.CheckKeyAsync(userName, key, call.CancellationToken), address).ConfigureAwait(false);
        if (reason is not null || record is null)
        {
            Refused(record?.Subject, record?.Id, address, reason ?? "unknown key");
        }

        var signIn = await Guarded(() => sessions.LiveSignInAsync(record!.Subject, address, call.CancellationToken), address).ConfigureAwait(false);
        if (signIn is null)
        {
            SessionLog.HandshakeRefused(_log, record!.Subject, record.Id, address, "no live sign-in from this address");
            throw Errors.Refuse(StatusCode.FailedPrecondition, SignInFirst(sessions.Options));
        }

        var connection = Handles.NewId();
        var principal = ChalkSessions.PrincipalFor(signIn, record!.Id, connection);
        try
        {
            await gate.AdmitAsync(call, "Handshake", principal).ConfigureAwait(false);
        }
        catch (RpcException refused)
        {
            SessionLog.HandshakeRefused(_log, record.Subject, record.Id, address, refused.StatusCode.ToString());
            throw;
        }

        await Guarded(() => sessions.TouchAsync(record, call.CancellationToken), address).ConfigureAwait(false);
        var bearer = bearers.Seal(new Bearer
        {
            Connection = connection,
            SignIn = signIn.Id,
            Key = record.Id,
            Subject = record.Subject,
            UserName = record.UserName,
            Address = signIn.Address,
            Expires = signIn.Expires,
        });
        await call.WriteResponseHeadersAsync(new Metadata { { "authorization", "Bearer " + bearer } }).ConfigureAwait(false);
        SessionLog.HandshakeAccepted(_log, record.Subject, record.Id, address, connection, signIn.Expires);
    }

    /// <summary>The refusal a connection gets while its owner has no live sign-in from where it connects.</summary>
    public static string SignInFirst(ChalkSessionOptions options) =>
        string.Create(CultureInfo.InvariantCulture, $"Sign in at {options.SignInUrl}, then refresh.");

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void Refused(string? subject, string? keyId, IPAddress? address, string reason)
    {
        failures.Failed(address);
        SessionLog.HandshakeRefused(_log, subject, keyId, address, reason);
        throw Errors.Refuse(StatusCode.Unauthenticated, KeyNotAccepted);
    }

    private static bool TryReadBasic(HttpContext http, out string userName, out string key)
    {
        userName = string.Empty;
        key = string.Empty;
        var header = http.Request.Headers.Authorization.ToString();
        if (header.Length <= 6)
        {
            return false;
        }

        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return false;
            }

            userName = text[..colon];
            key = text[(colon + 1)..];
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>A store's answer, or the handshake refused when the store fails: closed, never open.</summary>
    private async Task<T> Guarded<T>(Func<Task<T>> ask, IPAddress? address)
    {
        try
        {
            return await ask().ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            var correlation = Guid.NewGuid();
            SessionLog.StoreFailed(_log, "handshake", correlation, failure);
            SessionLog.HandshakeRefused(_log, null, null, address, "a session store failed");
            throw Errors.Refuse(
                StatusCode.Internal,
                string.Create(CultureInfo.InvariantCulture, $"The server could not check the connection; its detail is in the server's log under correlation id {correlation}."));
        }
    }
}
