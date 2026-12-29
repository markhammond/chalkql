using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chalk.Sessions;

/// <summary>
/// How an endpoint decides who may connect: the modules that say who a connection is, and what must then be
/// so of that person.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Identify"/> is asked in order and the first module that reads the credential decides; what it
/// refuses, no other module may accept. <see cref="Require"/> must every one be met. So a second factor is
/// added to any way of identifying a person by requiring it, and to none by forgetting it:
/// </para>
/// <code>
/// Identify = [new ConnectionKeyModule(), new WindowsSignInModule { SubjectFor = … }],
/// Require = [new LiveSignInRequirement()],
/// </code>
/// </remarks>
public sealed class ConnectionAuthentication
{
    /// <summary>The ways a connection may say who it is, in the order they are asked. At least one.</summary>
    public required IReadOnlyList<IIdentityModule> Identify { get; init; }

    /// <summary>What must be so of whoever is identified. May be empty only when <see cref="IdentityAlone"/> says so.</summary>
    public required IReadOnlyList<IConnectionRequirement> Require { get; init; }

    /// <summary>
    /// The host accepts whoever a module identifies, with nothing further asked: one factor. False by default,
    /// so that an empty <see cref="Require"/> is refused when the application starts and not discovered later.
    /// </summary>
    public bool IdentityAlone { get; init; }

    /// <summary>
    /// How many refused credentials an address may present within <see cref="FailureWindow"/> before the next
    /// is refused unread: 10 by default. IPv6 addresses are counted per /64, since a host may use many.
    /// </summary>
    public int MaxFailures { get; init; } = 10;

    public TimeSpan FailureWindow { get; init; } = TimeSpan.FromMinutes(15);

    internal void Validate(string parameter)
    {
        if (Identify.Count == 0)
        {
            throw new ArgumentException("Identify names no module, so no connection could say who it is.", parameter);
        }

        if (Require.Count == 0 && !IdentityAlone)
        {
            throw new ArgumentException(
                "Require is empty, so whoever a module identifies would be let in on that alone. Require a second factor, "
                + "such as LiveSignInRequirement, or set IdentityAlone to say that one factor is meant.",
                parameter);
        }

        if (MaxFailures < 1 || FailureWindow <= TimeSpan.Zero)
        {
            throw new ArgumentException("MaxFailures must be at least 1 and FailureWindow positive.", parameter);
        }
    }
}

/// <summary>Why a connection was refused, for an endpoint that tells its client more than the words.</summary>
internal enum LoginRefusal
{
    /// <summary>The credential is no good, or of a kind no module reads.</summary>
    NotIdentified,

    /// <summary>The person is known, and something required of them is not so: they can put it right.</summary>
    RequirementNotMet,

    /// <summary>The address has failed too often lately: the credential was refused unread.</summary>
    TooManyFailures,

    /// <summary>The endpoint's own check refused the caller, as when the host gives it no request context.</summary>
    NotAdmitted,

    /// <summary>A module, a requirement or a store failed. The connection is refused: it is never let through.</summary>
    CheckFailed,
}

/// <summary>A connection that was let in: who it is, and the identifier its limits and handles are bound to.</summary>
internal sealed class AuthenticatedConnection
{
    public required ConnectionIdentity Identity { get; init; }

    /// <summary>The module that identified them.</summary>
    public required string Module { get; init; }

    /// <summary>The connection's own identifier, made at login.</summary>
    public required string Id { get; init; }

    public required string Environment { get; init; }

    public string Subject => Identity.Subject;
}

/// <summary>What was decided: the connection, or the refusal and its words for the caller.</summary>
internal readonly record struct LoginDecision(AuthenticatedConnection? Connection, LoginRefusal? Refusal, string? Message);

/// <summary>Runs an endpoint's modules and requirements for each connection, and again before each of its requests.</summary>
internal sealed class ConnectionAuthenticator
{
    public const string NothingReadsIt =
        "This server does not take that kind of sign-in. Choose another authentication kind in the client.";

    private readonly ConnectionAuthentication _options;
    private readonly IServiceProvider _services;
    private readonly FailedLogins _failures;
    private readonly ILogger _log;

