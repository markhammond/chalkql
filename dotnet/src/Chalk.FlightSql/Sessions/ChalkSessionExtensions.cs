using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chalk.FlightSql.Sessions;

/// <summary>
/// Sessions in an ASP.NET Core host: <c>builder.Services.AddAuthentication().AddChalkSessions(options)</c>, with
/// an <see cref="IConnectionKeyStore"/> and an <see cref="ISignInStore"/> the host registers, and the Flight
/// SQL endpoint told to authenticate with <see cref="ChalkSessionDefaults.AuthenticationScheme"/>.
/// </summary>
/// <remarks>
/// The stores are the host's choice and must be registered, in-memory ones by name: a default that lost
/// every key at a restart is a choice nobody should make by omission.
/// </remarks>
public static class ChalkSessionExtensions
{
    /// <summary>Adds the session scheme and <see cref="ChalkSessions"/>, as <paramref name="options"/> say.</summary>
    /// <exception cref="ArgumentException">An option is out of range: refused here, never at the first sign-in.</exception>
    public static AuthenticationBuilder AddChalkSessions(this AuthenticationBuilder builder, ChalkSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);
        var services = builder.Services;
        services.AddDataProtection();
        services.AddSingleton(options);
        services.AddSingleton(provider => new ChalkSessions(
            options,
            provider.GetRequiredService<IConnectionKeyStore>(),
            provider.GetRequiredService<ISignInStore>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            (provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger(SessionLog.Category)));
        services.AddSingleton(provider => new SessionBearers(provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton(provider => new FailedHandshakes(options, provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(provider => new SessionHandshake(
            provider.GetRequiredService<ChalkSessions>(),
            provider.GetRequiredService<SessionBearers>(),
            provider.GetRequiredService<FailedHandshakes>(),
            provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance));
        return builder.AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(ChalkSessionDefaults.AuthenticationScheme, _ => { });
    }

    /// <summary>Refuses a host that added sessions and registered no store to keep them in.</summary>
    internal static void RequireStores(IServiceProvider services)
    {
        if (services.GetService<ChalkSessionOptions>() is null)
        {
            return;
        }

        if (services.GetService<IConnectionKeyStore>() is null || services.GetService<ISignInStore>() is null)
        {
            throw new InvalidOperationException(
                "Sessions are added, and no store is registered to keep them: register an IConnectionKeyStore and "
                + "an ISignInStore. InMemoryConnectionKeyStore and InMemorySignInStore keep them until the process stops.");
        }
    }

    private static void Validate(ChalkSessionOptions options)
    {
        if (!options.SignInUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("SignInUrl must be absolute: it is shown to a person in another program.", nameof(options));
        }

        if (options.KeyLifetime <= TimeSpan.Zero || options.SessionLifetime <= TimeSpan.Zero || options.FailedHandshakeWindow <= TimeSpan.Zero)
        {
            throw new ArgumentException("KeyLifetime, SessionLifetime and FailedHandshakeWindow must be positive.", nameof(options));
        }

        if (options.MaxSignInAge is { } age && age <= TimeSpan.Zero)
        {
            throw new ArgumentException("MaxSignInAge must be positive, or null to take the provider's assertion.", nameof(options));
        }

        if (options.MaxKeysPerSubject < 1 || options.MaxFailedHandshakes < 1)
        {
            throw new ArgumentException("MaxKeysPerSubject and MaxFailedHandshakes must be at least 1.", nameof(options));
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
