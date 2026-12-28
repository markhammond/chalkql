using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql.Sessions;

/// <summary>
/// What the host's sign-in page hands ChalkQL once a person has signed in with OpenID Connect: who they are,
/// what the host wants back at connection time, and the proof the identity provider asserted.
/// </summary>
public sealed class SignInGrant
{
    /// <summary>The person's stable identifier: the provider's <c>sub</c>.</summary>
    public required string Subject { get; init; }

    /// <summary>The user name the person types into Excel with their connection key.</summary>
    public required string UserName { get; init; }

    /// <summary>What the host wants back at connection time, such as a tenant or roles: each becomes a claim of its name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Attributes { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>The provider's <c>amr</c>: how the person authenticated.</summary>
    public IReadOnlyList<string> Amr { get; init; } = [];

    /// <summary>The provider's <c>acr</c>: the authentication context class it satisfied, if it says.</summary>
    public string? Acr { get; init; }

    /// <summary>The provider's <c>auth_time</c>: when the person last proved themself, if it says.</summary>
    public DateTimeOffset? AuthTime { get; init; }
}

/// <summary>The outcome of a sign-in: a live session, or why there is none, written for the person.</summary>
public sealed class ChalkSignIn
{
    public required bool Accepted { get; init; }

    /// <summary>The session made; null when the sign-in was refused.</summary>
    public SignInRecord? Session { get; init; }

    /// <summary>Why the sign-in made no session; null when it made one.</summary>
    public string? Refusal { get; init; }
}

/// <summary>A connection key just created: its text, shown to its owner once and never kept, and its record.</summary>
public sealed class CreatedConnectionKey
{
    /// <summary>The key, <c>cqk_</c> and 43 base64url characters. Show it once; the server keeps only its hash.</summary>
    public required string Key { get; init; }

    public required ConnectionKeyRecord Record { get; init; }

    /// <summary>Names the key by its identifier, so that logging the object never writes the key.</summary>
    public override string ToString() => "connection key " + Record.Id;
}

/// <summary>
/// Live sign-ins and connection keys (design 92 §5): what a host's sign-in page calls, and what the
/// endpoint's handshake and every later call are checked against.
/// </summary>
/// <remarks>
/// <para>
/// A connection key is 256 random bits, written <c>cqk_</c> and 43 base64url characters so that a leaked
/// one is recognisable to a secret scanner. The store keeps its SHA-256, compared in constant time, never
/// the key. A person holds a few, one per machine, each good for <see cref="ChalkSessionOptions.KeyLifetime"/>.
/// </para>
/// <para>
/// A sign-in makes a session only when the provider's proof shows a second factor, and the session lasts
/// <see cref="ChalkSessionOptions.SessionLifetime"/> from then, never extended by use. Sessions are per
/// person and address: signing in again from the same address replaces the session there, and a person at
/// two machines has two.
/// </para>
/// </remarks>
public sealed class ChalkSessions
{
    private const string KeyPrefix = "cqk_";

    private readonly IConnectionKeyStore _keys;
    private readonly ISignInStore _signIns;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;

    internal ChalkSessions(ChalkSessionOptions options, IConnectionKeyStore keys, ISignInStore signIns, TimeProvider clock, ILogger log)
    {
        Options = options;
        _keys = keys;
        _signIns = signIns;
        _clock = clock;
        _log = log;
        Addresses = new AddressRule(options);
    }

    public ChalkSessionOptions Options { get; }

    internal AddressRule Addresses { get; }

    /// <summary>
    /// Makes a live session for <paramref name="grant"/>'s person at <paramref name="address"/>, when the
    /// grant's proof shows a second factor; otherwise makes none, and says why.
    /// </summary>
    /// <param name="address">
    /// Where the sign-in came from: <c>HttpContext.Connection.RemoteIpAddress</c>, after the forwarded-headers
    /// middleware. Connections must then come from it, by <see cref="ChalkSessionOptions"/>' address rule.
    /// </param>
    public async Task<ChalkSignIn> SignInAsync(SignInGrant grant, IPAddress? address, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.Subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.UserName);
        var now = _clock.GetUtcNow();
        if (Refuse(grant, address, now) is { } refusal)
        {
            SessionLog.SignInRefused(_log, grant.Subject, address, refusal);
            return new ChalkSignIn { Accepted = false, Refusal = refusal };
        }

        var from = AddressRule.Normal(address!).ToString();
        foreach (var existing in await _signIns.ListAsync(grant.Subject, ct).ConfigureAwait(false))
        {
            if (existing.Ended is null && existing.Expires > now && existing.Address == from)
            {
                await _signIns.UpdateAsync(existing with { Ended = now }, ct).ConfigureAwait(false);
            }
        }

