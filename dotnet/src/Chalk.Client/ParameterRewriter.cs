using System.Globalization;
using System.Text;

namespace Chalk.Client;

/// <summary>Which parameter syntax a statement uses. Styles never mix within one statement (D27).</summary>
public enum ParameterStyle
{
    /// <summary>No parameters.</summary>
    None,

    /// <summary><c>?</c> — each occurrence is its own parameter.</summary>
    Positional,

    /// <summary><c>$1 $2 …</c> — 1-based, an ordinal may recur.</summary>
    Ordinal,

    /// <summary><c>@name</c> — the .NET convention; case-insensitive, may recur.</summary>
    Named,
}

/// <summary>
/// One logical parameter after the rewrite. A <c>$1</c> or <c>@name</c> that appears three times is
/// one descriptor with three occurrences, bound once.
/// </summary>
public sealed class ParameterDescriptor
{
    /// <summary>The name, for the <c>@name</c> style; null otherwise.</summary>
    public string? Name { get; init; }

    /// <summary>1-based position: the ordinal for <c>$n</c>, otherwise the order of first appearance.</summary>
    public required int Ordinal { get; init; }

    /// <summary>Indexes into the rewritten statement's placeholder list.</summary>
    public required IReadOnlyList<int> Occurrences { get; init; }

    /// <summary>
    /// True when every occurrence directly follows <c>IN</c> or <c>NOT IN</c>, or is only tested by
    /// <c>IS [NOT] NULL</c>, and one does follow <c>IN</c>, so a list may be bound to it and expanded
    /// (D29, F452). Binding a list anywhere else is an error naming the parameter.
    /// </summary>
    public required bool AcceptsList { get; init; }

    /// <summary>
    /// True when a list may be bound and the statement asks whether one was, as in <c>@ids IS NULL OR id
    /// IN @ids</c>: NULL leaves the filter out, and is a shape of its own (F452).
    /// </summary>
    internal bool OptionalList { get; init; }

    /// <summary>
    /// True for one value the statement asks whether it was given, and also uses, as in <c>@id IS NULL OR
    /// id = @id</c>: a run with NULL and a run with a value each have a plan with the test answered (F492).
    /// </summary>
    internal bool OptionalValue { get; init; }

    /// <summary>
    /// The type the planner inferred for this parameter — the element type when
    /// <see cref="AcceptsList"/>. Set once the statement has been planned.
    /// </summary>
    public Chalk.Catalog.ChalkType Type { get; internal set; }

    /// <summary>The parameter as the statement writes it, so an error message can be searched for.</summary>
    public override string ToString() =>
        Name is null ? "$" + Ordinal.ToString(CultureInfo.InvariantCulture) : "@" + Name;

    private string? _subject;

    /// <summary>
    /// What a refusal to bind a value calls this parameter, <c>Parameter @amount</c>: made once for the
    /// statement, not at every execution or update that binds it (F244).
    /// </summary>
    internal string Subject => _subject ??= $"Parameter {this}";
}

/// <summary>Which value a rendered <c>?</c> takes.</summary>
/// <param name="ParameterIndex">Index into the statement's logical parameters.</param>
/// <param name="ElementIndex">
/// The element of a bound list, or <see cref="Scalar"/> for a scalar, or <see cref="EmptyListNull"/>
/// for the NULL placeholder that stands in for an empty <c>IN</c> list.
/// </param>
internal readonly record struct PlaceholderSlot(int ParameterIndex, int ElementIndex)
{
    public const int Scalar = -1;
    public const int EmptyListNull = -2;

    /// <summary>The shape of an optional list that is NULL: no list at all, where an empty one has no elements.</summary>
    public const int NoList = -3;

    /// <summary>The shape of an optional value that is NULL, with every test for it answered (F492).</summary>
    public const int NoValue = -4;

    /// <summary>The shape of an optional value that is not NULL, with every test for it answered (F492).</summary>
    public const int SomeValue = -5;
}

/// <summary>The SQL to send, and what each of its <c>?</c> placeholders takes.</summary>
/// <param name="Sql">The SQL.</param>
/// <param name="Slots">The parameter, and the element of it, each <c>?</c> takes.</param>
/// <param name="Answered">Whether a test of an optional value is answered in it (F492).</param>
internal sealed record RenderedStatement(string Sql, IReadOnlyList<PlaceholderSlot> Slots, bool Answered = false);

