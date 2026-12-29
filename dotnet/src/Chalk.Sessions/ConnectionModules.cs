using System.Net;

namespace Chalk.Sessions;

/// <summary>What a client presented to say who it is: one of the kinds below.</summary>
public abstract class ConnectionCredential
{
    private protected ConnectionCredential()
    {
    }
}

/// <summary>A user name and a secret typed with it.</summary>
public sealed class PasswordCredential : ConnectionCredential
{
    public PasswordCredential(string userName, string secret)
    {
        ArgumentNullException.ThrowIfNull(userName);
        ArgumentNullException.ThrowIfNull(secret);
        UserName = userName;
        Secret = secret;
    }

    public string UserName { get; }

    /// <summary>The secret as it was typed. Never log it, and never keep it.</summary>
    public string Secret { get; }

    /// <summary>Never the secret.</summary>
    public override string ToString() => $"password of '{UserName}'";
}

/// <summary>
/// The operating system's sign-in: the token a client's login carries, which says who it is to a module that
/// can read it. The endpoint reads nothing in it.
/// </summary>
public sealed class NegotiateCredential : ConnectionCredential
{
    internal NegotiateCredential(ReadOnlyMemory<byte> token) => Token = token;

    /// <summary>The client's token.</summary>
    public ReadOnlyMemory<byte> Token { get; }

    /// <summary>The module's token, for the client to know the server by: sent with the answer to the login.</summary>
    internal ReadOnlyMemory<byte> Last { get; private set; }

    /// <summary>Gives the client the module's token, when there is one, once the login is accepted.</summary>
    public void Finish(ReadOnlyMemory<byte> last) => Last = last;

    public override string ToString() => "an operating system sign-in";
}

/// <summary>A connection as a client opened it, for the modules to decide.</summary>
public sealed class ConnectionAttempt
{
    public required ConnectionCredential Credential { get; init; }

    /// <summary>The address the connection came from.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>The environment of the engine the connection is for; empty when the application names none.</summary>
    public string Environment { get; init; } = string.Empty;

    /// <summary>The name of the server the client says it was given. Something it says, not something it proves.</summary>
    public string? ServerName { get; init; }

    /// <summary>The server name the client's TLS handshake carried; null when it carried none, as when it dialled an address.</summary>
    public string? TlsServerName { get; init; }

    /// <summary>The database the client asked for, where its protocol has one; empty when it asked for none.</summary>
    public string Database { get; init; } = string.Empty;

    /// <summary>The name the client's program gives itself.</summary>
    public string? Application { get; init; }

    /// <summary>The application's services, for a module that needs one.</summary>
    public required IServiceProvider Services { get; init; }
}

/// <summary>Who a module says a connection is.</summary>
public sealed class ConnectionIdentity
{
    /// <summary>
    /// The person's stable identifier: what every requirement, limit and policy knows them by. A host that
    /// has both sign-ins and another way to identify people gives one person one subject in both.
    /// </summary>
    public required string Subject { get; init; }

    /// <summary>The name they are shown and logged by.</summary>
    public required string UserName { get; init; }

    /// <summary>What else the module knows of them, each to be a claim of its name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Attributes { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>What identified them, for the log: a key's identifier. Never a secret.</summary>
    public string? By { get; init; }

    /// <summary>
    /// Asked before each later request on the connection: null while what identified them is still good, or
    /// why it no longer is, in words for the person. Null when it is good for as long as the connection lasts.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? StillGood { get; init; }

    /// <summary>Called once, when every requirement is met and the connection is let in.</summary>
    public Func<CancellationToken, ValueTask>? LetIn { get; init; }
}

/// <summary>What an identity module made of a credential.</summary>
public sealed class IdentityDecision
{
    private IdentityDecision(ConnectionIdentity? identity, string? message, string? reason)
    {
        Identity = identity;
        Message = message;
        Reason = reason;
    }

    /// <summary>The credential is not of a kind this module reads: the next module is asked.</summary>
    public static IdentityDecision NotMine { get; } = new(null, null, null);

    public ConnectionIdentity? Identity { get; }

    /// <summary>What the caller is told when the module refuses.</summary>
    public string? Message { get; }

    /// <summary>What the log is told when the module refuses.</summary>
    public string? Reason { get; }

    public static IdentityDecision Is(ConnectionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity.Subject);
        return new IdentityDecision(identity, null, null);
    }

    /// <summary>
    /// The credential is this module's and is no good. No other module is asked, and the refusal counts
    /// against the address. <paramref name="message"/> is for the caller, and should not say which part of
    /// the credential was wrong; <paramref name="reason"/> is for the log, and must hold no secret.
    /// </summary>
    public static IdentityDecision Refuse(string message, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new IdentityDecision(null, message, reason);
    }
}

/// <summary>
/// A way of knowing who a connection is: connection keys, Windows sign-in, or a host's own. An endpoint asks
/// its modules in order, and the first that reads the credential decides.
/// </summary>
/// <remarks>One instance serves every connection at once. A module that throws refuses the connection: it is never let through.</remarks>
public interface IIdentityModule
{
    /// <summary>The module's name, as the log and the caller's principal have it.</summary>
    string Name { get; }

    ValueTask<IdentityDecision> IdentifyAsync(ConnectionAttempt attempt, CancellationToken ct);
}

/// <summary>What a requirement is asked about: a person already identified, and where they are.</summary>
public sealed class RequirementRequest
{
    public required ConnectionIdentity Identity { get; init; }

    public IPAddress? Address { get; init; }

    public string Environment { get; init; } = string.Empty;

    /// <summary>True for each request after the login. A requirement that asks a person something asks only at the login.</summary>
    public required bool Again { get; init; }

    public required IServiceProvider Services { get; init; }
}

/// <summary>Whether a requirement is met.</summary>
public sealed class RequirementDecision
{
    private RequirementDecision(
        string? refusal, string? reason, IReadOnlyDictionary<string, IReadOnlyList<string>>? attributes)
    {
        Refusal = refusal;
        Reason = reason;
        Attributes = attributes;
    }

    /// <summary>What the caller is told when the requirement is not met; null when it is.</summary>
    public string? Refusal { get; }

    /// <summary>What the log is told when the requirement is not met.</summary>
    public string? Reason { get; }

    /// <summary>What the requirement learnt of the person, each to be a claim of its name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Attributes { get; }

    public static RequirementDecision Met(IReadOnlyDictionary<string, IReadOnlyList<string>>? attributes = null) =>
        new(null, null, attributes);

    /// <summary>
    /// Not met: <paramref name="refusal"/> tells the person what to do, and <paramref name="reason"/> is for the
    /// log. It does not count against the address, since the credential was right.
    /// </summary>
    public static RequirementDecision NotMet(string refusal, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refusal);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new RequirementDecision(refusal, reason, null);
    }
}

/// <summary>
/// Something that must be so of a person already identified before they are let in, and again before each of
/// their requests: a live sign-in with a second factor, an approval on a phone, an account that is not
/// locked. Every requirement an endpoint names must be met.
/// </summary>
/// <remarks>One instance serves every connection at once. A requirement that throws is not met.</remarks>
public interface IConnectionRequirement
{
    string Name { get; }

    ValueTask<RequirementDecision> CheckAsync(RequirementRequest request, CancellationToken ct);
}
