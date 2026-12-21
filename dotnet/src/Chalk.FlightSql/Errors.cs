using System.Globalization;
using Chalk.Client;
using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace Chalk.FlightSql;

/// <summary>
/// A failure as a Flight SQL client sees it: a gRPC status chosen by the kind of failure, ChalkQL's own
/// message, and its code and SQLSTATE as trailers.
/// </summary>
/// <remarks>
/// <para>
/// Syntax, validation and binding are <see cref="StatusCode.InvalidArgument"/>; a refusal by the access
/// policy, or for want of a context, is <see cref="StatusCode.PermissionDenied"/>; a time limit is
/// <see cref="StatusCode.DeadlineExceeded"/>; a cancel is <see cref="StatusCode.Cancelled"/>. Anything
/// else is <see cref="StatusCode.Internal"/>, with a correlation id and no detail: the detail is logged.
/// </para>
/// <para>
/// A ChalkQL error whose message can quote what a source said, or the SQL sent to it with a policy's
/// predicate folded in, is answered with its code and a correlation id in place of its message, whatever
/// its status. The rest keep their message, which ChalkQL writes for the caller.
/// </para>
/// </remarks>
internal static class Errors
{
    public const string CodeTrailer = "chalkql-code";
    public const string SqlStateTrailer = "chalkql-sqlstate";
    public const string CorrelationTrailer = "chalkql-correlation-id";

    /// <summary>Codes whose message can quote a source, the SQL sent to it, or a policy's folded values.</summary>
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

    /// <summary>A refusal the endpoint itself makes, with a message written for the caller.</summary>
    public static RpcException Refuse(StatusCode status, string message) => new(new Status(status, message));

    /// <summary>
    /// <paramref name="failure"/> as the status the client sees. Logs what is not sent: the detail of an
    /// internal failure, under the correlation id the client is given.
    /// </summary>
    public static RpcException ToRpc(Exception failure, ServerCallContext context, TimeProvider clock, ILogger log)
    {
        switch (failure)
        {
            case RpcException rpc:
                return rpc;

            case OperationCanceledException:
                // A deadline the client set and passed cancels the call as a client's cancel does; the
                // status says which.
                return context.Deadline <= clock.GetUtcNow().UtcDateTime
                    ? Refuse(StatusCode.DeadlineExceeded, "The call passed its deadline, and the statement was stopped.")
                    : Refuse(StatusCode.Cancelled, "The call was cancelled, and the statement was stopped.");

            case ContextRequiredException required:
                return Coded(StatusCode.PermissionDenied, required.Message, required.Code, required.SqlState);

            // The policy's own refusal and the planner's verdict on the statement are written for the caller
            // whether or not they carry a code.
            case Chalk.Entitlements.EntitlementException { Code: null } refusal:
                return Refuse(StatusCode.PermissionDenied, refusal.Message);

            case PlanningException { Code: null, Kind: PlanErrorKinds.Parse or PlanErrorKinds.Validation or PlanErrorKinds.Unsupported } planning:
                return Refuse(StatusCode.InvalidArgument, planning.Message);

            case ChalkException chalk when chalk.Code is { } code:
                var status = StatusOf(code);
                if (Withheld.Contains(code) || status == StatusCode.Internal)
                {
                    var correlation = Guid.NewGuid();
                    EndpointLog.Withheld(log, code, correlation, failure);
                    return Correlated(
                        status,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"The statement failed with {code}; its detail is in the server's log under correlation id {correlation}."),
                        correlation,
                        code,
                        ChalkSqlStates.Of(code));
                }

                return Coded(status, chalk.Message, code, ChalkSqlStates.Of(code));

            default:
                var id = Guid.NewGuid();
                EndpointLog.Internal(log, id, failure);
                return Correlated(
                    StatusCode.Internal,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"The server failed; its detail is in the server's log under correlation id {id}."),
                    id,
                    code: null,
                    sqlState: null);
        }
    }

    /// <summary>The status for a ChalkQL code, by the class of the SQLSTATE ChalkQL gives it.</summary>
    internal static StatusCode StatusOf(string code)
    {
        if (code == ChalkErrorCodes.PlannerUnavailable)
        {
            return StatusCode.Unavailable;
        }

        var state = ChalkSqlStates.Of(code);
        return state switch
        {
            null => StatusCode.Internal,
            "42501" or "28000" => StatusCode.PermissionDenied,
            "57014" => StatusCode.DeadlineExceeded,
            _ when state.StartsWith("53", StringComparison.Ordinal) => StatusCode.ResourceExhausted,
            _ when state.StartsWith("42", StringComparison.Ordinal)
                || state.StartsWith("22", StringComparison.Ordinal)
                || state.StartsWith("0A", StringComparison.Ordinal)
                || state.StartsWith("54", StringComparison.Ordinal) => StatusCode.InvalidArgument,
            _ => StatusCode.Internal,
        };
    }

    private static RpcException Coded(StatusCode status, string message, string code, string? sqlState)
    {
        var trailers = new Metadata { { CodeTrailer, code } };
        if (sqlState is not null)
        {
            trailers.Add(SqlStateTrailer, sqlState);
        }

        return new RpcException(new Status(status, message), trailers);
    }

    private static RpcException Correlated(StatusCode status, string message, Guid correlation, string? code, string? sqlState)
    {
        var trailers = new Metadata { { CorrelationTrailer, correlation.ToString("D", CultureInfo.InvariantCulture) } };
        if (code is not null)
        {
            trailers.Add(CodeTrailer, code);
        }

        if (sqlState is not null)
        {
            trailers.Add(SqlStateTrailer, sqlState);
        }

        return new RpcException(new Status(status, message), trailers);
    }
}