/// <summary>
/// Calcite's parser knows only positional <c>?</c> (V13), so the three syntaxes a host may write are
/// a client-side rewrite (D27), and a list bound to an <c>IN</c> parameter is expanded here rather
/// than in the planner (D29). A pure function over the statement text: no catalog, no planner.
///
/// <para>
/// It tokenizes just enough SQL to know what is *not* a parameter — <c>'…'</c> string literals with
/// <c>''</c> escapes, <c>"…"</c> quoted identifiers, <c>--</c> line comments and <c>/* */</c> block
/// comments — and scans everything else for <c>?</c>, <c>$n</c> and <c>@name</c>. In SQL Server's
/// dialect a name is quoted by <c>[…]</c>, with <c>]]</c> for a bracket inside it.
/// </para>
/// </summary>
internal sealed class ParameterRewriter
{
    private readonly List<Segment> _segments = [];
    private readonly List<Occurrence> _occurrences = [];

    private ParameterRewriter(ParameterStyle style, IReadOnlyList<ParameterDescriptor> parameters)
    {
        Style = style;
        Parameters = parameters;
    }

    public ParameterStyle Style { get; }

    public IReadOnlyList<ParameterDescriptor> Parameters { get; }

    /// <summary>How many <c>?</c> the planner sees in the one-element shape.</summary>
    public int OccurrenceCount => _occurrences.Count;

    /// <summary>
    /// Which <c>?</c> of <paramref name="sql"/>, a statement with positional placeholders such as a
    /// rendered one, stands at 1-based <paramref name="line"/> and <paramref name="column"/>, counting
    /// from 0; or -1 when none does. A planner reports a position in the statement it was sent.
    /// </summary>
    public static int PlaceholderAt(string sql, int line, int column, StatementDialect dialect = StatementDialect.ChalkQL) =>
        PlaceholderWithin(sql, new SqlPosition(line, column, line, column), dialect);

    /// <summary>
    /// As <see cref="PlaceholderAt"/>, for the one <c>?</c> anywhere in <paramref name="span"/>; or -1
    /// when none stands there, or more than one does.
    /// </summary>
    public static int PlaceholderWithin(string sql, SqlPosition span, StatementDialect dialect = StatementDialect.ChalkQL)
    {
        var first = OffsetOf(sql, span.Line, span.Column);
        var last = OffsetOf(sql, span.EndLine, span.EndColumn);
        if (first < 0)
        {
            return -1;
        }

        var found = -1;
        var position = 0;
        foreach (var segment in Parse(sql, dialect)._segments)
        {
            if (segment.Occurrence < 0)
            {
                position += segment.Text.Length;
                continue;
            }

            if (position >= first && position <= last)
            {
                if (found >= 0)
                {
                    return -1;
                }

                found = segment.Occurrence;
            }

            position++;
        }

        return found;
    }

    /// <summary>Where 1-based <paramref name="line"/> and <paramref name="column"/> are in <paramref name="sql"/>, or -1.</summary>
    private static int OffsetOf(string sql, int line, int column)
    {
        var offset = 0;
        for (var at = 1; at < line && offset >= 0; at++)
        {
            offset = sql.IndexOf('\n', offset);
            offset = offset < 0 ? -1 : offset + 1;
        }

        return offset < 0 || column < 1 ? -1 : offset + column - 1;
    }

    /// <summary>
    /// As <see cref="PlaceholderAt(string, int, int, StatementDialect)"/>, or the <c>?</c> that directly follows what
    /// <paramref name="at"/> spans: a parser stops at <c>IN ?</c> on the <c>IN</c>.
    /// </summary>
    public static int PlaceholderAt(string sql, SqlPosition at, StatementDialect dialect = StatementDialect.ChalkQL)
    {
        var placeholder = PlaceholderAt(sql, at.Line, at.Column, dialect);
        if (placeholder >= 0 || at.EndLine < 1 || sql.Split('\n').ElementAtOrDefault(at.EndLine - 1) is not { } line)
        {
            return placeholder;
        }

        var next = at.EndColumn;
        while (next < line.Length && char.IsWhiteSpace(line[next]))
        {
            next++;
        }

        return PlaceholderAt(sql, at.EndLine, next + 1, dialect);
    }

    /// <summary>Whether a parameter directly follows <c>IN</c> or <c>NOT IN</c> anywhere, a list's place.</summary>
    public bool FollowsIn(int parameter) => _occurrences.Exists(o => o.ParameterIndex == parameter && o.FollowsIn);

