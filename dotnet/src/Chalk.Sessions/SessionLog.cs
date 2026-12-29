using System.Net;
using Microsoft.Extensions.Logging;

namespace Chalk.Sessions;

/// <summary>
/// What sessions log, under <c>Chalk.Sessions</c>: every login accepted or refused, with the subject, the
/// key's identifier, the address and the reason, and every sign-in and key change. Never a connection key,
/// a password or a ticket.
/// </summary>
internal static partial class SessionLog
{
    public const string Category = "Chalk.Sessions";

    /// <summary>The category an environment's session lines are filed under: the sessions' own, then its name.</summary>
    public static string CategoryFor(string environment) =>
        environment.Length == 0 ? Category : Category + "." + environment;

    [LoggerMessage(EventId = 111, Level = LogLevel.Information,
        Message = "connection let in for subject {Subject}, identified by {Module} ({By}), from {Address}; connection {Connection}")]
    public static partial void ConnectionLetIn(ILogger logger, string subject, string module, string? by, IPAddress? address, string connection);

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning,
        Message = "connection refused for subject {Subject} with key {KeyId} from {Address}: {Reason}")]
    public static partial void ConnectionRefused(ILogger logger, string? subject, string? keyId, IPAddress? address, string reason);

    [LoggerMessage(EventId = 103, Level = LogLevel.Information,
        Message = "request refused for subject {Subject} with key {KeyId} from {Address}: {Reason}")]
    public static partial void RequestRefused(ILogger logger, string? subject, string? keyId, IPAddress? address, string reason);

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

    [LoggerMessage(EventId = 109, Level = LogLevel.Error,
        Message = "a session store failed, and the {Call} was refused; the caller was given correlation id {Correlation}")]
    public static partial void StoreFailed(ILogger logger, string call, Guid correlation, Exception failure);
}
