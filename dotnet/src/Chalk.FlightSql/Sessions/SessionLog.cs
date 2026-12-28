using System.Net;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql.Sessions;

/// <summary>
/// What sessions log, under <c>Chalk.FlightSql.Sessions</c>: every handshake accepted or refused, with the
/// subject, the key's identifier, the address and the reason (design 92 §5.5), and every sign-in and key
/// change. Never a connection key, a password, a bearer or an authorization header.
/// </summary>
internal static partial class SessionLog
{
    public const string Category = "Chalk.FlightSql.Sessions";

    [LoggerMessage(EventId = 100, Level = LogLevel.Information,
        Message = "handshake accepted for subject {Subject} with key {KeyId} from {Address}; connection {Connection} until {Expires:O}")]
    public static partial void HandshakeAccepted(ILogger logger, string subject, string keyId, IPAddress? address, string connection, DateTimeOffset expires);

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning,
        Message = "handshake refused for subject {Subject} with key {KeyId} from {Address}: {Reason}")]
    public static partial void HandshakeRefused(ILogger logger, string? subject, string? keyId, IPAddress? address, string reason);

    [LoggerMessage(EventId = 102, Level = LogLevel.Debug,
        Message = "call accepted for subject {Subject} with key {KeyId} from {Address} on connection {Connection}")]
    public static partial void CallAccepted(ILogger logger, string subject, string keyId, IPAddress? address, string connection);

    [LoggerMessage(EventId = 103, Level = LogLevel.Information,
        Message = "call refused for subject {Subject} with key {KeyId} from {Address}: {Reason}")]
    public static partial void CallRefused(ILogger logger, string? subject, string? keyId, IPAddress? address, string reason);

    [LoggerMessage(EventId = 104, Level = LogLevel.Information,
        Message = "subject {Subject} signed in from {Address}: session {SignIn} until {Expires:O}")]
    public static partial void SignedIn(ILogger logger, string subject, string signIn, IPAddress? address, DateTimeOffset expires);

    [LoggerMessage(EventId = 105, Level = LogLevel.Information,
        Message = "sign-in refused for subject {Subject} from {Address}: {Reason}")]
    public static partial void SignInRefused(ILogger logger, string subject, IPAddress? address, string reason);

    [LoggerMessage(EventId = 106, Level = LogLevel.Information,
        Message = "session {SignIn} of subject {Subject} ended: {Reason}")]
    public static partial void SignedOut(ILogger logger, string subject, string signIn, string reason);

    [LoggerMessage(EventId = 107, Level = LogLevel.Information,
        Message = "subject {Subject} created connection key {KeyId}, until {Expires:O}")]
    public static partial void KeyCreated(ILogger logger, string subject, string keyId, DateTimeOffset expires);

    [LoggerMessage(EventId = 108, Level = LogLevel.Information,
        Message = "subject {Subject} revoked connection key {KeyId}")]
    public static partial void KeyRevoked(ILogger logger, string subject, string keyId);

    [LoggerMessage(EventId = 110, Level = LogLevel.Warning,
        Message = "connection key {KeyId} of subject {Subject} was presented as a bearer from {Address}, where a driver may show it, and has been revoked")]
    public static partial void KeyRevokedAsExposed(ILogger logger, string subject, string keyId, IPAddress? address);

    [LoggerMessage(EventId = 109, Level = LogLevel.Error,
        Message = "a session store failed, and the {Call} was refused; the caller was given correlation id {Correlation}")]
    public static partial void StoreFailed(ILogger logger, string call, Guid correlation, Exception failure);
}
