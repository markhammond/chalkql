namespace Chalk.Sessions;

/// <summary>
/// A connection key as the server keeps it: never the key itself, only its SHA-256 and what it belongs to.
/// </summary>
public sealed record ConnectionKeyRecord
{
    /// <summary>The key's identifier: what logs, lists and revocation name it by.</summary>
    public required string Id { get; init; }

    /// <summary>The stable identifier of the person who created it.</summary>
    public required string Subject { get; init; }

    /// <summary>The user name that must accompany it, as the person's sign-in gave it.</summary>
    public required string UserName { get; init; }

    /// <summary>The person's own name for it, such as the machine it is for.</summary>
    public required string Label { get; init; }

    /// <summary>The SHA-256 of the key's text.</summary>
    public required ReadOnlyMemory<byte> Hash { get; init; }

    public required DateTimeOffset Created { get; init; }

    public required DateTimeOffset Expires { get; init; }

    /// <summary>When a login last used it; null before the first.</summary>
    public DateTimeOffset? LastUsed { get; init; }

    /// <summary>When it was revoked; null while it is not.</summary>
    public DateTimeOffset? Revoked { get; init; }

    /// <summary>
    /// The environment it was made in (<see cref="ChalkSessionOptions.Environment"/>); empty for an
    /// application that names none. A store keeps it and gives it back: a key is good only where it was made.
    /// </summary>
    public string Environment { get; init; } = string.Empty;
}

/// <summary>A live sign-in: a person passed the required proof, from an address, and until when it holds.</summary>
public sealed record SignInRecord
{
    public required string Id { get; init; }

    public required string Subject { get; init; }

    public required string UserName { get; init; }

    /// <summary>The address the sign-in came from, as text.</summary>
    public required string Address { get; init; }

    /// <summary>What the host wanted back at connection time: a tenant, roles. Each becomes a claim of its name.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Attributes { get; init; }

    public required DateTimeOffset SignedIn { get; init; }

    /// <summary>The absolute end: never extended by use.</summary>
    public required DateTimeOffset Expires { get; init; }

    /// <summary>When it was ended by sign-out or revocation; null while it was not.</summary>
    public DateTimeOffset? Ended { get; init; }

    /// <summary>The environment it was made in; empty for an application that names none. A store keeps it and gives it back.</summary>
    public string Environment { get; init; } = string.Empty;
}

/// <summary>
/// Where connection keys are kept. A host keeps them in its own database; <see cref="InMemoryConnectionKeyStore"/>
/// keeps them for a process's life.
/// </summary>
/// <remarks>
/// When a store throws, the connection is refused: it is never let through.
/// </remarks>
public interface IConnectionKeyStore
{
    /// <summary>Keeps a new key.</summary>
    ValueTask AddAsync(ConnectionKeyRecord key, CancellationToken ct);

    /// <summary>The key whose hash is <paramref name="hash"/>, or null.</summary>
    ValueTask<ConnectionKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> hash, CancellationToken ct);

    /// <summary>The key with the identifier <paramref name="id"/>, or null.</summary>
    ValueTask<ConnectionKeyRecord?> FindAsync(string id, CancellationToken ct);

    /// <summary>Every key <paramref name="subject"/> created, revoked and expired ones included.</summary>
    ValueTask<IReadOnlyList<ConnectionKeyRecord>> ListAsync(string subject, CancellationToken ct);

    /// <summary>Replaces the key of the same identifier: its last use, or its revocation.</summary>
    ValueTask UpdateAsync(ConnectionKeyRecord key, CancellationToken ct);
}

/// <summary>
/// Where live sign-ins are kept. <see cref="InMemorySignInStore"/> keeps them for a process's life; several
/// instances behind one name need one store they share.
/// </summary>
/// <remarks>
/// When a store throws, the connection is refused: it is never let through.
/// </remarks>
public interface ISignInStore
{
    ValueTask AddAsync(SignInRecord signIn, CancellationToken ct);

    /// <summary>The sign-in with the identifier <paramref name="id"/>, or null.</summary>
    ValueTask<SignInRecord?> FindAsync(string id, CancellationToken ct);

    /// <summary>Every sign-in of <paramref name="subject"/>, ended and expired ones included.</summary>
    ValueTask<IReadOnlyList<SignInRecord>> ListAsync(string subject, CancellationToken ct);

    /// <summary>Replaces the sign-in of the same identifier: its end.</summary>
    ValueTask UpdateAsync(SignInRecord signIn, CancellationToken ct);
}

/// <summary>
/// Connection keys kept in this process's memory, and lost when it stops: every key must then be created
/// again. For development and tests; a host keeps keys in its own database.
/// </summary>
public sealed class InMemoryConnectionKeyStore : IConnectionKeyStore
{
    private readonly Dictionary<string, ConnectionKeyRecord> _byId = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ValueTask AddAsync(ConnectionKeyRecord key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            _byId.Add(key.Id, key);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<ConnectionKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> hash, CancellationToken ct)
    {
        lock (_gate)
        {
            // Compared in constant time, as every hash of a key is.
            ConnectionKeyRecord? found = null;
            foreach (var key in _byId.Values)
            {
                if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(key.Hash.Span, hash.Span))
                {
                    found = key;
                }
            }

            return ValueTask.FromResult(found);
        }
    }

    public ValueTask<ConnectionKeyRecord?> FindAsync(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_byId.GetValueOrDefault(id));
        }
    }

    public ValueTask<IReadOnlyList<ConnectionKeyRecord>> ListAsync(string subject, CancellationToken ct)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ConnectionKeyRecord>>(
                [.. _byId.Values.Where(k => k.Subject == subject).OrderBy(k => k.Created)]);
        }
    }

    public ValueTask UpdateAsync(ConnectionKeyRecord key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            _byId[key.Id] = key;
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Live sign-ins kept in this process's memory, and lost when it stops: every person must then sign in again.
/// For one instance; several behind one name need a store they share.
/// </summary>
public sealed class InMemorySignInStore : ISignInStore
{
    private readonly Dictionary<string, SignInRecord> _byId = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ValueTask AddAsync(SignInRecord signIn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        lock (_gate)
        {
            _byId.Add(signIn.Id, signIn);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<SignInRecord?> FindAsync(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_byId.GetValueOrDefault(id));
        }
    }

    public ValueTask<IReadOnlyList<SignInRecord>> ListAsync(string subject, CancellationToken ct)
    {
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<SignInRecord>>(
                [.. _byId.Values.Where(s => s.Subject == subject).OrderBy(s => s.SignedIn)]);
        }
    }

    public ValueTask UpdateAsync(SignInRecord signIn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        lock (_gate)
        {
            _byId[signIn.Id] = signIn;
        }

        return ValueTask.CompletedTask;
    }
}
