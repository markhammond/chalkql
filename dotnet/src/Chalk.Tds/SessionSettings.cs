using System.Globalization;

namespace Chalk.Tds;

/// <summary>
/// What a client has set for its connection, with statements such as <c>SET ROWCOUNT 10</c>, which
/// <see cref="Read"/> tells from the statements that ChalkQL runs.
/// </summary>
/// <remarks>
/// <para>
/// A setting is kept, or it says what is so already, or it is refused by name: a client told yes would go on as
/// if it were kept. Those here are the ones Microsoft's JDBC driver was recorded sending for what a program asks
/// of a connection.
/// </para>
/// <para>
/// Two are taken and not applied, since neither changes which rows a program is given. <c>TEXTSIZE</c> would cut
/// long values, and they are sent whole. <c>LOCK_TIMEOUT</c> is how long to wait for a lock, and ChalkQL takes
/// none: how long a database under it waits is for the host's connection pool to say. The driver sends that one
/// as it connects, so refusing it would refuse the connection.
/// </para>
/// <para>
/// Nothing changes data, so there is never a transaction to commit or roll back, and a client may turn
/// <c>IMPLICIT_TRANSACTIONS</c> on, end what it takes for a transaction, and turn it off again. Each statement
/// reads the tables as they stand when it starts, and the next may see other rows. SQL Server's own isolation
/// level, <c>READ COMMITTED</c>, promises no more than that. A level that does promise more is refused.
/// </para>
/// </remarks>
internal sealed record SessionSettings
{
    /// <summary>The most rows a statement gives, as <c>SET ROWCOUNT</c> says; null for every row.</summary>
    public int? RowLimit { get; private init; }

    /// <summary>What a statement leaves the connection with: its settings, and what was done, as the log has it.</summary>
    public readonly record struct Change(SessionSettings Settings, string Name);

    /// <summary>
    /// The connection's settings after <paramref name="sql"/>, when that is what it is about; null when it is a
    /// statement to run. A setting this server cannot keep to is refused, and leaves the others as they were.
    /// </summary>
    public Change? Read(string sql, string database)
    {
        var text = sql.AsSpan().TrimStart();
        if (!Begins(text, "SET") && !Begins(text, "IF") && !Begins(text, "USE"))
        {
            return null;
        }

        var words = Recordings.Form(sql).TrimEnd(';', ' ').ToUpperInvariant().Split(' ');
        return words switch
        {
            ["SET", "ROWCOUNT", var rows] => new(this with { RowLimit = Limit(rows) }, "set rowcount"),
            ["SET", "IMPLICIT_TRANSACTIONS", "ON"] => new(this, "set implicit_transactions on"),
            ["SET", "IMPLICIT_TRANSACTIONS", "OFF"] => new(this, "set implicit_transactions off"),
            ["SET", "IMPLICIT_TRANSACTIONS", "OFF", .. var then] when Ends(then) => new(this, "set implicit_transactions off"),
            ["IF", ..] when Ends(words) => new(this, "end of a transaction"),
            ["IF", ..] when words.Contains("SAVE") && words.Any(w => w is "TRAN" or "TRANSACTION") => throw new TdsRefusal(
                "Savepoints are not supported: ChalkQL has no statements that change data, so there is nothing to go back to."),
            ["SET", "TRANSACTION", "ISOLATION", "LEVEL", "READ", "COMMITTED" or "UNCOMMITTED"] => new(this, "set transaction isolation level"),
            ["SET", "TRANSACTION", "ISOLATION", "LEVEL", .. var level] => throw new TdsRefusal(
                $"The isolation level {Named(level)} is not supported: each statement reads the tables as they stand when it starts, so two "
                + "may see different rows. Use READ COMMITTED."),
            // There are no cursors to close or to keep open: a client is sent every row.
            ["SET", "CURSOR_CLOSE_ON_COMMIT", "ON" or "OFF"] => new(this, "set cursor_close_on_commit"),
            ["SET", "QUOTED_IDENTIFIER", "ON"] => new(this, "set quoted_identifier on"),
            ["SET", "QUOTED_IDENTIFIER", "OFF"] => throw new TdsRefusal(
                "QUOTED_IDENTIFIER cannot be turned off: a name may be written in double quotes, and text only in single ones."),
            ["SET", "CONCAT_NULL_YIELDS_NULL", "ON"] => new(this, "set concat_null_yields_null on"),
            ["SET", "CONCAT_NULL_YIELDS_NULL", "OFF"] => throw new TdsRefusal(
                "CONCAT_NULL_YIELDS_NULL cannot be turned off: text joined to NULL with + is NULL."),
            ["SET", "TEXTSIZE", var bytes] when IsLimit(bytes) => new(this, "set textsize, not applied"),
            ["SET", "LOCK_TIMEOUT", var milliseconds] when IsLimit(milliseconds) => new(this, "set lock_timeout, not applied"),
            ["SET", .. var other] => throw new TdsRefusal(
                $"SET {Named(other[..Math.Min(1, other.Length)])} is not one this server takes, or not as it is written here. A statement sets one "
                + "thing, and nothing was changed."),
            ["USE", _, ..] => Same(text["USE".Length..].Trim().TrimEnd("; \t\r\n").ToString(), database)
                ? new(this, "use")
                : throw new TdsRefusal($"This server has one database, {database}. USE names that one, in a statement of its own."),
            _ => null,
        };
    }

    private static bool Begins(ReadOnlySpan<char> text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase) && text.Length > word.Length && char.IsWhiteSpace(text[word.Length]);

    /// <summary>A number of rows, where 0 is every row.</summary>
    private static int? Limit(string rows) =>
        int.TryParse(rows, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            ? limit == 0 ? null : limit
            : throw new TdsRefusal("ROWCOUNT takes a whole number of rows, up to 2147483647, or 0 for every row.");

    /// <summary>A whole number, or -1 for no limit.</summary>
    private static bool IsLimit(string number) =>
        int.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var limit) && limit >= -1;

    /// <summary>Whether this is how a client ends a transaction only if it has one, which here it never has.</summary>
    private static bool Ends(string[] words) => words is ["IF", "@@TRANCOUNT", ">", "0", "COMMIT" or "ROLLBACK", "TRAN"];

    private static bool Same(string written, string database) =>
        written.Equals(database, StringComparison.OrdinalIgnoreCase)
        || written.Equals("[" + database.Replace("]", "]]", StringComparison.Ordinal) + "]", StringComparison.OrdinalIgnoreCase);

    /// <summary>A setting's name as a refusal may repeat it: words, and no value a person may have written among them.</summary>
    private static string Named(string[] words)
    {
        var named = string.Join(' ', words.TakeWhile(w => w.All(c => char.IsAsciiLetter(c) || c == '_')).Take(3));
        return named.Length is > 0 and <= 60 ? named : "…";
    }
}
