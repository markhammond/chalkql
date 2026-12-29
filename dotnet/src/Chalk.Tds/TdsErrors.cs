using System.Globalization;
using Chalk.Client;
using Microsoft.Extensions.Logging;

namespace Chalk.Tds;

/// <summary>
/// A failure as a TDS client sees it: ChalkQL's own message where it is written for the caller, and a
/// correlation id in its place where the message could quote what a source said.
/// </summary>
/// <remarks>
/// The rule: a ChalkQL error whose message can quote a source, the SQL sent
/// to it, or a policy's folded values is answered with its code and a correlation id, and the detail is
/// logged. Anything this class does not know to be written for the caller is withheld too.
/// </remarks>
internal static partial class TdsErrors
{
    /// <summary>The error number every ChalkQL failure carries: the first of SQL Server's range for an application's own errors.</summary>
    public const int Number = 50_000;

    private static readonly HashSet<string> Withheld = new(StringComparer.Ordinal)
    {
        ChalkErrorCodes.SourceFailed,
        ChalkErrorCodes.SourceTimeout,
        ChalkErrorCodes.SourceContract,
        ChalkErrorCodes.SourceRefresh,
        ChalkErrorCodes.ExecutionFailed,
        ChalkErrorCodes.UserFunctionContract,
        ChalkErrorCodes.ConformanceFailed,
        ChalkErrorCodes.PlanBreaksEntitlements,
        ChalkErrorCodes.InvalidUtf8,
        ChalkErrorCodes.DeclarationNotHeld,
        ChalkErrorCodes.BatchLifetime,
    };

