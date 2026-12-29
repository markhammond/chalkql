using System.Globalization;

namespace Chalk.Sessions;

/// <summary>The words a caller is told when a connection is refused, the same through every endpoint.</summary>
internal static class SessionMessages
{
    /// <summary>One message for a key that is unknown, expired or revoked, or typed with another's user name.</summary>
    public const string KeyNotAccepted = "The user name or connection key was not accepted.";

    public const string TooManyFailures =
        "Too many sign-ins with a wrong user name or connection key came from this address. Wait, then try again.";

    public const string NoRequestContext =
        "The server gives this caller no request context, so nothing can be run for it.";

    /// <summary>One message for every Windows sign-in that is not accepted: which it was is for the log.</summary>
    public const string WindowsNotAccepted = "Your Windows sign-in was not accepted by this server.";

    /// <summary>The refusal a connection gets while its owner has no live sign-in from where it connects.</summary>
    public static string SignInFirst(ChalkSessionOptions options) =>
        string.Create(CultureInfo.InvariantCulture, $"Sign in at {options.SignInUrl}, then refresh.");

    public static string CheckFailed(Guid correlation) =>
        string.Create(CultureInfo.InvariantCulture, $"The server could not check the connection; its detail is in the server's log under correlation id {correlation}.");
}
