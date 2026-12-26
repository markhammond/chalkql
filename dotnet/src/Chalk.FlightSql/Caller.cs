using System.Net;
using System.Security.Claims;
using Chalk.Client;

namespace Chalk.FlightSql;

/// <summary>One call's caller, as the gate admitted it.</summary>
internal sealed class Caller
{
    /// <summary>The claim a scheme sets to say which connection a call belongs to; absent, the subject is the connection.</summary>
    public const string ConnectionClaim = "chalkql:connection";

    public required ClaimsPrincipal User { get; init; }

    /// <summary>The caller's stable identifier, from <see cref="ChalkFlightSqlOptions.SubjectOf"/>.</summary>
    public required string Subject { get; init; }

    /// <summary>
    /// What limits are counted per, and what tickets and handles are bound to: the connection the session
    /// scheme's handshake made, or the subject when another scheme authenticated the call.
    /// </summary>
    public required string Connection { get; init; }

    /// <summary>The address the call came from, as ASP.NET Core sees it after the forwarded-headers middleware.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>The request context statements run with, from the host's delegate; null when there is none.</summary>
    public RequestContext? Context { get; init; }

    /// <summary>Whether the caller asked for every column in ChalkQL's own Arrow type.</summary>
    public bool Native { get; init; }
}