    /// <summary>The message the client is sent for <paramref name="failure"/>; what is withheld is logged.</summary>
    public static string MessageFor(Exception failure, ILogger log)
    {
        switch (failure)
        {
            case TdsRefusal refusal:
                return refusal.Message;

            case ContextRequiredException required:
                return required.Message;

            case Chalk.Entitlements.EntitlementException { Code: null } refusal:
                return refusal.Message;

            case PlanningException { Code: null, Kind: PlanErrorKinds.Parse or PlanErrorKinds.Validation or PlanErrorKinds.Unsupported } planning:
                return planning.Message;

            case ChalkException chalk when chalk.Code is { } code:
                if (Withheld.Contains(code) || !WrittenForTheCaller(code))
                {
                    var correlation = Guid.NewGuid();
                    Log.Withheld(log, code, correlation, failure);
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"The statement failed with {code}; its detail is in the server's log under correlation id {correlation}.");
                }

                return chalk.Message;

            default:
                var id = Guid.NewGuid();
                Log.Internal(log, id, failure);
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"The server failed; its detail is in the server's log under correlation id {id}.");
        }
    }

    /// <summary>Whether a code's message is one ChalkQL writes for the caller, by the class of its SQLSTATE.</summary>
    private static bool WrittenForTheCaller(string code)
    {
        if (code == ChalkErrorCodes.PlannerUnavailable)
        {
            return true;
        }

        var state = ChalkSqlStates.Of(code);
        return state is "42501" or "28000" or "57014"
            || (state is not null
                && (state.StartsWith("53", StringComparison.Ordinal)
                    || state.StartsWith("42", StringComparison.Ordinal)
                    || state.StartsWith("22", StringComparison.Ordinal)
                    || state.StartsWith("0A", StringComparison.Ordinal)
                    || state.StartsWith("54", StringComparison.Ordinal)));
    }

    internal static partial class Log
    {
        public const string Category = "Chalk.Tds";

        /// <summary>
        /// Where each statement is logged, apart from the rest, so that a host keeps or drops them by category.
        /// </summary>
        /// <remarks>
        /// A statement is only ever logged with its values replaced by pseudonyms: a client writes them into
        /// its text. Names and structure stay, so a line says what was asked and of what. One value has one
        /// pseudonym within a statement's shape, and across restarts too when the host gives the engine a salt.
        /// </remarks>
        public const string Statements = "Chalk.Tds.Statements";

        [LoggerMessage(EventId = 20, Level = LogLevel.Information,
            Message = "subject {Subject} on connection {Connection} ran a statement: {Rows} rows in {Milliseconds} ms: {RedactedSql}")]
        public static partial void StatementRan(ILogger logger, string subject, string connection, long rows, long milliseconds, string redactedSql);

        [LoggerMessage(EventId = 21, Level = LogLevel.Warning,
            Message = "a statement of subject {Subject} on connection {Connection} failed with {Code} after {Milliseconds} ms: {RedactedSql}")]
        public static partial void StatementFailed(ILogger logger, string subject, string connection, string code, long milliseconds, string redactedSql);

        [LoggerMessage(EventId = 22, Level = LogLevel.Information,
            Message = "a statement of subject {Subject} on connection {Connection} was stopped after {Milliseconds} ms and {Rows} rows: {RedactedSql}")]
        public static partial void StatementStopped(ILogger logger, string subject, string connection, long milliseconds, long rows, string redactedSql);

        /// <summary>A table a caller's listing leaves out, by the code of the refusal: never its message.</summary>
        [LoggerMessage(EventId = 24, Level = LogLevel.Debug,
            Message = "{Schema}.{Table} is not listed for this caller: {Reason}")]
        public static partial void TableNotListed(ILogger logger, string schema, string table, string reason);

        [LoggerMessage(EventId = 23, Level = LogLevel.Debug,
            Message = "subject {Subject} on connection {Connection}: a question about what there is was answered: {Name}")]
        public static partial void CatalogAnswered(ILogger logger, string subject, string connection, string name);

        [LoggerMessage(EventId = 26, Level = LogLevel.Warning,
            Message = "the host has a schema named sys, so its callers read that one, and ChalkTdsOptions.SystemTables gives them no other")]
        public static partial void SystemTablesNotServed(ILogger logger);

        /// <summary>A setting's name, and never the rest of the statement.</summary>
        [LoggerMessage(EventId = 25, Level = LogLevel.Debug,
            Message = "subject {Subject} on connection {Connection}: {Setting}")]
        public static partial void SettingRead(ILogger logger, string subject, string connection, string setting);

        [LoggerMessage(EventId = 1, Level = LogLevel.Error,
            Message = "a statement failed with {Code}; the caller was given correlation id {Correlation}")]
        public static partial void Withheld(ILogger logger, string code, Guid correlation, Exception failure);

        [LoggerMessage(EventId = 2, Level = LogLevel.Error,
            Message = "a request failed inside the endpoint; the caller was given correlation id {Correlation}")]
        public static partial void Internal(ILogger logger, Guid correlation, Exception failure);

        [LoggerMessage(EventId = 3, Level = LogLevel.Information,
            Message = "login accepted for subject {Subject} from {Address}, server name {ServerName}")]
        public static partial void LoginAccepted(ILogger logger, string subject, System.Net.IPAddress? address, string serverName);

        [LoggerMessage(EventId = 4, Level = LogLevel.Information,
            Message = "login refused for {Address}: {Reason}")]
        public static partial void LoginRefused(ILogger logger, System.Net.IPAddress? address, string reason);

        [LoggerMessage(EventId = 6, Level = LogLevel.Information,
            Message = "request refused for subject {Subject} from {Address}: {Reason}")]
        public static partial void RequestRefused(ILogger logger, string subject, System.Net.IPAddress? address, string reason);

        [LoggerMessage(EventId = 5, Level = LogLevel.Debug,
            Message = "connection from {Address} closed: {Reason}")]
        public static partial void Closed(ILogger logger, System.Net.IPAddress? address, string reason);
    }
}

/// <summary>A refusal the endpoint itself makes, with a message written for the caller.</summary>
internal sealed class TdsRefusal(string message) : Exception(message);