    public ConnectionAuthenticator(ConnectionAuthentication options, string environment, IServiceProvider services)
    {
        _options = options;
        _services = services;
        Environment = environment;
        _log = (services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger(SessionLog.CategoryFor(environment));
        if (options.Identify.Any(m => m is ConnectionKeyModule) || options.Require.Any(r => r is LiveSignInRequirement))
        {
            // Asked for now, so that a host without sessions does not start, and not at the first login.
            services.RequireSessions(environment);
        }

        _failures = new FailedLogins(options.MaxFailures, options.FailureWindow, services.GetService<TimeProvider>() ?? TimeProvider.System);
    }

    public string Environment { get; }

    /// <summary>Decides a login.</summary>
    /// <param name="admit">
    /// The endpoint's own check, asked once everything required is met: null to admit the principal, or the
    /// words of its refusal.
    /// </param>
    public async Task<LoginDecision> LogInAsync(
        ConnectionAttempt attempt, Func<ClaimsPrincipal, CancellationToken, ValueTask<string?>>? admit, CancellationToken ct)
    {
        if (_failures.Exhausted(attempt.Address))
        {
            SessionLog.ConnectionRefused(_log, null, null, attempt.Address, "too many failed logins from this address");
            return new LoginDecision(null, LoginRefusal.TooManyFailures, SessionMessages.TooManyFailures);
        }

        try
        {
            ConnectionIdentity? identity = null;
            string? module = null;
            foreach (var asked in _options.Identify)
            {
                var decision = await asked.IdentifyAsync(attempt, ct).ConfigureAwait(false);
                if (decision.Message is { } words)
                {
                    _failures.Failed(attempt.Address);
                    SessionLog.ConnectionRefused(_log, null, null, attempt.Address, $"{asked.Name}: {decision.Reason}");
                    return new LoginDecision(null, LoginRefusal.NotIdentified, words);
                }

                if (decision.Identity is { } known)
                {
                    (identity, module) = (known, asked.Name);
                    break;
                }
            }

            if (identity is null)
            {
                SessionLog.ConnectionRefused(_log, null, null, attempt.Address, $"no module reads {attempt.Credential}");
                return new LoginDecision(null, LoginRefusal.NotIdentified, NothingReadsIt);
            }

            var connection = new AuthenticatedConnection
            {
                Identity = identity,
                Module = module!,
                Id = ChalkSessions.NewConnectionId(),
                Environment = attempt.Environment,
            };
            var (principal, refusal, message) = await RequiredAsync(connection, attempt.Address, again: false, ct).ConfigureAwait(false);
            if (principal is null)
            {
                return new LoginDecision(null, refusal, message);
            }

            if (admit is not null && await admit(principal, ct).ConfigureAwait(false) is { } refused)
            {
                SessionLog.ConnectionRefused(_log, identity.Subject, identity.By, attempt.Address, "not admitted by the endpoint");
                return new LoginDecision(null, LoginRefusal.NotAdmitted, refused);
            }

            if (identity.LetIn is { } letIn)
            {
                await letIn(ct).ConfigureAwait(false);
            }

            SessionLog.ConnectionLetIn(_log, identity.Subject, module!, identity.By, attempt.Address, connection.Id);
            return new LoginDecision(connection, null, null);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return new LoginDecision(null, LoginRefusal.CheckFailed, Failed("login", attempt.Address, failure));
        }
    }

    /// <summary>
    /// Whether a connection let in earlier may make another request: null when it may, or the words of its
    /// refusal. The identity must still be good, every requirement still met, and the endpoint's own check
    /// is asked again with the person as they are now.
    /// </summary>
    public async Task<string?> AgainAsync(
        AuthenticatedConnection connection,
        IPAddress? address,
        Func<ClaimsPrincipal, CancellationToken, ValueTask<string?>>? admit,
        CancellationToken ct)
    {
        try
        {
            if (connection.Identity.StillGood is { } stillGood && await stillGood(ct).ConfigureAwait(false) is { } ended)
            {
                SessionLog.RequestRefused(_log, connection.Subject, connection.Identity.By, address, $"{connection.Module}: what identified the caller is no longer good");
                return ended;
            }

            var (principal, _, message) = await RequiredAsync(connection, address, again: true, ct).ConfigureAwait(false);
            if (principal is null)
            {
                return message;
            }

            if (admit is not null && await admit(principal, ct).ConfigureAwait(false) is { } refused)
            {
                SessionLog.RequestRefused(_log, connection.Subject, connection.Identity.By, address, "not admitted by the endpoint");
                return refused;
            }

            return null;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return Failed("request", address, failure);
        }
    }

    private async Task<(ClaimsPrincipal? Principal, LoginRefusal? Refusal, string? Message)> RequiredAsync(
        AuthenticatedConnection connection, IPAddress? address, bool again, CancellationToken ct)
    {
        var identity = connection.Identity;
        var claims = new List<Claim>
        {
            new("sub", identity.Subject),
            new("name", identity.UserName),
            new(ChalkSessions.ConnectionClaim, connection.Id),
            new(ModuleClaim, connection.Module),
        };
        Add(claims, identity.Attributes, connection.Module);
        var request = new RequirementRequest
        {
            Identity = identity,
            Address = address,
            Environment = connection.Environment,
            Again = again,
            Services = _services,
        };
        foreach (var requirement in _options.Require)
        {
            var decision = await requirement.CheckAsync(request, ct).ConfigureAwait(false);
            if (decision.Refusal is { } words)
            {
                var reason = $"{requirement.Name}: {decision.Reason}";
                if (again)
                {
                    SessionLog.RequestRefused(_log, identity.Subject, identity.By, address, reason);
                }
                else
                {
                    SessionLog.ConnectionRefused(_log, identity.Subject, identity.By, address, reason);
                }

                return (null, LoginRefusal.RequirementNotMet, words);
            }

            if (decision.Attributes is { } learnt)
            {
                Add(claims, learnt, requirement.Name);
            }
        }

        return (new ClaimsPrincipal(new ClaimsIdentity(claims, "ChalkConnection", "name", "role")), null, null);
    }

    /// <summary>The claim that names the module a connection was identified by.</summary>
    internal const string ModuleClaim = "chalkql:identified_by";

    /// <summary>A module's attributes as claims. None may be a name that says who the person is: that is the identity's to say.</summary>
    private static void Add(List<Claim> claims, IReadOnlyDictionary<string, IReadOnlyList<string>> attributes, string from)
    {
        foreach (var (name, values) in attributes)
        {
            if (name is "sub" or "name" || name.StartsWith("chalkql:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"'{from}' gives an attribute called '{name}', which says who a caller is and is not an attribute.");
            }

            claims.AddRange(values.Select(v => new Claim(name, v)));
        }
    }

    private string Failed(string call, IPAddress? address, Exception failure)
    {
        var correlation = Guid.NewGuid();
        SessionLog.StoreFailed(_log, call, correlation, failure);
        SessionLog.ConnectionRefused(_log, null, null, address, "a check failed");
        return SessionMessages.CheckFailed(correlation);
    }
}
