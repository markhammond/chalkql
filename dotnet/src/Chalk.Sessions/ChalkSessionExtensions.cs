using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chalk.Sessions;

/// <summary>
/// Sessions in an ASP.NET Core host: <c>builder.Services.AddChalkSessions(options)</c>, with an
/// <see cref="IConnectionKeyStore"/> and an <see cref="ISignInStore"/> the host registers. A wire endpoint
/// then decides its logins by them, and the host's sign-in page makes the sign-ins.
/// </summary>
/// <remarks>
/// The stores are the host's choice and must be registered, in-memory ones by name: a default that lost
/// every key at a restart is a choice nobody should make by omission.
/// </remarks>
public static class ChalkSessionExtensions
{
    /// <summary>Adds <see cref="ChalkSessions"/>, as <paramref name="options"/> say.</summary>
    /// <exception cref="ArgumentException">An option is out of range: refused here, never at the first sign-in.</exception>
    /// <exception cref="InvalidOperationException">Sessions are added already.</exception>
    public static IServiceCollection AddChalkSessions(this IServiceCollection services, ChalkSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);
        if (services.Any(s => s.ServiceType == typeof(ChalkSessions)))
        {
            throw new InvalidOperationException("AddChalkSessions has been called already.");
        }

        return services.AddSingleton(provider => Make(options, provider));
    }

    /// <summary>
    /// The sessions of <paramref name="environment"/>, for a module that needs them. A host that added none,
    /// or gave them nowhere to be kept, is told so.
    /// </summary>
    internal static ChalkSessions RequireSessions(this IServiceProvider services, string environment)
    {
        var sessions = services.GetService<ChalkSessions>()
            ?? throw new InvalidOperationException(
                "Logins are decided by connection keys or live sign-ins, and no sessions are added: call services.AddChalkSessions(options).");
        return string.Equals(sessions.Options.Environment, environment, StringComparison.Ordinal)
            ? sessions
            : throw new InvalidOperationException(
                $"The endpoint serves the environment '{environment}', and the sessions are of '{sessions.Options.Environment}': give both options one Environment.");
    }

    private static ChalkSessions Make(ChalkSessionOptions options, IServiceProvider services)
    {
        if ((options.KeyStore ?? services.GetService<IConnectionKeyStore>()) is not { } keys
            || (options.SignInStore ?? services.GetService<ISignInStore>()) is not { } signIns)
        {
            throw new InvalidOperationException(
                "Sessions are added, and no store is registered to keep them: register an IConnectionKeyStore and "
                + "an ISignInStore, or set ChalkSessionOptions.KeyStore and SignInStore. InMemoryConnectionKeyStore "
                + "and InMemorySignInStore keep them until the process stops.");
        }

        return new ChalkSessions(
            options,
            new EnvironmentKeys(keys, options.Environment),
            new EnvironmentSignIns(signIns, options.Environment),
            services.GetService<TimeProvider>() ?? TimeProvider.System,
            (services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger(SessionLog.CategoryFor(options.Environment)));
    }

    private static void Validate(ChalkSessionOptions options)
    {
        if (options.Environment.Length > 64
            || options.Environment.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            throw new ArgumentException(
                $"Environment is '{options.Environment}': name it as its endpoint's options name the engine's environment, "
                + "in at most 64 letters, digits, '-', '_' and '.'.",
                nameof(options));
        }

        if (!options.SignInUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("SignInUrl must be absolute: it is shown to a person in another program.", nameof(options));
        }

        if (options.KeyLifetime <= TimeSpan.Zero || options.SessionLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentException("KeyLifetime and SessionLifetime must be positive.", nameof(options));
        }

        if (options.MaxSignInAge is { } age && age <= TimeSpan.Zero)
        {
            throw new ArgumentException("MaxSignInAge must be positive, or null to take the provider's assertion.", nameof(options));
        }

        if (options.MaxKeysPerSubject < 1)
        {
            throw new ArgumentException("MaxKeysPerSubject must be at least 1.", nameof(options));
        }

        if (options.RequiredAmr.Count == 0 && options.RequiredAcr.Count == 0)
        {
            throw new ArgumentException(
                "RequiredAmr and RequiredAcr are both empty, so no sign-in could show the second factor a session needs. "
                + "Name the methods or classes your identity provider asserts for one.",
                nameof(options));
        }

        if (options.IPv4PrefixLength is < 1 or > 32 || options.IPv6PrefixLength is < 1 or > 128)
        {
            throw new ArgumentException(
                "IPv4PrefixLength must be 1 to 32 and IPv6PrefixLength 1 to 128; to check no address, set CheckAddress false.",
                nameof(options));
        }
    }
}
