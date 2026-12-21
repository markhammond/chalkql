using System.Globalization;
using System.Text.Encodings.Web;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Chalk.FlightSql.Sessions;

/// <summary>
/// The session scheme: every call after the handshake presents its bearer, and is checked again against the
/// bearer, the address, the sign-in and the key (design 92 §5.5). A sign-in's end takes effect on the next
/// call; a result already streaming finishes.
/// </summary>
/// <remarks>
/// <para>
/// A bearer this scheme did not issue is not its business, and it answers nothing, so another scheme the
/// host registered may authenticate the call. A connection key presented as a bearer, as Apache's ODBC
/// driver sends its <c>token</c> property, is refused: a key is accepted only as the Basic password.
/// </para>
/// <para>
/// A refusal is an authentication failure carrying the gRPC status the client is to see, which the endpoint
/// passes on: <c>Unauthenticated</c> for a bearer or a key that is no longer good, <c>FailedPrecondition</c>
/// naming the sign-in page for a sign-in that has ended or a call from another address.
/// </para>
/// </remarks>
internal sealed class SessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggers,
    UrlEncoder encoder,
    ChalkSessions sessions,
    SessionBearers bearers)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggers, encoder)
{
    public const string TokenNotSupported =
        "This server takes a connection key only as the password, with your user name: set uid and pwd in the "
        + "connection, not token.";

    private readonly ILogger _log = loggers.CreateLogger(SessionLog.Category);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var address = Context.Connection.RemoteIpAddress;
        var token = header[7..].Trim();
        if (token.StartsWith("cqk_", StringComparison.Ordinal))
        {
            SessionLog.CallRefused(_log, null, null, address, "a connection key presented as a bearer");
            return Refuse(StatusCode.Unauthenticated, TokenNotSupported);
        }

        if (!token.StartsWith("cqb_", StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        if (bearers.Open(token) is not { } bearer)
        {
            SessionLog.CallRefused(_log, null, null, address, "a bearer this server did not issue, or that was altered");
            return Refuse(StatusCode.Unauthenticated, "The connection's sign-in was not accepted. Connect again.");
        }

        SignInRecord? signIn;
        ConnectionKeyRecord? key;
        try
        {
            (signIn, key) = await sessions.CurrentAsync(bearer, Context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            var correlation = Guid.NewGuid();
            SessionLog.StoreFailed(_log, "call", correlation, failure);
            return Refuse(
                StatusCode.Internal,
                string.Create(CultureInfo.InvariantCulture, $"The server could not check the connection; its detail is in the server's log under correlation id {correlation}."));
        }

        if (!sessions.Good(key))
        {
            SessionLog.CallRefused(_log, bearer.Subject, bearer.Key, address, "the key was revoked or has expired");
            return Refuse(StatusCode.Unauthenticated, SessionHandshake.KeyNotAccepted);
        }

        if (bearer.Expires <= sessions.Now || !sessions.Live(signIn))
        {
            SessionLog.CallRefused(_log, bearer.Subject, bearer.Key, address, "the sign-in has ended");
            return Refuse(StatusCode.FailedPrecondition, SessionHandshake.SignInFirst(sessions.Options));
        }

        if (!sessions.Addresses.Matches(bearer.Address, address))
        {
            SessionLog.CallRefused(_log, bearer.Subject, bearer.Key, address, "the call is not from the sign-in's address");
            return Refuse(StatusCode.FailedPrecondition, SessionHandshake.SignInFirst(sessions.Options));
        }

        SessionLog.CallAccepted(_log, bearer.Subject, bearer.Key, address, bearer.Connection);
        var principal = ChalkSessions.PrincipalFor(signIn!, bearer.Key, bearer.Connection);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    private static AuthenticateResult Refuse(StatusCode status, string message) =>
        AuthenticateResult.Fail(Errors.Refuse(status, message));
}
