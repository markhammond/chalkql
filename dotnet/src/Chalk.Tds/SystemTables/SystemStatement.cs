using System.Text;
using System.Text.RegularExpressions;

namespace Chalk.Tds;

/// <summary>
/// Tells a statement that reads SQL Server's <c>sys</c> tables from one for the host's engine, and gives its text as
/// ChalkQL reads it.
/// </summary>
/// <remarks>
/// <para>
/// It looks at where a statement names a table, and at the calls it makes, and at nothing else. One whose tables are all
/// in <c>sys</c> is the system's, and so is one that reads no table and calls a function of SQL Server's catalog. One that
/// reads both is refused by name, since the two are never read together. Any other is the host's, and is left as it was
/// sent. A mistake here can refuse a statement or send it to the wrong engine, where it finds nothing: the engine for
/// <c>sys</c> holds no row of the host's.
/// </para>
/// <para>
/// Some of what such statements are written with means nothing here, or has another form in ChalkQL. That is changed only
/// in a statement of the system's: a hint on how to lock a table that nobody writes to is left out, and so is the
/// database's collation; a <c>@@</c> value is a call; a column named with a word of SQL's, such as <c>value</c>, is put in
/// brackets. What cannot be read is refused by name.
/// </para>
/// </remarks>
internal sealed partial class SystemStatement
{
    private readonly string _sql;
    private readonly string _database;
    private readonly Func<string, bool> _hostHasFunction;
    private readonly List<Token> _tokens = [];
    private readonly List<(int At, int Length, string Text)> _edits = [];
    private readonly HashSet<string> _named = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<Frame> _frames = new();
    private string? _system;
    private string? _host;
    private string? _refusal;
    private bool _calls;

    private SystemStatement(string sql, string database, Func<string, bool> hostHasFunction)
    {
        _sql = sql;
        _database = database;
        _hostHasFunction = hostHasFunction;
    }

    /// <summary>
    /// The statement as the engine for <c>sys</c> is to run it; null when it is the host's to run.
    /// </summary>
    /// <param name="sql">What the client sent.</param>
    /// <param name="database">The database the connection named, which a table's name may begin with.</param>
    /// <param name="hostHasFunction">Whether the host's catalog has a function of a name, which is then that one.</param>
    public static string? Read(string sql, string database, Func<string, bool> hostHasFunction) =>
        Mentions().IsMatch(sql) ? new SystemStatement(sql, database, hostHasFunction).Read() : null;

