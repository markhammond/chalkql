using Chalk.Client;
using Chalk.Entitlements;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chalk.FlightSql;

/// <summary>
/// ChalkQL's Flight SQL endpoint in an ASP.NET Core host: <c>builder.Services.AddChalkFlightSql(engine)</c>,
/// then <c>app.MapChalkFlightSql()</c>.
/// </summary>
/// <remarks>
/// <para>
/// The host builds its engine, its sources and its policy in C#, as everywhere else ChalkQL is embedded, and
/// owns them: the endpoint never disposes the engine. Every call must be authenticated by one of the host's
/// ASP.NET Core authentication schemes, and must arrive over TLS unless the host allows otherwise.
/// </para>
/// <para>
/// Tickets and prepared statements' handles are sealed with ASP.NET Core Data Protection, so the key ring
/// must persist across restarts and, with several instances, be shared, as any ASP.NET Core site's cookies
/// need.
/// </para>
/// </remarks>
public static class ChalkFlightSqlExtensions
{
    /// <summary>Serves <paramref name="engine"/> over Flight SQL with the default options.</summary>
    /// <exception cref="InvalidOperationException">The endpoint is already added: an application serves one.</exception>
    public static IServiceCollection AddChalkFlightSql(this IServiceCollection services, ChalkEngine engine) =>
        services.AddChalkFlightSql(engine, new ChalkFlightSqlOptions());

    /// <summary>Serves <paramref name="engine"/> over Flight SQL, as <paramref name="options"/> say.</summary>
    /// <exception cref="ArgumentException">An option is out of range: refused here, never at the first call.</exception>
    /// <exception cref="InvalidOperationException">The endpoint is already added: an application serves one.</exception>
    public static IServiceCollection AddChalkFlightSql(
        this IServiceCollection services, ChalkEngine engine, ChalkFlightSqlOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        return Add(services, engine, entitled: null, options);
    }

    /// <summary>
    /// Serves <paramref name="entitled"/>'s engine over Flight SQL under its access policy: every statement is
    /// prepared through it, with the context <see cref="ChalkFlightSqlOptions.ContextFor"/> gives the caller,
    /// and the catalog a caller browses is the catalog a statement of theirs could read.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> gives no <see cref="ChalkFlightSqlOptions.ContextFor"/>, or an option is out
    /// of range: refused here, never at the first call.
    /// </exception>
    /// <exception cref="InvalidOperationException">The endpoint is already added: an application serves one.</exception>
    public static IServiceCollection AddChalkFlightSql(
        this IServiceCollection services, EntitledEngine entitled, ChalkFlightSqlOptions options)
    {
        ArgumentNullException.ThrowIfNull(entitled);
        ArgumentNullException.ThrowIfNull(options);
        if (options.ContextFor is null)
        {
            throw new ArgumentException(
                "An engine with an access policy needs ChalkFlightSqlOptions.ContextFor: the policy reads each "
                + "caller's request context, and nothing says what it is without it.",
                nameof(options));
        }

        return Add(services, entitled.Engine, entitled, options);
    }

    private static IServiceCollection Add(
        IServiceCollection services, ChalkEngine engine, EntitledEngine? entitled, ChalkFlightSqlOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        Validate(options);
        if (services.Any(s => s.ServiceType == typeof(EndpointState)))
        {
            throw new InvalidOperationException(
                "AddChalkFlightSql has been called already: an application serves one Flight SQL endpoint, "
                + "since a Flight client names no service to choose between two.");
        }

        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provider => new EndpointState(
            engine,
            entitled,
            options,
            provider.GetRequiredService<IDataProtectionProvider>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance));
        services.AddSingleton(provider => entitled is null
            ? new CatalogListing(provider.GetRequiredService<EndpointState>())
            : new EntitledCatalogListing(provider.GetRequiredService<EndpointState>()));
        services.AddGrpc().AddFlightServer<FlightSqlEndpoint>();
        return services;
    }

    /// <summary>Maps the Flight SQL endpoint: Arrow Flight's gRPC service, at its own routes.</summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="AddChalkFlightSql"/> was not called, or an authentication scheme the options name, or the
    /// default the endpoint would use, is not registered: refused here, never at the first call.
    /// </exception>
    public static IEndpointConventionBuilder MapChalkFlightSql(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var state = endpoints.ServiceProvider.GetService<EndpointState>()
            ?? throw new InvalidOperationException(
                "MapChalkFlightSql needs the endpoint's services: call builder.Services.AddChalkFlightSql(engine) first.");
        RequireSchemes(endpoints.ServiceProvider, state.Options);
        Sessions.ChalkSessionExtensions.RequireStores(endpoints.ServiceProvider);
        return endpoints.MapFlightEndpoint();
    }

    private static void Validate(ChalkFlightSqlOptions options)
    {
        if (options.MaxPreparedStatements < 1)
        {
            throw new ArgumentException(
                $"MaxPreparedStatements is {options.MaxPreparedStatements}, and a connection must be able to hold at least one prepared statement.",
                nameof(options));
        }

        if (options.MaxConcurrentResults < 1)
        {
            throw new ArgumentException(
                $"MaxConcurrentResults is {options.MaxConcurrentResults}, and a connection must be able to read at least one result.",
                nameof(options));
        }

        if (options.HandleLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentException("HandleLifetime must be positive: a ticket must outlive the call that issues it.", nameof(options));
        }

        if (options.StatementTimeout is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentException(
                "StatementTimeout must be positive, or null for none.", nameof(options));
        }

        if (options.AuthenticationSchemes.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("AuthenticationSchemes names a scheme with no name.", nameof(options));
        }
    }

    /// <remarks>
    /// The scheme provider answers from what was registered, synchronously in practice; this runs once, at
    /// startup, and never in a call.
    /// </remarks>
    private static void RequireSchemes(IServiceProvider services, ChalkFlightSqlOptions options)
    {
        var schemes = services.GetService<IAuthenticationSchemeProvider>()
            ?? throw new InvalidOperationException(
                "The Flight SQL endpoint authenticates every call, and no authentication is registered: call "
                + "builder.Services.AddAuthentication(…) with the schemes callers sign in with.");
        if (options.AuthenticationSchemes.Count == 0)
        {
            if (schemes.GetDefaultAuthenticateSchemeAsync().GetAwaiter().GetResult() is null)
            {
                throw new InvalidOperationException(
                    "The Flight SQL endpoint authenticates every call with the default authenticate scheme, and "
                    + "none is set. Set one in AddAuthentication, or name the schemes in ChalkFlightSqlOptions.AuthenticationSchemes.");
            }

            return;
        }

        foreach (var name in options.AuthenticationSchemes)
        {
            if (schemes.GetSchemeAsync(name).GetAwaiter().GetResult() is null)
            {
                throw new InvalidOperationException(
                    $"ChalkFlightSqlOptions.AuthenticationSchemes names '{name}', and no authentication scheme of that name is registered.");
            }
        }
    }
}
