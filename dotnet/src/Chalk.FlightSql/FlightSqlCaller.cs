using System.Net;
using System.Security.Claims;

namespace Chalk.FlightSql;

/// <summary>
/// Who is calling the Flight SQL endpoint, as the host's delegate is handed it to say which request
/// context the caller's statements run with (<see cref="ChalkFlightSqlOptions.ContextFor"/>).
/// </summary>
public sealed class FlightSqlCaller
{
    /// <summary>The principal the host's authentication scheme made for the call.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>The caller's stable identifier, from <see cref="ChalkFlightSqlOptions.SubjectOf"/>.</summary>
    public required string Subject { get; init; }

    /// <summary>The address the call came from, as ASP.NET Core sees it after the forwarded-headers middleware.</summary>
    public IPAddress? Address { get; init; }
}