    /// <summary>What a statement of the system's has somewhere in it, so that no other is read twice.</summary>
    [GeneratedRegex(
        @"\bsys\b|@@|fn_listextendedproperty|\b(DB|SCHEMA|OBJECT|OBJECT_SCHEMA|TYPE|COL)_(NAME|ID)\b|ORIGINAL_LOGIN|PROPERTY\b|HAS_PERMS_BY_NAME|QUOTENAME",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Mentions();

    private string? Read()
    {
        foreach (Match part in SessionSettings.Parts().Matches(_sql))
        {
            if (Token.Of(part) is { } token)
            {
                _tokens.Add(token);
            }
        }

        if (_tokens.Count == 0 || !(_tokens[0].Is("SELECT") || _tokens[0].Is("WITH") || _tokens[0].Is("(")))
        {
            return null;
        }

        _frames.Push(new Frame { Place = Place.Before });
        for (var i = 0; i < _tokens.Count; i++)
        {
            i = Take(i);
        }

        if (_system is null && (_host is not null || !_calls))
        {
            return null;
        }

        if (_system is not null && _host is not null)
        {
            throw new TdsRefusal($"The statement reads {_system} and {_host}. One that reads the sys tables can read no other here: read them apart.");
        }

        return _refusal is null ? Edited() : throw new TdsRefusal(_refusal);
    }

    private string Edited()
    {
        var text = new StringBuilder(_sql.Length + 64);
        var from = 0;
        foreach (var (at, length, with) in _edits.OrderBy(e => e.At))
        {
            text.Append(_sql, from, at - from).Append(with);
            from = at + length;
        }

        return text.Append(_sql, from, _sql.Length - from).ToString();
    }

    // ------------------------------------------------------------------ reading

    /// <summary>Where in a query the reading is, for one level of brackets.</summary>
    private enum Place
    {
        /// <summary>At the start, or in an expression: a SELECT here begins a query.</summary>
        Before,

        /// <summary>After WITH, where a query is named.</summary>
        Named,

        /// <summary>After such a name, until the query it names has been read.</summary>
        Naming,

        /// <summary>In what a query selects.</summary>
        Selected,

        /// <summary>Where a table is to come.</summary>
        Table,

        /// <summary>Among the tables, after one.</summary>
        Tables,

        /// <summary>After the tables.</summary>
        After,
    }

    private sealed class Frame
    {
        public Place Place { get; set; }

        /// <summary>The word before the bracket: a function's name, when it is one.</summary>
        public string? Function { get; init; }

        /// <summary>Whether a selected column begins here.</summary>
        public bool Begins { get; set; }
    }

    /// <summary>Takes the token at <paramref name="i"/>, and gives the last one it took.</summary>
    private int Take(int i)
    {
        var token = _tokens[i];
        var frame = _frames.Peek();
        var begins = frame.Begins;
        frame.Begins = false;

        if (frame.Place == Place.Table)
        {
            return TakeTable(i, frame);
        }

        switch (token.Text)
        {
            case "(":
                if (frame.Place == Place.Tables && HintEnd(i) is { } hinted)
                {
                    // An older form of the same, without WITH.
                    Blank(i, hinted);
                    return hinted;
                }

                _frames.Push(new Frame { Place = Place.Before, Function = i > 0 && _tokens[i - 1].Kind == TokenKind.Word ? _tokens[i - 1].Text : null });
                frame.Begins = begins && i > 0 && _tokens[i - 1].Is("TOP");
                return i;

            case ")":
                if (_frames.Count > 1)
                {
                    _frames.Pop();
                }

                return i;

            case ";":
                frame.Place = Place.Before;
                return i;

            case ",":
                frame.Place = frame.Place switch { Place.Tables => Place.Table, Place.Naming => Place.Named, var same => same };
                frame.Begins = frame.Place == Place.Selected;
                return i;
        }

        if (frame.Place == Place.Named)
        {
            _named.Add(token.Name);
            frame.Place = Place.Naming;
            return i;
        }

        if (begins && i + 1 < _tokens.Count && _tokens[i + 1].Is("=") && token.Kind != TokenKind.Mark)
        {
            _refusal ??= $"SELECT {token.Text} = names a column in a way ChalkQL does not read. Write the expression first: SELECT ... AS {token.Text}.";
        }

        if (token.Kind != TokenKind.Word)
        {
            return i;
        }

        frame.Begins = begins && (token.Is("DISTINCT") || token.Is("ALL") || token.Is("TOP") || (i > 0 && _tokens[i - 1].Is("TOP")));
        switch (token.Text.ToUpperInvariant())
        {
            case "SELECT" when frame.Place is Place.Before or Place.Naming:
                frame.Place = Place.Selected;
                frame.Begins = true;
                return i;

            case "WITH" when frame.Place == Place.Before && (i == 0 || _tokens[i - 1].Is("(") || _tokens[i - 1].Is(";")):
                frame.Place = Place.Named;
                return i;

            case "WITH" when frame.Place == Place.Tables && HintEnd(i + 1) is { } hinted:
                Blank(i, hinted);
                return hinted;

            // IS DISTINCT FROM compares two values.
            case "FROM" when frame.Place == Place.Selected && !_tokens[i - 1].Is("DISTINCT"):
            case "JOIN" or "APPLY" when frame.Place == Place.Tables:
                frame.Place = Place.Table;
                return i;

            case "WHERE" or "GROUP" or "HAVING" or "ORDER" or "OFFSET" or "FETCH" or "WINDOW" or "OPTION" when frame.Place == Place.Tables:
                frame.Place = Place.After;
                return i;

            case "UNION" or "EXCEPT" or "INTERSECT" when frame.Place is Place.Selected or Place.Tables or Place.After:
                frame.Place = Place.Before;
                return i;

            case "FOR" when i + 1 < _tokens.Count && (_tokens[i + 1].Is("XML") || _tokens[i + 1].Is("JSON")):
                _refusal ??= $"FOR {_tokens[i + 1].Text.ToUpperInvariant()} is not something this server has: a statement gives rows, and not a document.";
                return i;

            case "COLLATE" when i + 1 < _tokens.Count:
                return TakeCollation(i);
        }

        if (frame.Function?.ToUpperInvariant() is "CAST" or "TRY_CAST" or "CONVERT" or "TRY_CONVERT" && TypeAt(i) is { } typed)
        {
            return typed;
        }

        TakeWord(i);
        return i;
    }

    /// <summary>
    /// Takes the type a value is converted to, where that is one SQL Server's catalog is read with and ChalkQL writes
    /// another way: text of a national character set, which all its text is, with no length for <c>max</c>; a name; a
    /// <c>bit</c>; and a <c>tinyint</c>, which has no sign. Gives the last token it took; null for any other type, which is ChalkQL's to read.
    /// </summary>
    private int? TypeAt(int i)
    {
        // CAST(value AS type), and CONVERT(type, value).
        if (i == 0 || !(_tokens[i - 1].Is("AS") || (_tokens[i - 1].Is("(") && i > 1 && (_tokens[i - 2].Is("CONVERT") || _tokens[i - 2].Is("TRY_CONVERT")))))
        {
            return null;
        }

        var written = _tokens[i].Text.ToUpperInvariant() switch
        {
            "NVARCHAR" or "VARCHAR" => "VARCHAR",
            "NCHAR" => "CHAR",
            "SYSNAME" => "VARCHAR(128)",
            "BIT" => "BOOLEAN",
            "TINYINT" => "DECIMAL(3, 0)",
            _ => null,
        };
        if (written is null)
        {
            return null;
        }

        Edit(_tokens[i], written);
        if (i + 3 < _tokens.Count && _tokens[i + 1].Is("(") && _tokens[i + 2].Is("MAX") && _tokens[i + 3].Is(")"))
        {
            Blank(i + 1, i + 3);
            return i + 3;
        }

        return i;
    }

    /// <summary>A word in an expression: a call, a <c>@@</c> value, or a column.</summary>
    private void TakeWord(int i)
    {
        var token = _tokens[i];
        var after = i > 0 ? _tokens[i - 1] : default;
        var followed = i + 1 < _tokens.Count ? _tokens[i + 1] : default;
        if (token.Text.StartsWith("@@", StringComparison.Ordinal))
        {
            _calls = true;
            if (SystemFunctions.GlobalNamed(token.Text) is { } known)
            {
                Edit(token, $"[sys].[{known}]()");
            }
            else
            {
                _refusal ??= $"{token.Text} is not a value this server has.";
            }
        }
        else if (followed.Is("("))
        {
            // Written alone or as one of sys's own. A function of another schema is the host's.
            var schema = after.Is(".") && i > 1 ? _tokens[i - 2] : default;
            var system = SystemFunctions.Has(token.Text) && (after.Is(".") ? schema.Name.Equals("sys", StringComparison.OrdinalIgnoreCase) : !_hostHasFunction(token.Text));
            if (system)
            {
                _calls = true;
            }
            else if (after.Is(".") && schema.Name.Equals("sys", StringComparison.OrdinalIgnoreCase))
            {
                _calls = true;
                _refusal ??= $"sys.{token.Text} is not one of the sys functions this server has.";
            }
        }
        else if (Reserved.Contains(token.Text) && (after.Is(".") || BeforeAValue(after)))
        {
            Edit(token, $"[{token.Text}]");
        }
    }

    /// <summary>The columns of <c>sys</c> tables whose names are words of SQL's own, which ChalkQL reads as a name only in brackets.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "value", "precision", "rows", "first", "offset", "language",
    };

    /// <summary>
    /// Whether a value, and so a column, comes after this token. It tells <c>SELECT rows</c> from <c>OFFSET 5 ROWS</c>,
    /// and <c>AS value</c>, which names one, from <c>NEXT VALUE FOR</c>.
    /// </summary>
    private static bool BeforeAValue(Token token) => token.Kind == TokenKind.Mark
        ? token.Text is not ")"
        : token.Kind == TokenKind.Word && token.Text.ToUpperInvariant()
            is "SELECT" or "DISTINCT" or "ALL" or "AS" or "AND" or "OR" or "NOT" or "ON" or "WHERE" or "HAVING" or "BY" or "CASE" or "WHEN" or "THEN"
                or "ELSE" or "IN" or "LIKE" or "BETWEEN" or "IS";

    /// <summary>
    /// The database's collation says that a text is compared as the database compares it, and here every text is.
    /// Another collation would compare it otherwise, which nothing here does.
    /// </summary>
    private int TakeCollation(int i)
    {
        var named = _tokens[i + 1];
        if (named.Is("DATABASE_DEFAULT") || named.Is("CATALOG_DEFAULT"))
        {
            Blank(i, i + 1);
        }
        else
        {
            _refusal ??= $"COLLATE {named.Text} is not a collation this server has. It has one, which COLLATE DATABASE_DEFAULT names.";
        }

        return i + 1;
    }

    // ------------------------------------------------------------------ tables

    /// <summary>Takes a table where one is to come: a name, a call, or a bracket with a query or more tables in it.</summary>
    private int TakeTable(int i, Frame frame)
    {
        var token = _tokens[i];
        if (token.Is("("))
        {
            frame.Place = Place.Tables;
            var query = i + 1 < _tokens.Count && (_tokens[i + 1].Is("SELECT") || _tokens[i + 1].Is("WITH") || _tokens[i + 1].Is("VALUES"));
            _frames.Push(new Frame { Place = query ? Place.Before : Place.Table });
            return i;
        }

        if (token.Is("LATERAL"))
        {
            return i;
        }

        if (token.Is(":"))
        {
            // Two of these stand before a function of the system's, as older statements write one.
            Edit(token, " ");
            return i;
        }

        frame.Place = Place.Tables;
        if (token.Kind == TokenKind.Mark || (token.Is("UNNEST") && i + 1 < _tokens.Count && _tokens[i + 1].Is("(")))
        {
            return i;
        }

        var parts = new List<string> { token.Name };
        var last = i;
        while (last + 1 < _tokens.Count && _tokens[last + 1].Is("."))
        {
            last++;
            if (last + 1 < _tokens.Count && _tokens[last + 1].Kind != TokenKind.Mark)
            {
                parts.Add(_tokens[++last].Name);
            }
            else
            {
                // A part left out, as the schema is in db..table.
                parts.Add(string.Empty);
            }
        }

        var written = string.Join('.', parts);
        var inSystem = parts.Count > 1 && parts[^2].Equals("sys", StringComparison.OrdinalIgnoreCase);
        if (last + 1 < _tokens.Count && _tokens[last + 1].Is("(") && HintEnd(last + 1) is null)
        {
            TakeTableCall(i, last, parts, inSystem, written);
        }
        else if (!inSystem)
        {
            if (parts.Count > 1 || !_named.Contains(parts[0]))
            {
                _host ??= written;
            }
        }
        else
        {
            var name = parts[^1];
            _system ??= $"sys.{name}";
            if (parts.Count > 2 && (parts.Count > 3 || !parts[0].Equals(_database, StringComparison.OrdinalIgnoreCase)))
            {
                _refusal ??= $"{written} is in another database, and this server has one: {_database}.";
            }
            else if (SystemTables.Named(name) is null)
            {
                _refusal ??= $"sys.{name} is not one of the sys tables this server has. sys.system_views lists those it has.";
            }
        }

        return last;
    }

    /// <summary>
    /// A function that gives rows, called where a table stands. SQL Server's own one that is here is a query on the table
    /// its rows are in, so that an argument can be a parameter, or a column of a table before it.
    /// </summary>
    private void TakeTableCall(int first, int last, List<string> parts, bool inSystem, string written)
    {
        var name = parts[^1];
        if (!name.Equals(SystemFunctions.ListExtendedProperty, StringComparison.OrdinalIgnoreCase) || (parts.Count > 1 && !inSystem) || parts.Count > 2
            || (parts.Count == 1 && _hostHasFunction(name)))
        {
            if (inSystem)
            {
                _system ??= written;
                _refusal ??= $"{written} is not one of the sys functions this server has.";
            }
            else
            {
                _host ??= written;
            }

            return;
        }

        _system ??= name;
        var arguments = Arguments(last + 1, out var close);
        if (close < 0 || arguments.Count != SystemFunctions.ListExtendedPropertyArguments)
        {
            _refusal ??= $"{name} takes {SystemFunctions.ListExtendedPropertyArguments} arguments, and default stands for one left out.";
            return;
        }

        _edits.Add((_tokens[first].At, _tokens[last].End - _tokens[first].At, SystemFunctions.PropertiesWhere));
        foreach (var (from, to) in arguments)
        {
            if (from == to && (_tokens[from].Is("default") || _tokens[from].Is("NULL")))
            {
                Edit(_tokens[from], "CAST(NULL AS VARCHAR)");
            }
        }

        _edits.Add((_tokens[close].At, 0, SystemFunctions.PropertiesOf));
        _edits.Add((_tokens[close].End, 0, ")"));
    }

    /// <summary>A call's arguments, each as its first and last token, and the bracket that closes it; -1 when none does.</summary>
    private List<(int From, int To)> Arguments(int open, out int close)
    {
        var arguments = new List<(int, int)>();
        var depth = 0;
        var from = open + 1;
        for (var i = open; i < _tokens.Count; i++)
        {
            depth += _tokens[i].Text switch { "(" => 1, ")" => -1, _ => 0 };
            if (depth == 0 || (depth == 1 && _tokens[i].Is(",")))
            {
                if (i > from)
                {
                    arguments.Add((from, i - 1));
                }

                from = i + 1;
            }

            if (depth == 0)
            {
                close = i;
                return arguments;
            }
        }

        close = -1;
        return arguments;
    }

    /// <summary>
    /// Where a list of hints that begins at <paramref name="open"/> ends, when each of them is about waiting for a lock:
    /// nothing here takes one. Null when it is no such list, and ChalkQL then refuses what it does not know.
    /// </summary>
    private int? HintEnd(int open)
    {
        if (open >= _tokens.Count || !_tokens[open].Is("("))
        {
            return null;
        }

        for (var i = open + 1; i + 1 < _tokens.Count; i += 2)
        {
            if (!(_tokens[i].Is("NOLOCK") || _tokens[i].Is("NOWAIT") || _tokens[i].Is("READUNCOMMITTED")))
            {
                return null;
            }

            if (_tokens[i + 1].Is(")"))
            {
                return i + 1;
            }

            if (!_tokens[i + 1].Is(","))
            {
                return null;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ the text

    private void Edit(Token token, string with) => _edits.Add((token.At, token.Text.Length, with));

    /// <summary>Leaves out what is between two tokens, and keeps every other place in the text where it was.</summary>
    private void Blank(int from, int to)
    {
        var at = _tokens[from].At;
        var length = _tokens[to].End - at;
        _edits.Add((at, length, string.Concat(_sql.AsSpan(at, length).ToString().Select(c => char.IsWhiteSpace(c) ? c : ' '))));
    }

    private enum TokenKind
    {
        /// <summary>A mark, such as a bracket or a comma, or nothing at all.</summary>
        Mark,

        /// <summary>A word, a number or a parameter.</summary>
        Word,

        /// <summary>A name in brackets or double quotes.</summary>
        Quoted,

        /// <summary>A text in single quotes.</summary>
        Text,
    }

    /// <summary>One word, name, text or mark of a statement, and where it is. Comments and spaces are none.</summary>
    private readonly record struct Token(int At, string Text, TokenKind Kind)
    {
        public int End => At + Text.Length;

        /// <summary>What it names, without its brackets or quotes.</summary>
        public string Name => Kind != TokenKind.Quoted ? Text ?? string.Empty
            : Text[0] == '[' ? Text[1..^1].Replace("]]", "]", StringComparison.Ordinal)
            : Text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);

        public bool Is(string word) => Kind is TokenKind.Mark or TokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

        public static Token? Of(Match part)
        {
            var text = part.Value;
            return char.IsWhiteSpace(text[0]) || text.StartsWith("--", StringComparison.Ordinal) || (text.Length > 1 && text.StartsWith("/*", StringComparison.Ordinal))
                ? null
                : new Token(part.Index, text, text.Length > 1 && text[0] is '[' or '"' && text.Length > 1 ? TokenKind.Quoted
                    : text.Length > 1 && text[0] == '\'' ? TokenKind.Text
                    : char.IsLetterOrDigit(text[0]) || text[0] is '_' or '@' or '#' or '$' ? TokenKind.Word
                    : TokenKind.Mark);
        }
    }
}
