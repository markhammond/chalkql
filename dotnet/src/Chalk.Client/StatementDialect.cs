namespace Chalk.Client;

/// <summary>
/// Whose SQL a statement's text is written in: how its names are quoted, and the forms its grammar has
/// beyond ChalkQL's. It says how the statement is read and nothing else: an access policy's expressions
/// are ChalkQL's SQL whatever a statement is written in.
/// </summary>
/// <remarks>
/// Set by an endpoint that speaks another database's protocol, for the statements its clients write. The
/// text is read twice, here for its parameters and by the planner's parser, and both must end a name and a
/// literal at the same character: so both are told.
/// </remarks>
internal enum StatementDialect
{
    /// <summary>ChalkQL's own: double quotes quote a name.</summary>
    ChalkQL,

    /// <summary>SQL Server's: square brackets quote a name, and <c>SELECT TOP n</c> limits rows.</summary>
    SqlServer,
}
