using System.Globalization;

namespace Chalk;

/// <summary>
/// Base of every exception Chalk raises on purpose. Lives in <c>Chalk.Ir</c> because that is the
/// bottom of the package graph and every other package needs to derive from it (ADR 0005).
/// </summary>
/// <remarks>
/// Messages are self-contained: what happened, where (SQL position, operator path, table), the rule
/// it meets and what to do about it, naming nothing a host cannot see. See
/// <c>docs/design/04-client.md</c> §10 and design 61. Each ends with its <see cref="Code"/> in
/// brackets, so a log line carries the code a host can look up and branch on.
/// <para>
/// It is a <see cref="System.Data.Common.DbException"/>, as every ADO.NET provider's error is, so a
/// caller that reaches ChalkQL through <c>System.Data</c> catches it where it catches any other
/// (D379). <see cref="System.Data.Common.DbException.IsTransient"/> is true where trying again can
/// succeed: an unavailable planner.
/// </para>
/// </remarks>
public abstract class ChalkException : System.Data.Common.DbException
{
    /// <summary>An error that breaks the rule <paramref name="code"/>, one of <see cref="ChalkErrorCodes"/>.</summary>
    protected ChalkException(string code, string message)
        : this(code, message, innerException: null)
    {
    }

    /// <summary>The same, wrapping what failed.</summary>
    protected ChalkException(string code, string message, Exception? innerException)
        : this([new ChalkViolation(code, message)], message, innerException)
    {
    }

    /// <summary>
    /// An error that breaks every rule in <paramref name="violations"/>, in the order they were
    /// found, worded by <paramref name="message"/>, which ends with the first one's code.
    /// </summary>
    protected ChalkException(IReadOnlyList<ChalkViolation> violations, string message, Exception? innerException)
        : base(WithCode(violations.Count > 0 ? violations[0].Code : null, message), innerException)
    {
        Violations = violations;
    }

    /// <summary>The same, breaking no rule a code names.</summary>
    protected ChalkException(string message)
        : this([], message, innerException: null)
    {
    }

    /// <summary>The same, breaking no rule a code names, wrapping what failed.</summary>
    protected ChalkException(string message, Exception? innerException)
        : this([], message, innerException)
    {
    }

    /// <summary>
    /// Every rule this error breaks, in the order they were found. ChalkQL stops at the first today,
    /// so there is one, or none for an error raised without a code.
    /// </summary>
    public IReadOnlyList<ChalkViolation> Violations { get; }

    /// <summary>
    /// The first rule this error breaks, as the glossary names it: one of <see cref="ChalkErrorCodes"/>,
    /// or null when it names none. A host can branch on it, or log it without the names the message
    /// carries.
    /// </summary>
    public string? Code => Violations.Count > 0 ? Violations[0].Code : null;

    /// <summary>
    /// The SQLSTATE of this error's <see cref="Code"/>, as <see cref="ChalkSqlStates"/> lists it, or null
    /// for an error no code names (D380).
    /// </summary>
    /// <remarks>
    /// Where a source or a host's code raised an error of its own and that error carries a SQLSTATE, as a
    /// database provider's does, a <see cref="ChalkErrorCodes.SourceFailed"/> or
    /// <see cref="ChalkErrorCodes.ExecutionFailed"/> error answers the source's instead: it says more
    /// than ChalkQL's class for "the source failed".
    /// </remarks>
    public override string? SqlState =>
        Code switch
        {
            null => null,
            ChalkErrorCodes.SourceFailed or ChalkErrorCodes.ExecutionFailed => Raised() ?? ChalkSqlStates.Of(Code),
            var code => ChalkSqlStates.Of(code),
        };

    /// <summary>
    /// The message, led, for an error raised while a query ran, by the operator it was raised in, as
    /// an execution failure names it: <c>Execution failed at root/Sort (plan …): …</c>.
    /// </summary>
    public override string Message => _raisedAt is null ? base.Message : _raisedAt + base.Message;

    private string? _raisedAt;

    /// <summary>
    /// Records the operator this error was raised in (D337). The error reaches the host as itself,
    /// so the place is kept here rather than on a wrapper. The first operator to see it is the one
    /// it broke in, so a later one changes nothing.
    /// </summary>
    internal void RaisedAt(ulong planDigest, string operatorPath) =>
        _raisedAt ??= string.Create(
            CultureInfo.InvariantCulture, $"Execution failed at {operatorPath} (plan {planDigest:x16}): ");

    /// <summary>
    /// A message ending with its code in brackets, or as it is when there is none, or when it already
    /// ends with it: an exception that passes on the message of one it wraps, under the same code.
    /// </summary>
    /// <summary>The SQLSTATE of the first error under this one that is not ChalkQL's and carries one.</summary>
    private string? Raised()
    {
        for (var inner = InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.Data.Common.DbException { SqlState: { Length: > 0 } state } and not ChalkException)
            {
                return state;
            }
        }

        return null;
    }

    private static string WithCode(string? code, string message) =>
        code is null || message.EndsWith($"[{code}]", StringComparison.Ordinal)
            ? message
            : $"{message} [{code}]";
}
