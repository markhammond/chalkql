namespace Chalk.Sessions;

/// <summary>
/// The session rules: what a connection key is good for, what proof a sign-in must carry, how long a live
/// sign-in lasts, and how strictly a connection must come from the address its owner signed in from.
/// </summary>
/// <remarks>
/// A client such as Excel keeps a long-lived connection key as its password; the server lets it through only
/// while its owner has a live multi-factor sign-in, made from the same address. Every default is the
/// cautious one.
/// </remarks>
public sealed class ChalkSessionOptions
{
    /// <summary>
    /// The page a person signs in at, as it is named in the refusal a connection gets when its owner has no
    /// live sign-in: "Sign in at {SignInUrl}, then refresh." Required.
    /// </summary>
    public required Uri SignInUrl { get; init; }

    /// <summary>
    /// The environment these sessions are for: the environment, as its endpoint's options name it, of the
    /// engine they sign people in to. Empty, the default, for an application that serves one engine. A key or
    /// a sign-in made in one environment does not exist in another.
    /// </summary>
    public string Environment { get; init; } = string.Empty;

    /// <summary>
    /// Where this environment's connection keys are kept. Null, the default, takes the
    /// <see cref="IConnectionKeyStore"/> the host registered. Environments may each have a store, or share
    /// one: every record names its environment, and an environment sees only its own.
    /// </summary>
    public IConnectionKeyStore? KeyStore { get; init; }

    /// <summary>
    /// Where this environment's live sign-ins are kept. Null, the default, takes the
    /// <see cref="ISignInStore"/> the host registered.
    /// </summary>
    public ISignInStore? SignInStore { get; init; }

    /// <summary>How long a connection key is good for from its creation: 90 days by default.</summary>
    public TimeSpan KeyLifetime { get; init; } = TimeSpan.FromDays(90);

    /// <summary>How many unrevoked, unexpired keys one person may hold: 5 by default, one per machine.</summary>
    public int MaxKeysPerSubject { get; init; } = 5;

    /// <summary>
    /// How long a sign-in stays live: 8 hours from the sign-in by default, absolute and never extended by use,
    /// since a workbook that refreshes on a timer would otherwise keep it alive for ever.
    /// </summary>
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromHours(8);

    /// <summary>
    /// The authentication methods a sign-in's <c>amr</c> must name one of: <c>mfa</c> by default. A sign-in
    /// whose <c>amr</c> names none of them, and whose <c>acr</c> is none of <see cref="RequiredAcr"/>,
    /// makes no session.
    /// </summary>
    public IReadOnlyList<string> RequiredAmr { get; init; } = ["mfa"];

    /// <summary>The authentication context classes a sign-in's <c>acr</c> may be instead: none by default.</summary>
    public IReadOnlyList<string> RequiredAcr { get; init; } = [];

    /// <summary>
    /// How long ago, at most, the identity provider may have authenticated the person (<c>auth_time</c>). Null,
    /// the default, takes the provider's assertion as it stands: the provider owns how often a person proves
    /// themself. Set, a sign-in without <c>auth_time</c> or older than this makes no session.
    /// </summary>
    public TimeSpan? MaxSignInAge { get; init; }

    /// <summary>
    /// Whether a connection must come from the address its owner signed in from: true by default. Off, a
    /// stolen key works from anywhere for as long as its owner is signed in somewhere.
    /// </summary>
    public bool CheckAddress { get; init; } = true;

    /// <summary>
    /// How many leading bits of an IPv4 address must match the sign-in's: 32 by default, the address exactly.
    /// </summary>
    public int IPv4PrefixLength { get; init; } = 32;

    /// <summary>
    /// How many leading bits of an IPv6 address must match the sign-in's: 128 by default, the address exactly.
    /// A network whose hosts use temporary addresses wants 64.
    /// </summary>
    public int IPv6PrefixLength { get; init; } = 128;
}