    /// <summary>Parses a statement and returns its rewriter, or throws naming the problem.</summary>
    public static ParameterRewriter Parse(string sql, StatementDialect dialect = StatementDialect.ChalkQL)
    {
        ArgumentNullException.ThrowIfNull(sql);

        var scanner = new Scanner(sql, dialect);
        scanner.Run();

        var style = scanner.Style;
        var parameters = scanner.BuildParameters();
        var occurrences = scanner.Occurrences.ToList();

        if (style == ParameterStyle.Ordinal)
        {
            // The scanner allocates parameters in order of first appearance, but a host binding
            // `$n` supplies values in ordinal order: `WHERE a = $2 AND b = $1` takes [b's value,
            // a's value]. Reorder the parameters and remap the occurrences that point at them.
            var order = Enumerable.Range(0, parameters.Count)
                .OrderBy(i => parameters[i].Ordinal)
                .ToArray();
            var moved = new int[parameters.Count];
            for (var position = 0; position < order.Length; position++)
            {
                moved[order[position]] = position;
            }

            occurrences = [.. occurrences.Select(o => o with { ParameterIndex = moved[o.ParameterIndex] })];
            parameters = [.. order.Select(i => parameters[i])];
        }

        var rewriter = new ParameterRewriter(style, parameters);
        rewriter._segments.AddRange(scanner.Segments);
        rewriter._occurrences.AddRange(occurrences);
        return rewriter;
    }

    /// <summary>
    /// The shape <c>PrepareAsync</c> plans: every list-capable parameter has exactly one element, so
    /// validation errors and element types surface at prepare time (§7.4).
    /// </summary>
    public IReadOnlyList<int> PrepareShape() =>
        [.. Parameters.Select(p => p.AcceptsList ? 1 : PlaceholderSlot.Scalar)];

    /// <summary>
    /// Renders the SQL for a shape: the list length per parameter, or <see cref="PlaceholderSlot.Scalar"/>
    /// for a parameter bound to a single value.
    /// </summary>
    public RenderedStatement Render(IReadOnlyList<int> shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Count != Parameters.Count)
        {
            throw new ArgumentException(
                $"the shape has {shape.Count} entries but the statement has {Parameters.Count} parameters",
                nameof(shape));
        }

        var sql = new StringBuilder();
        var slots = new List<PlaceholderSlot>();

        foreach (var segment in _segments)
        {
            if (segment.Occurrence < 0)
            {
                sql.Append(segment.Text);
                continue;
            }

            var occurrence = _occurrences[segment.Occurrence];
            var parameter = occurrence.ParameterIndex;
            var length = shape[parameter];

            var none = length is PlaceholderSlot.NoList or PlaceholderSlot.NoValue;
            if (occurrence.TestedForNull
                && (Parameters[parameter].AcceptsList
                    || (occurrence.StandsAlone && length is PlaceholderSlot.NoValue or PlaceholderSlot.SomeValue)))
            {
                // The shape says whether there is a list, or a value, and each shape has its own plan. So
                // the test is written as a constant, which the planner folds away: the filter goes, or is
                // all there is and can use an index.
                sql.Append(none ? "CAST(NULL AS INTEGER)" : "1");
                continue;
            }

            if (length == PlaceholderSlot.NoList)
            {
                // Nothing is IN no list, and nothing is NOT IN it: both are unknown.
                sql.Append("(?)");
                slots.Add(new PlaceholderSlot(parameter, PlaceholderSlot.EmptyListNull));
                continue;
            }

            if (length is PlaceholderSlot.Scalar or PlaceholderSlot.NoValue or PlaceholderSlot.SomeValue)
            {
                sql.Append('?');
                slots.Add(new PlaceholderSlot(parameter, PlaceholderSlot.Scalar));
                continue;
            }

            if (length == 0)
            {
                // `x IN (NULL)` and `x NOT IN (NULL)` are both NULL for every x, so the postfix test
                // yields FALSE for IN and TRUE for NOT IN — the SQL results of an empty list —
                // without touching the left operand. IN binds tighter than IS, which binds tighter
                // than NOT/AND/OR, so no parentheses are needed around the whole thing.
                sql.Append("(?) IS ").Append(occurrence.NegatedIn ? "NOT FALSE" : "FALSE");
                slots.Add(new PlaceholderSlot(parameter, PlaceholderSlot.EmptyListNull));
                continue;
            }

            sql.Append('(');
            for (var i = 0; i < length; i++)
            {
                if (i > 0)
                {
                    sql.Append(", ");
                }

                sql.Append('?');
                slots.Add(new PlaceholderSlot(parameter, i));
            }

            sql.Append(')');
        }

