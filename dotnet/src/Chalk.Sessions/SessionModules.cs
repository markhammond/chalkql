using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sessions;

/// <summary>
/// Identifies a connection by the connection key typed as its password, with its owner's user name: a key the
/// person made on the host's page (<see cref="ChalkSessions.CreateKeyAsync"/>). Needs
/// <see cref="ChalkSessionExtensions.AddChalkSessions"/>.
/// </summary>
public sealed class ConnectionKeyModule : IIdentityModule
{
    public string Name => "connection key";

    public async ValueTask<IdentityDecision> IdentifyAsync(ConnectionAttempt attempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (attempt.Credential is not PasswordCredential typed)
        {
            return IdentityDecision.NotMine;
        }

        var sessions = attempt.Services.RequireSessions(attempt.Environment);
        var (record, reason) = await sessions.CheckKeyAsync(typed.UserName, typed.Secret, ct).ConfigureAwait(false);
        if (record is null || reason is not null)
        {
            return IdentityDecision.Refuse(SessionMessages.KeyNotAccepted, $"{reason ?? "unknown key"}{(record is null ? string.Empty : $" (key {record.Id} of subject {record.Subject})")}");
        }

        return IdentityDecision.Is(new ConnectionIdentity
        {
            Subject = record.Subject,
            UserName = record.UserName,
            By = record.Id,
            StillGood = async again => sessions.Good(await sessions.FindKeyAsync(record.Id, again).ConfigureAwait(false)) ? null : SessionMessages.KeyNotAccepted,
            LetIn = async done => await sessions.TouchAsync(record, done).ConfigureAwait(false),
        });
    }
}

/// <summary>
/// Requires a live sign-in of the person, with the second factor the host's session options demand, made at
/// the host's page from the same address: "Sign in at {url}, then refresh." The page may use any identity
/// provider that says a second factor was used, PingFederate and PingOne among them.
/// </summary>
/// <remarks>
/// It is asked before every request. When a sign-in ends the next request is refused, and once the person
/// has signed in again the same connection goes on: a client that pools its connections has nothing to reset.
/// </remarks>
public sealed class LiveSignInRequirement : IConnectionRequirement
{
    public string Name => "live sign-in";

    public async ValueTask<RequirementDecision> CheckAsync(RequirementRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sessions = request.Services.RequireSessions(request.Environment);
        var signIn = await sessions.LiveSignInAsync(request.Identity.Subject, request.Address, ct).ConfigureAwait(false);
        return signIn is null
            ? RequirementDecision.NotMet(SessionMessages.SignInFirst(sessions.Options), "no live sign-in from this address")
            : RequirementDecision.Met(signIn.Attributes);
    }
}
