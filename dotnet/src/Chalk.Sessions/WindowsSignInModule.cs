using System.Diagnostics.CodeAnalysis;
using System.Net.Security;

namespace Chalk.Sessions;

/// <summary>An account a Windows domain, or any Kerberos realm, vouched for.</summary>
public sealed class WindowsAccount
{
    /// <summary>
    /// The account as this platform names it: <c>CORP\alice</c> when the application runs on Windows, and
    /// <c>alice@CORP.EXAMPLE</c> on Linux and macOS.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>The account's own part of the name: <c>alice</c>.</summary>
    public required string User { get; init; }

    /// <summary>The domain's part: its short name on Windows, and its realm, in capitals, elsewhere. Empty when the name has none.</summary>
    public required string Domain { get; init; }

    internal static WindowsAccount Parse(string name)
    {
        var slash = name.IndexOf('\\', StringComparison.Ordinal);
        if (slash >= 0)
        {
            return new WindowsAccount { Name = name, Domain = name[..slash], User = name[(slash + 1)..] };
        }

        var at = name.LastIndexOf('@');
        return at >= 0
            ? new WindowsAccount { Name = name, User = name[..at], Domain = name[(at + 1)..] }
            : new WindowsAccount { Name = name, User = name, Domain = string.Empty };
    }
}

/// <summary>
/// Identifies a connection by its Windows sign-in: the client proves the account the person is signed in to
/// their desktop with, by Kerberos, and types nothing. Works wherever .NET does.
/// </summary>
/// <remarks>
/// <para>
/// Experimental under <c>CHALK004</c>: it has been tried on macOS against a test Kerberos realm, and not yet
/// from a client on Windows or in a real domain. A host acknowledges that in its project with
/// <c>&lt;NoWarn&gt;$(NoWarn);CHALK004&lt;/NoWarn&gt;</c>, or where it lists the module with
/// <c>#pragma warning disable CHALK004</c>. Until it is declared stable, its behaviour and its API may change.
/// </para>
/// <para>
/// On Windows the application runs as an account the domain knows. On Linux and macOS it needs a keytab: a
/// file of the service account's own keys, named by the environment variable <c>KRB5_KTNAME</c> when the
/// process starts, and the system's Kerberos library. Either way the service has a name in the domain
/// (<c>MSSQLSvc/host:port</c> for SQL Server's protocol), which is what a client asks for a ticket to.
/// </para>
/// <para>
/// Kerberos only. NTLM is refused, since it can be relayed. Whether the client also asks the server to prove
/// itself is the client's to decide: some of Microsoft's do and some do not. A Windows sign-in is one factor as
/// far as this module can tell: require another with it.
/// </para>
/// </remarks>
[Experimental("CHALK004")]
public sealed class WindowsSignInModule : IIdentityModule
{
    public string Name => "windows sign-in";

    /// <summary>
    /// The subject an account is, or null for an account this server does not take. Required, since one
    /// account is named differently on Windows and elsewhere, a domain may trust others whose accounts carry
    /// the same user name, and the subject must be the one the person's sign-ins have. Compare
    /// <see cref="WindowsAccount.Domain"/> here: an account of any domain the realm trusts can reach it.
    /// </summary>
    public required Func<WindowsAccount, string?> SubjectFor { get; init; }

    public ValueTask<IdentityDecision> IdentifyAsync(ConnectionAttempt attempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        return ValueTask.FromResult(attempt.Credential is NegotiateCredential client ? Identify(client) : IdentityDecision.NotMine);
    }

    private IdentityDecision Identify(NegotiateCredential client)
    {
        using var exchange = new NegotiateAuthentication(new NegotiateAuthenticationServerOptions
        {
            Package = "Negotiate",
            RequiredProtectionLevel = ProtectionLevel.Sign,
        });

        // One token is read, and never a second. A ticket this server can read comes whole in the first, and
        // an exchange that wants another is one that has already gone wrong: it is refused and let go here,
        // not carried on with a client nobody knows yet.
        var last = exchange.GetOutgoingBlob(client.Token.Span, out var status);

        // The status is what says the exchange succeeded. IsAuthenticated also reads true once one has
        // failed, so it is not asked.
        return status switch
        {
            NegotiateAuthenticationStatusCode.Completed => Identify(exchange, client, last),
            NegotiateAuthenticationStatusCode.ContinueNeeded => Refuse("the client's first token held no ticket this server could read"),
            _ => Refuse($"the exchange ended with {status}"),
        };
    }

    private IdentityDecision Identify(NegotiateAuthentication exchange, NegotiateCredential client, byte[]? last)
    {
        if (exchange.Package != "Kerberos")
        {
            return Refuse($"the client signed in by {exchange.Package}, and only Kerberos is taken");
        }

        // Asked before the identity is read, and not after: an exchange can end as completed with no identity
        // in it. Only a ticket this server could read gives the two sides a key to
        // sign with, so one that can sign has an identity and one that cannot has none.
        if (!exchange.IsSigned)
        {
            return Refuse("the exchange ended without a ticket this server could read");
        }

        var name = exchange.RemoteIdentity.Name;
        if (string.IsNullOrEmpty(name))
        {
            return Refuse("the exchange named no account");
        }

        var account = WindowsAccount.Parse(name);
        if (SubjectFor(account) is not { Length: > 0 } subject)
        {
            return Refuse($"the host takes no account called {account.Name}");
        }

        client.Finish(last ?? []);
        return IdentityDecision.Is(new ConnectionIdentity { Subject = subject, UserName = account.Name, By = account.Name });
    }

    private static IdentityDecision Refuse(string reason) => IdentityDecision.Refuse(SessionMessages.WindowsNotAccepted, reason);
}