        return new RenderedStatement(
            sql.ToString(), slots, shape.Any(length => length is PlaceholderSlot.NoValue or PlaceholderSlot.SomeValue));
    }

    /// <summary>
    /// The host's name for each rendered <c>?</c>, in order — <c>@symbol</c> for a parameter the
    /// statement wrote as <c>@symbol</c>, once per occurrence — or null for a statement whose
    /// parameters are not named, which has nothing to put back (D287).
    /// </summary>
    public IReadOnlyList<string>? SlotNames(RenderedStatement rendered)
    {
        ArgumentNullException.ThrowIfNull(rendered);
        if (Style != ParameterStyle.Named)
        {
            return null;
        }

        var names = new string[rendered.Slots.Count];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = "@" + Parameters[rendered.Slots[i].ParameterIndex].Name;
        }

        return names;
    }

    /// <summary>A literal run of SQL, or a parameter occurrence to render.</summary>
    private readonly record struct Segment(string Text, int Occurrence);

    /// <summary>
    /// One <c>?</c>, <c>$n</c> or <c>@name</c> in the source text. <paramref name="StandsAlone"/> is
    /// whether one tested for NULL is all that is tested, as it is not in <c>a || @x IS NULL</c>.
    /// </summary>
    private readonly record struct Occurrence(
        int ParameterIndex, bool FollowsIn, bool NegatedIn, bool TestedForNull, bool StandsAlone);

    private sealed class Scanner(string sql, StatementDialect dialect)
    {
        private readonly List<Segment> _segments = [];
        private readonly List<Occurrence> _occurrences = [];
        private readonly List<string> _names = [];
        private readonly Dictionary<string, int> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, int> _byOrdinal = [];
        private readonly List<List<int>> _occurrencesByParameter = [];
        private readonly List<bool> _acceptsList = [];
        private readonly List<bool> _followsIn = [];
        private readonly List<bool> _testedForNull = [];
        private readonly List<bool> _testedAlone = [];
        private readonly List<bool> _usedAsValue = [];
        private readonly List<int> _ordinals = [];

        private string? _firstStyleToken;
        private int _copiedTo;
        private string _previousWord = string.Empty;
        private string _wordBeforeThat = string.Empty;

        // How deep in brackets and CASEs the scan is, and at which depths a BETWEEN waits for its AND.
        private readonly Stack<int> _ranges = new();
        private int _depth;

        public ParameterStyle Style { get; private set; } = ParameterStyle.None;

        public IReadOnlyList<Segment> Segments => _segments;

        public IReadOnlyList<Occurrence> Occurrences => _occurrences;

        public void Run()
        {
            var i = 0;
            while (i < sql.Length)
            {
                var c = sql[i];
                switch (c)
                {
                    case '\'':
                        i = SkipQuoted(i, '\'');
                        continue;
                    case '"':
                        i = SkipQuoted(i, '"');
                        continue;
                    case '[' when dialect == StatementDialect.SqlServer:
                        i = SkipQuoted(i, ']');
                        continue;
                    case '-' when i + 1 < sql.Length && sql[i + 1] == '-':
                        i = SkipLineComment(i);
                        continue;
                    case '/' when i + 1 < sql.Length && sql[i + 1] == '*':
                        i = SkipBlockComment(i);
                        continue;
                    case '?':
                        AddOccurrence(i, i + 1, ParameterStyle.Positional, name: null, ordinal: 0);
                        i++;
                        continue;
                    case '$' when i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]):
                    {
                        var end = i + 1;
                        while (end < sql.Length && char.IsAsciiDigit(sql[end]))
                        {
                            end++;
                        }

                        var ordinal = int.Parse(sql.AsSpan(i + 1, end - i - 1), CultureInfo.InvariantCulture);
                        AddOccurrence(i, end, ParameterStyle.Ordinal, name: null, ordinal);
                        i = end;
                        continue;
                    }

                    case '@' when i + 1 < sql.Length && IsNameStart(sql[i + 1]):
                    {
                        var end = i + 1;
                        while (end < sql.Length && IsNamePart(sql[end]))
                        {
                            end++;
                        }

                        AddOccurrence(i, end, ParameterStyle.Named, sql[(i + 1)..end], ordinal: 0);
                        i = end;
                        continue;
                    }

                    default:
                        i = ConsumeWord(i);
                        continue;
                }
            }

            Flush(sql.Length);
        }

        /// <summary>The logical parameters, in the order the host will bind them.</summary>
        public IReadOnlyList<ParameterDescriptor> BuildParameters()
        {
            if (Style == ParameterStyle.Ordinal)
            {
                // Gaps are an error: `$1, $3` with no `$2` would silently shift every value.
                var highest = _ordinals.Count == 0 ? 0 : _ordinals.Max();
                for (var ordinal = 1; ordinal <= highest; ordinal++)
                {
                    if (!_byOrdinal.ContainsKey(ordinal))
                    {
                        throw new ArgumentException(
                            $"the statement uses ${highest} but never ${ordinal}; ordinal parameters are "
                            + "1-based and must not skip a number");
                    }
                }
            }

            var parameters = new List<ParameterDescriptor>(_occurrencesByParameter.Count);
            for (var i = 0; i < _occurrencesByParameter.Count; i++)
            {
                parameters.Add(new ParameterDescriptor
                {
                    Name = Style == ParameterStyle.Named ? _names[i] : null,
                    Ordinal = Style == ParameterStyle.Ordinal ? _ordinals[i] : i + 1,
                    Occurrences = _occurrencesByParameter[i],
                    AcceptsList = _acceptsList[i] && _followsIn[i],
                    OptionalList = _acceptsList[i] && _followsIn[i] && _testedForNull[i],
                    OptionalValue = _testedAlone[i] && _usedAsValue[i] && !(_acceptsList[i] && _followsIn[i]),
                });
            }

            return parameters;
        }

        private void AddOccurrence(int start, int end, ParameterStyle style, string? name, int ordinal)
        {
            RequireStyle(style, sql[start..end]);
            Flush(start);
            _copiedTo = end;

            var parameterIndex = Resolve(style, name, ordinal);
            var followsIn = string.Equals(_previousWord, "IN", StringComparison.OrdinalIgnoreCase);
            var negated = followsIn && string.Equals(_wordBeforeThat, "NOT", StringComparison.OrdinalIgnoreCase);

            var tested = !followsIn && IsTestedForNull(end);
            var alone = tested && StartsCondition(_previousWord);

            // A parameter accepts a list only if *every* occurrence sits in an IN position; one that
            // does not would have to be both a list and a scalar. Asking whether there is a list at all
            // is neither.
            _acceptsList[parameterIndex] = _acceptsList[parameterIndex] && (followsIn || tested);
            _followsIn[parameterIndex] |= followsIn;
            _testedForNull[parameterIndex] |= tested;
            _testedAlone[parameterIndex] |= alone;
            _usedAsValue[parameterIndex] |= !tested;

            _occurrencesByParameter[parameterIndex].Add(_occurrences.Count);
            _segments.Add(new Segment(string.Empty, _occurrences.Count));
            _occurrences.Add(new Occurrence(parameterIndex, followsIn, negated, tested, alone));

            _wordBeforeThat = _previousWord;
            _previousWord = "?";
        }

        private int Resolve(ParameterStyle style, string? name, int ordinal)
        {
            switch (style)
            {
                case ParameterStyle.Named:
                    if (_byName.TryGetValue(name!, out var existingByName))
                    {
                        return existingByName;
                    }

                    _byName[name!] = _names.Count;
                    _names.Add(name!);
                    break;

                case ParameterStyle.Ordinal:
                    if (_byOrdinal.TryGetValue(ordinal, out var existingByOrdinal))
                    {
                        return existingByOrdinal;
                    }

                    _byOrdinal[ordinal] = _ordinals.Count;
                    _names.Add(string.Empty);
                    break;

                default:
                    // Positional: each `?` is its own parameter, so there is nothing to look up.
                    _names.Add(string.Empty);
                    break;
            }

            var index = _occurrencesByParameter.Count;
            _occurrencesByParameter.Add([]);
            _acceptsList.Add(true);
            _followsIn.Add(false);
            _testedForNull.Add(false);
            _testedAlone.Add(false);
            _usedAsValue.Add(false);
            _ordinals.Add(style == ParameterStyle.Ordinal ? ordinal : index + 1);
            return index;
        }

        private void RequireStyle(ParameterStyle style, string token)
        {
            if (Style == ParameterStyle.None)
            {
                Style = style;
                _firstStyleToken = token;
                return;
            }

            if (Style != style)
            {
                throw new ArgumentException(
                    $"the statement mixes parameter styles: '{_firstStyleToken}' is {Style} but '{token}' is "
                    + $"{style}. Use one style per statement.");
            }
        }

        private void Flush(int upTo)
        {
            if (upTo > _copiedTo)
            {
                _segments.Add(new Segment(sql[_copiedTo..upTo], -1));
                _copiedTo = upTo;
            }
        }

        private int SkipQuoted(int start, char quote)
        {
            var i = start + 1;
            while (i < sql.Length)
            {
                if (sql[i] == quote)
                {
                    // A doubled quote is an escape, not the end.
                    if (i + 1 < sql.Length && sql[i + 1] == quote)
                    {
                        i += 2;
                        continue;
                    }

                    i++;
                    break;
                }

                i++;
            }

            _previousWord = quote == '\'' ? "'literal'" : "\"id\"";
            return i;
        }

        private int SkipLineComment(int start)
        {
            var end = sql.IndexOf('\n', start);
            return end < 0 ? sql.Length : end + 1;
        }

        private int SkipBlockComment(int start)
        {
            var end = sql.IndexOf("*/", start + 2, StringComparison.Ordinal);
            return end < 0 ? sql.Length : end + 2;
        }

        /// <summary>Whether what follows an occurrence is <c>IS NULL</c> or <c>IS NOT NULL</c>.</summary>
        private bool IsTestedForNull(int at) =>
            NextWord(ref at, "IS") && (NextWord(ref at, "NULL") || (NextWord(ref at, "NOT") && NextWord(ref at, "NULL")));

        /// <summary>
        /// Whether the next word at <paramref name="at"/> is <paramref name="word"/>, past spaces and
        /// comments, and if so moves beyond it.
        /// </summary>
        private bool NextWord(ref int at, string word)
        {
            var i = at;
            while (i < sql.Length)
            {
                if (char.IsWhiteSpace(sql[i]))
                {
                    i++;
                }
                else if (sql.AsSpan(i).StartsWith("--", StringComparison.Ordinal))
                {
                    i = SkipLineComment(i);
                }
                else if (sql.AsSpan(i).StartsWith("/*", StringComparison.Ordinal))
                {
                    i = SkipBlockComment(i);
                }
                else
                {
                    break;
                }
            }

            var end = i;
            while (end < sql.Length && IsNamePart(sql[end]))
            {
                end++;
            }

            if (!sql.AsSpan(i, end - i).Equals(word, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            at = end;
            return true;
        }

        /// <summary>
        /// Consumes one word (or one punctuation character), keeping the last two words so an
        /// occurrence knows whether it directly follows <c>IN</c> or <c>NOT IN</c>.
        /// </summary>
        private int ConsumeWord(int start)
        {
            if (IsNameStart(sql[start]))
            {
                var end = start;
                while (end < sql.Length && IsNamePart(sql[end]))
                {
                    end++;
                }

                var word = sql[start..end];
                _wordBeforeThat = _previousWord;
                switch (word.ToUpperInvariant())
                {
                    case "BETWEEN":
                        _ranges.Push(_depth);
                        break;
                    case "AND" when _ranges.TryPeek(out var depth) && depth == _depth:
                        // Not the AND of two conditions: what follows is the end of a range.
                        _ranges.Pop();
                        word = "BETWEEN AND";
                        break;
                    case "CASE":
                        _depth++;
                        break;
                    case "END":
                        Close();
                        break;
                }

                _previousWord = word;
                return end;
            }

            if (!char.IsWhiteSpace(sql[start]))
            {
                _wordBeforeThat = _previousWord;
                _previousWord = sql[start].ToString();
                if (sql[start] == '(')
                {
                    _depth++;
                }
                else if (sql[start] == ')')
                {
                    Close();
                }
            }

            return start + 1;
        }

        private void Close()
        {
            _depth--;
            while (_ranges.TryPeek(out var depth) && depth > _depth)
            {
                _ranges.Pop();
            }
        }

        /// <summary>
        /// Whether what follows <paramref name="word"/> begins a condition, so that a parameter there and
        /// tested by <c>IS NULL</c> is the whole of what is tested. An operator binds tighter than
        /// <c>IS</c>: <c>a || @x IS NULL</c> tests <c>a || @x</c>.
        /// </summary>
        private static bool StartsCondition(string word) =>
            word.ToUpperInvariant() is "(" or "WHERE" or "AND" or "OR" or "NOT" or "ON" or "WHEN" or "HAVING";

        private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c == '_';

        private static bool IsNamePart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    }
}
