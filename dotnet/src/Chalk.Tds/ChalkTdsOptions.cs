using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sessions;

namespace Chalk.Tds;

/// <summary>
/// How the SQL Server protocol endpoint serves an engine: its certificate, who may log in, and how long a
/// statement may run.
/// </summary>
/// <remarks>
/// Every connection is encrypted: a client that will not encrypt is refused before it sends a login. The
/// endpoint is not SQL Server. It runs ChalkQL statements and answers what it was built to answer, and
/// refuses the rest by name.
/// </remarks>
public sealed class ChalkTdsOptions
{
    /// <summary>The certificate the server proves itself with, with its private key. Required.</summary>
    public required X509Certificate2 Certificate { get; init; }

    /// <summary>
    /// How a login is decided: the modules that say who a client is, by its connection key, its Windows
    /// sign-in or a way of the host's own, and what must then be so of that person. Required. All of it but
    /// the identifying is asked again before each request.
    /// </summary>
    public required ConnectionAuthentication Authentication { get; init; }

    /// <summary>
    /// The request context a caller's statements run with, asked at login and again before each request, so
    /// that what changes about a person takes effect at once. A caller given null is refused. Null, the
    /// default, gives every caller none, which an engine under an access policy refuses.
    /// </summary>
    public Func<TdsCaller, CancellationToken, ValueTask<RequestContext?>>? ContextFor { get; init; }

    /// <summary>The environment of the engine this endpoint serves, as its sessions name it. Empty for an application that names none.</summary>
    public string Environment { get; init; } = string.Empty;

    /// <summary>
    /// How long a statement may run. Null, the default, sets none: the client's own time limit, which
    /// arrives as a cancellation, and the host's limits govern.
    /// </summary>
    public TimeSpan? StatementTimeout { get; init; }

    /// <summary>
    /// How long a connection has to log in, counted from when it connects: 30 seconds by default. A
    /// connection that has not logged in by then is closed. A requirement that waits for a person, such as an
    /// approval on a phone, waits within it, and within the client's own time limit.
    /// </summary>
    public TimeSpan LoginTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The options of the ADO.NET data source statements run through. The defaults when null.</summary>
    public ChalkDataSourceOptions? DataSource { get; init; }

    /// <summary>The name the server gives itself in its messages: ChalkQL by default.</summary>
    public string ServerName { get; init; } = "ChalkQL";

    /// <summary>
    /// The SQL Server version the endpoint reports where a client decides what to send by it: 16.0, SQL
    /// Server 2022's, by default.
    /// </summary>
    public Version ReportedVersion { get; init; } = new(16, 0, 1000);

    /// <summary>
    /// Whether a statement may read SQL Server's <c>sys</c> tables, such as <c>sys.tables</c> and <c>sys.columns</c>, and
    /// call the functions that go with them, such as <c>OBJECT_ID</c>. Off by default, and such a statement is then
    /// refused, but for those the endpoint knows Excel and Microsoft's JDBC driver to send.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tables say what the endpoint's other listings say: what the catalog holds, without a table or a column the
    /// access policy keeps from the caller, and without a word of the policy. A statement reads them alone, and not
    /// together with the host's own tables. A host with a schema of its own named <c>sys</c> keeps that one, and gets
    /// none of these.
    /// </para>
    /// <para>
    /// For each set of rights among the callers who read them, the endpoint keeps a small engine of its own on the host's
    /// planner, from the first such statement until the last connection that used it closes.
    /// </para>
    /// </remarks>
    public bool SystemTables { get; init; }
}

/// <summary>Who is logged in, as the host is handed it to say which request context their statements run with.</summary>
public sealed class TdsCaller
{
    /// <summary>The person, with a claim for each attribute the modules gave: their sign-in's, for one.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>The person's stable identifier.</summary>
    public required string Subject { get; init; }

    /// <summary>The address the connection came from.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>The environment of the engine: <see cref="ChalkTdsOptions.Environment"/>.</summary>
    public string Environment { get; init; } = string.Empty;

    /// <summary>The server the client says it was told to connect to. Something it says, not something it proves.</summary>
    public string? ServerName { get; init; }

    /// <summary>The database the client asked for; empty when it asked for none.</summary>
    public string Database { get; init; } = string.Empty;
}
