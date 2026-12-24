using System.Collections.Concurrent;
using System.Net;
using Chalk.Client;
using Chalk.Sessions;

namespace Chalk.Tds.Tests;

/// <summary>A login as a test's own module sees it.</summary>
public sealed class TdsLoginAttempt
{
    public required string UserName { get; init; }

    public required string Password { get; init; }

    public required string ServerName { get; init; }

    public string? TlsServerName { get; init; }

    public required string Database { get; init; }

    public required string Application { get; init; }

    public IPAddress? Address { get; init; }
}

/// <summary>What a test decides about a login.</summary>
public sealed record TdsLoginResult(string? Subject, RequestContext? Context, string? Refusal, Func<CancellationToken, ValueTask<string?>>? StillWelcome)
{
    public static TdsLoginResult Accept(string subject, RequestContext? context = null, Func<CancellationToken, ValueTask<string?>>? stillWelcome = null) =>
        new(subject, context, null, stillWelcome);

    public static TdsLoginResult Refuse(string message) => new(null, null, message, null);
}

/// <summary>
/// A host's own way of identifying a caller, in place of the ones ChalkQL has: a test decides each login with
/// a function. It stands alone, so a test about something else needs no sessions.
/// </summary>
internal sealed class HostLogin(Func<TdsLoginAttempt, TdsLoginResult> decide, ConcurrentQueue<TdsLoginAttempt> seen) : IIdentityModule
{
    private readonly ConcurrentDictionary<string, RequestContext?> _contexts = new();

    public string Name => "test";

    public ConnectionAuthentication Alone => new() { Identify = [this], Require = [], IdentityAlone = true };

    public ValueTask<RequestContext?> ContextFor(TdsCaller caller, CancellationToken ct) =>
        ValueTask.FromResult(_contexts.GetValueOrDefault(caller.Subject));

    public ValueTask<IdentityDecision> IdentifyAsync(ConnectionAttempt attempt, CancellationToken ct)
    {
        if (attempt.Credential is not PasswordCredential typed)
        {
            return ValueTask.FromResult(IdentityDecision.NotMine);
        }

        var login = new TdsLoginAttempt
        {
            UserName = typed.UserName,
            Password = typed.Secret,
            ServerName = attempt.ServerName!,
            TlsServerName = attempt.TlsServerName,
            Database = attempt.Database,
            Application = attempt.Application!,
            Address = attempt.Address,
        };
        seen.Enqueue(login);
        var result = decide(login);
        if (result.Refusal is { } refusal)
        {
            return ValueTask.FromResult(IdentityDecision.Refuse(refusal, "the test refuses it"));
        }

        _contexts[result.Subject!] = result.Context;
        return ValueTask.FromResult(IdentityDecision.Is(new ConnectionIdentity
        {
            Subject = result.Subject!,
            UserName = typed.UserName,
            StillGood = result.StillWelcome,
        }));
    }
}
