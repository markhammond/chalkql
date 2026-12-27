using System.Globalization;

namespace Chalk.Tds;

/// <summary>One value of a procedure call, by the parameter's name or, without one, by its place.</summary>
internal readonly record struct ProcedureArgument(string? Name, object? Value);

/// <summary>
/// A call of a procedure written as a statement: <c>EXEC sp_tables @P0, @table_owner = N'main'</c>. Each value is
/// a constant or one of the statement's parameters, which is all a client's driver writes.
/// </summary>
/// <param name="Name">The procedure's name, without brackets or the schema <c>sys</c>.</param>
/// <param name="Arguments">Its values, in the order written.</param>
internal sealed record ProcedureCall(string Name, IReadOnlyList<ProcedureArgument> Arguments)
{
    private const string OnlySo =
        "This server runs EXEC for the procedures of SQL Server's that say what there is, one to a statement, with "
        + "constants or parameters for their values.";

    /// <summary>
    /// The call that <paramref name="sql"/> is; null when it is some other statement. A statement that begins as
    /// a call and does not go on as one is refused: there is nothing else it could be.
    /// </summary>
    public static ProcedureCall? Read(string sql, IReadOnlyList<TdsParameter> values)
    {
        var at = 0;
        var first = Next(sql, ref at);
        var said = first.Kind == TokenKind.Word
            && (first.Text.Equals("EXEC", StringComparison.OrdinalIgnoreCase) || first.Text.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase));
        if (!said && !(first.Kind == TokenKind.Word && first.Text.StartsWith("sp_", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (said)
        {
            first = Next(sql, ref at);
        }

        var name = first.Kind is TokenKind.Word or TokenKind.Quoted ? first.Text : throw new TdsRefusal(OnlySo);
        var token = Next(sql, ref at);
        if (token is { Kind: TokenKind.Mark, Text: "." } && name.Equals("sys", StringComparison.OrdinalIgnoreCase))
        {
            first = Next(sql, ref at);
            name = first.Kind is TokenKind.Word or TokenKind.Quoted ? first.Text : throw new TdsRefusal(OnlySo);
            token = Next(sql, ref at);
        }

        var arguments = new List<ProcedureArgument>();
        while (token.Kind != TokenKind.End && token is not { Kind: TokenKind.Mark, Text: ";" })
        {
            if (arguments.Count > 0)
            {
                token = token is { Kind: TokenKind.Mark, Text: "," } ? Next(sql, ref at) : throw new TdsRefusal(OnlySo);
            }

            string? parameter = null;
            var then = at;
            if (token.Kind == TokenKind.Parameter && Next(sql, ref then) is { Kind: TokenKind.Mark, Text: "=" })
            {
                parameter = token.Text;
                at = then;
                token = Next(sql, ref at);
            }

            arguments.Add(new ProcedureArgument(parameter, Value(token, values)));
            token = Next(sql, ref at);
        }

        return token.Kind == TokenKind.End || Next(sql, ref at).Kind == TokenKind.End
            ? new ProcedureCall(name, arguments)
            : throw new TdsRefusal(OnlySo);
    }

    /// <summary>A procedure's name as a client gives it in a call of its own, without brackets or the schema <c>sys</c>.</summary>
    public static string NameOf(string given)
    {
        var name = given.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);
        return name.StartsWith("sys.", StringComparison.OrdinalIgnoreCase) ? name[4..] : name;
    }

    private static object? Value(Token token, IReadOnlyList<TdsParameter> values) => token.Kind switch
    {
        TokenKind.Text => token.Text,
        TokenKind.Number when int.TryParse(token.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
        TokenKind.Word when token.Text.Equals("NULL", StringComparison.OrdinalIgnoreCase) => null,
        TokenKind.Parameter => values.FirstOrDefault(v => v.Name.Equals(token.Text, StringComparison.OrdinalIgnoreCase)) is { } value
            ? value.Value
            : throw new TdsRefusal($"The statement uses the parameter {token.Text} and is given no value for it."),
        _ => throw new TdsRefusal(OnlySo),
    };

    private enum TokenKind
    {
        End,
        Word,
        Quoted,
        Parameter,
        Text,
        Number,
        Mark,
    }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static Token Next(string sql, ref int at)
    {
        while (at < sql.Length && char.IsWhiteSpace(sql[at]))
        {
            at++;
        }

        if (at == sql.Length)
        {
            return new Token(TokenKind.End, string.Empty);
        }

        var from = at;
        var c = sql[at];
        if (c is 'N' or 'n' && at + 1 < sql.Length && sql[at + 1] == '\'')
        {
            at++;
            return Closed(sql, ref at, '\'', TokenKind.Text);
        }

        if (c == '\'')
        {
            return Closed(sql, ref at, '\'', TokenKind.Text);
        }

        if (c == '[')
        {
            return Closed(sql, ref at, ']', TokenKind.Quoted);
        }

        if (c == '@' || c == '_' || char.IsAsciiLetter(c))
        {
            at++;
            while (at < sql.Length && (char.IsAsciiLetterOrDigit(sql[at]) || sql[at] is '_' or '@' or '$' or '#'))
            {
                at++;
            }

            return new Token(c == '@' ? TokenKind.Parameter : TokenKind.Word, sql[from..at]);
        }

        if (char.IsAsciiDigit(c) || c == '-')
        {
            at++;
            while (at < sql.Length && char.IsAsciiDigit(sql[at]))
            {
                at++;
            }

            return new Token(TokenKind.Number, sql[from..at]);
        }

        at++;
        return new Token(TokenKind.Mark, c.ToString());
    }

    /// <summary>What stands between the mark at <paramref name="at"/> and <paramref name="close"/>, which is written twice to mean itself.</summary>
    private static Token Closed(string sql, ref int at, char close, TokenKind kind)
    {
        var text = new System.Text.StringBuilder();
        for (at++; at < sql.Length; at++)
        {
            if (sql[at] == close)
            {
                if (at + 1 == sql.Length || sql[at + 1] != close)
                {
                    at++;
                    return new Token(kind, text.ToString());
                }

                at++;
            }

            text.Append(sql[at]);
        }

        throw new TdsRefusal(OnlySo);
    }
}
