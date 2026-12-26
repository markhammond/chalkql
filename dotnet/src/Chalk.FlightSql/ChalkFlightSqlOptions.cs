using System.Security.Claims;
using Chalk.Client;
using Chalk.Data;

namespace Chalk.FlightSql;

/// <summary>
/// How the Flight SQL endpoint serves an engine: who may call it, how long what it hands out lives, and
/// how much one connection may hold at once.
/// </summary>
/// <remarks>
/// Every default is the cautious one. The endpoint runs no clock of its own unless
/// <see cref="StatementTimeout"/> is set: the client's deadline and the host's limits govern.
/// </remarks>
public sealed class ChalkFlightSqlOptions
{
    /// <summary>
    /// The ASP.NET Core authentication schemes a call is authenticated with, tried in order; the first
    /// that succeeds names the caller. Empty, the default, uses the host's default authenticate scheme.
    /// A call no scheme authenticates is refused.
    /// </summary>
    public IReadOnlyList<string> AuthenticationSchemes { get; init; } = [];

    /// <summary>
    /// The caller's stable identifier, from the authenticated principal. By default the <c>sub</c>
    /// claim, else <see cref="ClaimTypes.NameIdentifier"/>. A caller without one is refused: every
    /// ticket and statement handle is bound to the subject it was issued to.
    /// </summary>
    public Func<ClaimsPrincipal, string?>? SubjectOf { get; init; }

    /// <summary>
    /// The request context a caller's statements run with, and its catalog is listed for: under an access
    /// policy, the principal's. Called for every call, with what the host's scheme says about the caller; a
    /// host that looks a principal up caches as it sees fit.
    /// </summary>
    /// <remarks>
    /// Required for an engine with an access policy. Null, from a delegate the host set, refuses the call:
    /// nothing runs for a caller the host gives no context.
    /// </remarks>
    public Func<FlightSqlCaller, CancellationToken, ValueTask<RequestContext?>>? ContextFor { get; init; }

    /// <summary>
    /// How many prepared statements one connection may hold open at once: 32 by default. The next is
    /// refused, naming this limit, until one is closed.
    /// </summary>
    public int MaxPreparedStatements { get; init; } = 32;

    /// <summary>
    /// How many results one connection may read at once: 4 by default. The next is refused, naming this
    /// limit, until one ends.
    /// </summary>
    public int MaxConcurrentResults { get; init; } = 4;

    /// <summary>
    /// How long a statement may run, from the call that runs it until its last batch is written. Null,
    /// the default, sets none: the client's deadline and the host's own limits govern.
    /// </summary>
    public TimeSpan? StatementTimeout { get; init; }

    /// <summary>
    /// How long a ticket or a prepared statement's handle may be presented after it was issued: 8 hours
    /// by default. A session that ends sooner ends them sooner.
    /// </summary>
    public TimeSpan HandleLifetime { get; init; } = TimeSpan.FromHours(8);

    /// <summary>
    /// Accept calls that did not arrive over TLS. False, the default, refuses them: a connection key, a
    /// bearer and every row would otherwise cross the network in the clear. Set it only for development
    /// on one machine, or behind a proxy that terminates TLS and that the forwarded-headers middleware
    /// does not yet describe.
    /// </summary>
    public bool AllowInsecureTransport { get; init; }

    /// <summary>
    /// The options of the ADO.NET data source the endpoint runs statements through: its statement cache
    /// and the prepare options every statement takes. The defaults when null.
    /// </summary>
    public ChalkDataSourceOptions? DataSource { get; init; }
}