        var session = new SignInRecord
        {
            Id = NewId(),
            Subject = grant.Subject,
            UserName = grant.UserName,
            Address = from,
            Attributes = grant.Attributes,
            SignedIn = now,
            Expires = now + Options.SessionLifetime,
        };
        await _signIns.AddAsync(session, ct).ConfigureAwait(false);
        SessionLog.SignedIn(_log, grant.Subject, session.Id, address, session.Expires);
        return new ChalkSignIn { Accepted = true, Session = session };
    }

    /// <summary>Ends <paramref name="subject"/>'s live sessions from <paramref name="address"/>; how many it ended.</summary>
    public async Task<int> SignOutAsync(string subject, IPAddress address, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(address);
        var from = AddressRule.Normal(address).ToString();
        var now = _clock.GetUtcNow();
        var ended = 0;
        foreach (var session in await _signIns.ListAsync(subject, ct).ConfigureAwait(false))
        {
            if (session.Ended is null && session.Expires > now && session.Address == from)
            {
                await _signIns.UpdateAsync(session with { Ended = now }, ct).ConfigureAwait(false);
                SessionLog.SignedOut(_log, subject, session.Id, "signed out");
                ended++;
            }
        }

        return ended;
    }

    /// <summary>Ends one of <paramref name="subject"/>'s sessions, wherever it was made; false when it holds no such live one.</summary>
    public async Task<bool> EndSignInAsync(string subject, string signInId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(signInId);
        var session = await _signIns.FindAsync(signInId, ct).ConfigureAwait(false);
        if (session is null || session.Subject != subject || session.Ended is not null)
        {
            return false;
        }

        await _signIns.UpdateAsync(session with { Ended = _clock.GetUtcNow() }, ct).ConfigureAwait(false);
        SessionLog.SignedOut(_log, subject, session.Id, "revoked");
        return true;
    }

    /// <summary>Every session of <paramref name="subject"/>, ended and expired ones included.</summary>
    public async Task<IReadOnlyList<SignInRecord>> ListSignInsAsync(string subject, CancellationToken ct = default) =>
        await _signIns.ListAsync(subject, ct).ConfigureAwait(false);

    /// <summary>
    /// A new connection key for <paramref name="subject"/>, to be typed with <paramref name="userName"/>. The
    /// key's text is in the result and nowhere else: show it once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The person holds as many live keys as they may.</exception>
    public async Task<CreatedConnectionKey> CreateKeyAsync(string subject, string userName, string label, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentNullException.ThrowIfNull(label);
        if (label.Length > 200)
        {
            throw new ArgumentException("A connection key's label is at most 200 characters.", nameof(label));
        }

        var now = _clock.GetUtcNow();
        var live = (await _keys.ListAsync(subject, ct).ConfigureAwait(false)).Count(k => k.Revoked is null && k.Expires > now);
        if (live >= Options.MaxKeysPerSubject)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"This person holds {live} connection keys, the most MaxKeysPerSubject allows. Revoke one before creating another."));
        }

        var key = KeyPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var record = new ConnectionKeyRecord
        {
            Id = NewId(),
            Subject = subject,
            UserName = userName,
            Label = label,
            Hash = Hash(key),
            Created = now,
            Expires = now + Options.KeyLifetime,
        };
        await _keys.AddAsync(record, ct).ConfigureAwait(false);
        SessionLog.KeyCreated(_log, subject, record.Id, record.Expires);
        return new CreatedConnectionKey { Key = key, Record = record };
    }

    /// <summary>Every key <paramref name="subject"/> created, revoked and expired ones included. Never the keys themselves.</summary>
    public async Task<IReadOnlyList<ConnectionKeyRecord>> ListKeysAsync(string subject, CancellationToken ct = default) =>
        await _keys.ListAsync(subject, ct).ConfigureAwait(false);

    /// <summary>Revokes one of <paramref name="subject"/>'s keys; false when they hold no such unrevoked key.</summary>
    public async Task<bool> RevokeKeyAsync(string subject, string keyId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        var key = await _keys.FindAsync(keyId, ct).ConfigureAwait(false);
        if (key is null || key.Subject != subject || key.Revoked is not null)
        {
            return false;
        }

        await _keys.UpdateAsync(key with { Revoked = _clock.GetUtcNow() }, ct).ConfigureAwait(false);
        SessionLog.KeyRevoked(_log, subject, keyId);
        return true;
    }

    // ------------------------------------------------------------------ the checks

    /// <summary>
    /// The key a handshake presented, when it is known, live, and typed with its owner's user name. The
    /// reason it was not is for the log; the caller is told the same thing whichever it was.
    /// </summary>
    internal async Task<(ConnectionKeyRecord? Key, string? Reason)> CheckKeyAsync(string userName, string key, CancellationToken ct)
    {
        if (!LooksLikeAKey(key))
        {
            return (null, "not a connection key");
        }

        var hash = Hash(key);
        var record = await _keys.FindByHashAsync(hash, ct).ConfigureAwait(false);
        if (record is null || !CryptographicOperations.FixedTimeEquals(record.Hash.Span, hash))
        {
            return (null, "unknown key");
        }

        var now = _clock.GetUtcNow();
        if (record.Revoked is not null)
        {
            return (record, "revoked key");
        }

        if (record.Expires <= now)
        {
            return (record, "expired key");
        }

        if (!string.Equals(record.UserName, userName, StringComparison.Ordinal))
        {
            return (record, "user name is not the key owner's");
        }

        return (record, null);
    }

    /// <summary>
    /// The key a call presented as a bearer, revoked when this server issued it and it was not revoked
    /// already; null when the server never issued it. A key sent that way is no longer a secret: the driver
    /// that sends a token repeats a refused one in its own error text.
    /// </summary>
    internal async Task<ConnectionKeyRecord?> RevokeExposedAsync(string key, IPAddress? address, CancellationToken ct)
    {
        if (!LooksLikeAKey(key))
        {
            return null;
        }

        var hash = Hash(key);
        var record = await _keys.FindByHashAsync(hash, ct).ConfigureAwait(false);
        if (record is null || !CryptographicOperations.FixedTimeEquals(record.Hash.Span, hash))
        {
            return null;
        }

        if (record.Revoked is not null)
        {
            return record;
        }

        var revoked = record with { Revoked = _clock.GetUtcNow() };
        await _keys.UpdateAsync(revoked, ct).ConfigureAwait(false);
        SessionLog.KeyRevokedAsExposed(_log, record.Subject, record.Id, address);
        return revoked;
    }

    /// <summary>A live sign-in of <paramref name="subject"/> that <paramref name="address"/> matches by the address rule; null when none.</summary>
    internal async Task<SignInRecord?> LiveSignInAsync(string subject, IPAddress? address, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        return (await _signIns.ListAsync(subject, ct).ConfigureAwait(false))
            .Where(s => s.Ended is null && s.Expires > now && Addresses.Matches(s.Address, address))
            .OrderByDescending(s => s.SignedIn)
            .FirstOrDefault();
    }

    internal async Task<ConnectionKeyRecord> TouchAsync(ConnectionKeyRecord key, CancellationToken ct)
    {
        var touched = key with { LastUsed = _clock.GetUtcNow() };
        await _keys.UpdateAsync(touched, ct).ConfigureAwait(false);
        return touched;
    }

    /// <summary>The sign-in and the key a bearer names, each as the store holds it now.</summary>
    internal async Task<(SignInRecord? SignIn, ConnectionKeyRecord? Key)> CurrentAsync(Bearer bearer, CancellationToken ct) =>
        (await _signIns.FindAsync(bearer.SignIn, ct).ConfigureAwait(false), await _keys.FindAsync(bearer.Key, ct).ConfigureAwait(false));

    /// <summary>Whether a sign-in is live now: not ended, not expired.</summary>
    internal bool Live(SignInRecord? signIn) => signIn is { Ended: null } && signIn.Expires > _clock.GetUtcNow();

    /// <summary>Whether a key is good now: not revoked, not expired.</summary>
    internal bool Good(ConnectionKeyRecord? key) => key is { Revoked: null } && key.Expires > _clock.GetUtcNow();

    internal DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>The principal a connection's calls run as: the person, their connection, and the attributes the host asked for.</summary>
    internal static ClaimsPrincipal PrincipalFor(SignInRecord signIn, string keyId, string connection)
    {
        var claims = new List<Claim>
        {
            new("sub", signIn.Subject),
            new("name", signIn.UserName),
            new(Caller.ConnectionClaim, connection),
            new(KeyClaim, keyId),
            new(SignInClaim, signIn.Id),
        };
        foreach (var (name, values) in signIn.Attributes)
        {
            claims.AddRange(values.Select(v => new Claim(name, v)));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, ChalkSessionDefaults.AuthenticationScheme, "name", "role"));
    }

    internal const string KeyClaim = "chalkql:key";
    internal const string SignInClaim = "chalkql:sign_in";

    private string? Refuse(SignInGrant grant, IPAddress? address, DateTimeOffset now)
    {
        if (address is null)
        {
            return "The sign-in came from no address the server can see, so no connection could be matched to it.";
        }

        var amr = grant.Amr.Any(a => Options.RequiredAmr.Contains(a, StringComparer.Ordinal));
        var acr = grant.Acr is { } cls && Options.RequiredAcr.Contains(cls, StringComparer.Ordinal);
        if (!amr && !acr)
        {
            return "The sign-in did not show a second factor: the identity provider named none of the required "
                + "authentication methods or classes. Sign in again and complete the second step.";
        }

        if (Options.MaxSignInAge is { } maxAge)
        {
            if (grant.AuthTime is not { } authTime)
            {
                return "The identity provider did not say when the person last proved themself, and this server "
                    + "requires a recent sign-in. Sign in again.";
            }

            if (now - authTime > maxAge)
            {
                return "The identity provider's sign-in is older than this server accepts. Sign in again.";
            }
        }

        return null;
    }

    private static bool LooksLikeAKey(string key) =>
        key.Length == KeyPrefix.Length + 43
        && key.StartsWith(KeyPrefix, StringComparison.Ordinal)
        && key.AsSpan(KeyPrefix.Length).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") < 0;

    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private static string NewId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
}

/// <summary>The session scheme's name.</summary>
public static class ChalkSessionDefaults
{
    /// <summary>The ASP.NET Core authentication scheme that checks a connection's bearer on every call.</summary>
    public const string AuthenticationScheme = "ChalkSession";
}
