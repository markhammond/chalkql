namespace Chalk.Tds;

/// <summary>
/// Whom one statement that reads <c>sys</c> runs for: what the catalog lists for them, and who they are. The tables and
/// functions of <c>sys</c> read it while the statement runs, and nothing of it is in the statement's plan.
/// </summary>
/// <param name="Rows">What the catalog lists for callers with these rights, as it was when the statement began.</param>
/// <param name="Login">Who is logged in, as the endpoint's other answers name them.</param>
/// <param name="Windows">Whether they logged in with their Windows sign-in.</param>
/// <param name="Database">The database the connection named.</param>
/// <param name="Options">What the server says of itself: its name, and the SQL Server version it reports.</param>
internal sealed record SystemCaller(SystemRows Rows, string Login, bool Windows, string Database, ChalkTdsOptions Options)
{
    /// <summary>The number of the one database there is: the first SQL Server gives one that is not its own.</summary>
    public const int DatabaseId = 5;

    private static readonly AsyncLocal<SystemCaller?> Running = new();

    /// <summary>The caller whose statement this is. A statement run for nobody fails.</summary>
    public static SystemCaller Current =>
        Running.Value ?? throw new InvalidOperationException("A statement read the sys tables with no caller to read them for.");

    /// <summary>
    /// What the calling method runs from here on, it runs for this caller. It ends with that method, which is
    /// asynchronous, and nothing outside it sees it.
    /// </summary>
    public void Enter() => Running.Value = this;

    public override string ToString() => nameof(SystemCaller);
}
