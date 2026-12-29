namespace Chalk.Sessions;

/// <summary>
/// A key store as one environment sees it: only its own keys. A key another environment made is not found,
/// not listed and not changed, even when the two keep their keys in one database.
/// </summary>
internal sealed class EnvironmentKeys(IConnectionKeyStore inner, string environment) : IConnectionKeyStore
{
    public ValueTask AddAsync(ConnectionKeyRecord key, CancellationToken ct) => inner.AddAsync(Mine(key), ct);

    public async ValueTask<ConnectionKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> hash, CancellationToken ct) =>
        Own(await inner.FindByHashAsync(hash, ct).ConfigureAwait(false));

    public async ValueTask<ConnectionKeyRecord?> FindAsync(string id, CancellationToken ct) =>
        Own(await inner.FindAsync(id, ct).ConfigureAwait(false));

    public async ValueTask<IReadOnlyList<ConnectionKeyRecord>> ListAsync(string subject, CancellationToken ct) =>
        [.. (await inner.ListAsync(subject, ct).ConfigureAwait(false)).Where(k => Own(k) is not null)];

    public ValueTask UpdateAsync(ConnectionKeyRecord key, CancellationToken ct) => inner.UpdateAsync(Mine(key), ct);

    private ConnectionKeyRecord? Own(ConnectionKeyRecord? key) =>
        key is not null && string.Equals(key.Environment, environment, StringComparison.Ordinal) ? key : null;

    private ConnectionKeyRecord Mine(ConnectionKeyRecord key) =>
        Own(key) ?? throw new InvalidOperationException("A connection key of another environment was about to be written.");
}

/// <summary>A sign-in store as one environment sees it: only its own sign-ins.</summary>
internal sealed class EnvironmentSignIns(ISignInStore inner, string environment) : ISignInStore
{
    public ValueTask AddAsync(SignInRecord signIn, CancellationToken ct) => inner.AddAsync(Mine(signIn), ct);

    public async ValueTask<SignInRecord?> FindAsync(string id, CancellationToken ct) =>
        Own(await inner.FindAsync(id, ct).ConfigureAwait(false));

    public async ValueTask<IReadOnlyList<SignInRecord>> ListAsync(string subject, CancellationToken ct) =>
        [.. (await inner.ListAsync(subject, ct).ConfigureAwait(false)).Where(s => Own(s) is not null)];

    public ValueTask UpdateAsync(SignInRecord signIn, CancellationToken ct) => inner.UpdateAsync(Mine(signIn), ct);

    private SignInRecord? Own(SignInRecord? signIn) =>
        signIn is not null && string.Equals(signIn.Environment, environment, StringComparison.Ordinal) ? signIn : null;

    private SignInRecord Mine(SignInRecord signIn) =>
        Own(signIn) ?? throw new InvalidOperationException("A sign-in of another environment was about to be written.");
}
