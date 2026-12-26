using System.Text;
using Chalk.Catalog;
using Chalk.Execution.Numeric;
using Chalk.Execution.Vectors;
using Chalk.Ir;

namespace Chalk.Execution.Expressions;

/// <summary>SQL <c>||</c>: NULL when any operand is NULL (<c>02-ir.md</c> §6).</summary>
internal sealed class ConcatExpr : VectorExprBase
{
    private readonly IVectorExpr[] _operands;
    private readonly Vector[] _vectors;
    private byte[] _buffer = new byte[64];

    public ConcatExpr(ChalkType type, IVectorExpr[] operands)
        : base(type)
    {
        _operands = operands;
        _vectors = new Vector[operands.Length];
    }

    public override Vector Evaluate(EvalContext context)
    {
        var length = context.Length;
        for (var k = 0; k < _operands.Length; k++)
        {
            _vectors[k] = _operands[k].Evaluate(context);
        }

        Scratch.BeginVarLen(length, nullable: true);
        for (var i = 0; i < length; i++)
        {
            var used = 0;
            var isNull = false;
            for (var k = 0; k < _vectors.Length && !isNull; k++)
            {
                if (!IsValidAt(_vectors[k], i))
                {
                    isNull = true;
                    break;
                }

                var part = VarOperand.From(_vectors[k])[i];
                Reserve(used + part.Length);
                part.CopyTo(_buffer.AsSpan(used));
                used += part.Length;
            }

            if (isNull)
            {
                Scratch.AppendNull();
            }
            else
            {
                Scratch.AppendValue(_buffer.AsSpan(0, used));
            }
        }

        return Scratch.FinishVarLen();
    }

    private void Reserve(int required)
    {
        if (_buffer.Length < required)
        {
            Array.Resize(ref _buffer, Math.Max(required, _buffer.Length * 2));
        }
    }
}

/// <summary>
/// UPPER and LOWER: culture-invariant simple case mapping (<c>02-ir.md</c> §6). The decode/map/encode
/// scratch is owned by the node and reused, so a batch costs no allocation per row.
/// </summary>
internal sealed class CaseMapExpr : VectorExprBase
{
    private readonly IVectorExpr _operand;
    private readonly bool _upper;
    private char[] _chars = new char[64];
    private char[] _mapped = new char[64];
    private byte[] _bytes = new byte[64];

    public CaseMapExpr(ChalkType type, IVectorExpr operand, bool upper)
        : base(type)
    {
        _operand = operand;
        _upper = upper;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = _operand.Evaluate(context);
        var length = context.Length;
        var lanes = VarOperand.From(operand);

        Scratch.BeginVarLen(length, nullable: true);
        for (var i = 0; i < length; i++)
        {
            if (!IsValidAt(operand, i))
            {
                Scratch.AppendNull();
                continue;
            }

            var utf8 = lanes[i];
            var charCount = Encoding.UTF8.GetCharCount(utf8);
            if (_chars.Length < charCount)
            {
                _chars = new char[charCount];
                _mapped = new char[charCount];
            }

            var decoded = Encoding.UTF8.GetChars(utf8, _chars);
            var span = _chars.AsSpan(0, decoded);
            var target = _mapped.AsSpan(0, decoded);
            _ = _upper ? span.ToUpperInvariant(target) : span.ToLowerInvariant(target);

            var maxBytes = Encoding.UTF8.GetMaxByteCount(decoded);
            if (_bytes.Length < maxBytes)
            {
                _bytes = new byte[maxBytes];
            }

            var written = Encoding.UTF8.GetBytes(target, _bytes);
            Scratch.AppendValue(_bytes.AsSpan(0, written));
        }

        return Scratch.FinishVarLen();
    }
}

/// <summary>CHAR_LENGTH, measured in code points, and OCTET_LENGTH, in bytes.</summary>
internal sealed class CharLengthExpr : VectorExprBase
{
    private readonly IVectorExpr _operand;
    private readonly bool _bytes;

    public CharLengthExpr(ChalkType type, IVectorExpr operand, bool bytes = false)
        : base(type)
    {
        _operand = operand;
        _bytes = bytes;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = _operand.Evaluate(context);
        var length = context.Length;
        var nulls = InheritValidity(length, operand, context.SelectionMask);
        var result = Scratch.Values<int>(length);
        var lanes = VarOperand.From(operand);
        for (var i = 0; i < length; i++)
        {
            result[i] = !IsValidAt(operand, i) ? 0
                : _bytes ? lanes[i].Length
                : Utf8Text.CodePointCount(lanes[i]);
        }

        return Scratch.Finish(length, nulls);
    }
}

/// <summary>
/// SQL:2011 <c>SUBSTRING(value FROM start [FOR length])</c>. Start is 1-based and may be zero or
/// negative: the window runs from <c>start</c> to <c>start + length</c> and is then clipped to the
/// string, so <c>SUBSTRING('abcdef' FROM -1 FOR 4)</c> is <c>'ab'</c>. A negative length is a data
/// error, not an empty string. It counts code points, and bytes over a BINARY value.
/// </summary>
internal sealed class SubstringExpr : VectorExprBase
{
    private readonly IVectorExpr _value;
    private readonly IVectorExpr _start;
    private readonly IVectorExpr? _length;
    private readonly Vector[] _operands;
    private readonly bool _bytes;

    public SubstringExpr(ChalkType type, IVectorExpr value, IVectorExpr start, IVectorExpr? length)
        : base(type)
    {
        _bytes = value.Type.Kind == TypeKind.Binary;
        _value = value;
        _start = start;
        _length = length;
        _operands = new Vector[length is null ? 2 : 3];
    }

    public override Vector Evaluate(EvalContext context)
    {
        var value = _value.Evaluate(context);
        var start = _start.Evaluate(context);
        var count = _length?.Evaluate(context);
        var rows = context.Length;

        _operands[0] = value;
        _operands[1] = start;
        if (count is not null)
        {
            _operands[2] = count.Value;
        }

        var lanes = VarOperand.From(value);
        var starts = Lanes<int>.From(start);
        var counts = count is null ? default : Lanes<int>.From(count.Value);

        Scratch.BeginVarLen(rows, nullable: true);
        for (var i = 0; i < rows; i++)
        {
            var valid = true;
            foreach (var operand in _operands)
            {
                valid &= IsValidAt(operand, i);
            }

            if (!valid)
            {
                Scratch.AppendNull();
                continue;
            }

            var utf8 = lanes[i];
            var total = _bytes ? utf8.Length : Utf8Text.CodePointCount(utf8);
            long from = starts[i];
            long end;
            if (count is null)
            {
                end = Math.Max(total + 1L, from);
            }
            else
            {
                long span = counts[i];
                if (span < 0)
                {
                    throw new InvalidOperationException(
                        $"SUBSTRING was given a length of {span}; SQL:2011 makes a negative length a data error.");
                }

                end = from + span;
            }

            var first = Math.Max(from, 1L);
            var last = Math.Min(end, total + 1L);
            if (last <= first)
            {
                Scratch.AppendValue([]);
                continue;
            }

            var (skip, take) = ((int)(first - 1), (int)(last - first));
            Scratch.AppendValue(_bytes ? utf8.Slice(skip, take) : Utf8Text.Slice(utf8, skip, take));
        }

        return Scratch.FinishVarLen();
    }
}

/// <summary>
/// <c>LIKE</c> against a constant pattern, compiled once into literal / any / one tokens (§6.4).
/// A non-constant pattern is rejected at plan compilation, never here.
/// </summary>
internal sealed class LikeExpr : VectorExprBase
{
    private readonly IVectorExpr _value;
    private readonly LikeMatcher _matcher;
    private readonly Utf8Lowerer? _fold;

    /// <param name="fold">
    /// ILIKE (D316): each value is lowered as LOWER lowers it before it is matched, and the matcher
    /// was compiled with its literals lowered the same way.
    /// </param>
    public LikeExpr(ChalkType type, IVectorExpr value, LikeMatcher matcher, bool fold = false)
        : base(type)
    {
        _value = value;
        _matcher = matcher;
        _fold = fold ? new Utf8Lowerer() : null;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var value = _value.Evaluate(context);
        var length = context.Length;
        var nulls = InheritValidity(length, value, context.SelectionMask);
        var result = Scratch.Values<byte>(length);
        var lanes = VarOperand.From(value);
        for (var i = 0; i < length; i++)
        {
            result[i] = (byte)(IsValidAt(value, i)
                && _matcher.Matches(_fold is null ? lanes[i] : _fold.Lower(lanes[i])) ? 1 : 0);
        }

        return Scratch.Finish(length, nulls);
    }
}

/// <summary>
/// The culture-invariant simple lowercase mapping LOWER applies (<see cref="CaseMapExpr"/>), over
/// UTF-8, into a buffer the instance owns and reuses: what ILIKE folds a value with (D316). The
/// mapping is one code point to one code point, so a folded value has the characters it had and
/// <c>_</c> still matches exactly one of them. ASCII — the common case — is folded in place, byte by
/// byte, without decoding.
/// </summary>
internal sealed class Utf8Lowerer
{
    private char[] _chars = new char[64];
    private char[] _lowered = new char[64];
    private byte[] _bytes = new byte[64];

    public ReadOnlySpan<byte> Lower(ReadOnlySpan<byte> utf8)
    {
        if (System.Text.Ascii.IsValid(utf8))
        {
            if (_bytes.Length < utf8.Length)
            {
                _bytes = new byte[Math.Max(utf8.Length, _bytes.Length * 2)];
            }

            var target = _bytes.AsSpan(0, utf8.Length);
            System.Text.Ascii.ToLower(utf8, target, out _);
            return target;
        }

        var charCount = Encoding.UTF8.GetCharCount(utf8);
        if (_chars.Length < charCount)
        {
            _chars = new char[charCount];
            _lowered = new char[charCount];
        }

        var decoded = Encoding.UTF8.GetChars(utf8, _chars);
        var lowered = _lowered.AsSpan(0, decoded);
        _ = _chars.AsSpan(0, decoded).ToLowerInvariant(lowered);

        var maxBytes = Encoding.UTF8.GetMaxByteCount(decoded);
        if (_bytes.Length < maxBytes)
        {
            _bytes = new byte[maxBytes];
        }

        var written = Encoding.UTF8.GetBytes(lowered, _bytes);
        return _bytes.AsSpan(0, written);
    }

    /// <summary>A pattern literal lowered the same way, once, when a matcher is compiled.</summary>
    public static byte[] LowerOnce(ReadOnlySpan<byte> utf8) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(utf8).ToLowerInvariant());
}

/// <summary>
/// A LIKE whose pattern is a parameter (D314), or is computed from parameters and literals alone, as
/// <c>? || '%'</c> is (F451): the pattern is fixed for an execution, so it is checked and compiled
/// once, when the first batch arrives, rather than once per plan — which is what a literal pattern
/// gets — or once per row.
/// </summary>
/// <remarks>
/// <para>
/// A NULL pattern makes every row's answer NULL, as <c>x LIKE NULL</c> is in SQL. A malformed one is
/// refused with an <see cref="ArgumentException"/>. The client refuses a parameter's before the
/// execution starts (D312), so only a computed one is met here.
/// </para>
/// <para>
/// The compiled matcher is kept beside the text it was compiled from and reused while the value is
/// the same. An expression is compiled per execution, so that is always true after the first batch;
/// the comparison is what keeps it true if one were ever shared, and costs one ordinal comparison of
/// the pattern per batch.
/// </para>
/// </remarks>
internal sealed class ExecutionLikeExpr : VectorExprBase
{
    private readonly IVectorExpr _value;
    private readonly IVectorExpr _pattern;
    private readonly string? _escape;
    private readonly Utf8Lowerer? _fold;
    private Compiled? _compiled;

    /// <param name="fold">ILIKE (D316): values and the pattern's literals lowered as LOWER lowers.</param>
    public ExecutionLikeExpr(ChalkType type, IVectorExpr value, IVectorExpr pattern, string? escape, bool fold)
        : base(type)
    {
        _value = value;
        _pattern = pattern;
        _escape = escape;
        _fold = fold ? new Utf8Lowerer() : null;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var length = context.Length;
        var pattern = _pattern.Evaluate(context);
        var scalar = pattern.IsScalar ? pattern.Scalar : ScalarValue.FromLane(pattern.View, 0, _pattern.Type);
        if (scalar.IsNull)
        {
            return Vector.FromScalar(ScalarValue.Null(Type), length);
        }

        var matcher = MatcherFor(Chalk.Sources.IndexPrefix.AsText(scalar.ToClr()) ?? string.Empty);
        var value = _value.Evaluate(context);
        var nulls = InheritValidity(length, value, context.SelectionMask);
        var result = Scratch.Values<byte>(length);
        var lanes = VarOperand.From(value);
        for (var i = 0; i < length; i++)
        {
            result[i] = (byte)(IsValidAt(value, i)
                && matcher.Matches(_fold is null ? lanes[i] : _fold.Lower(lanes[i])) ? 1 : 0);
        }

        return Scratch.Finish(length, nulls);
    }

    private LikeMatcher MatcherFor(string pattern)
    {
        var compiled = System.Threading.Volatile.Read(ref _compiled);
        if (compiled is not null && string.Equals(compiled.Pattern, pattern, StringComparison.Ordinal))
        {
            return compiled.Matcher;
        }

        Chalk.Sources.LikePattern.Validate(pattern, _escape);
        var matcher = LikeMatcher.Compile(
            System.Text.Encoding.UTF8.GetBytes(pattern),
            _escape is null ? [] : System.Text.Encoding.UTF8.GetBytes(_escape),
            fold: _fold is not null);
        System.Threading.Volatile.Write(ref _compiled, new Compiled(pattern, matcher));
        return matcher;
    }

    /// <summary>A pattern's text and its matcher, published together so a reader sees a matched pair.</summary>
    private sealed class Compiled(string pattern, LikeMatcher matcher)
    {
        public string Pattern { get; } = pattern;

        public LikeMatcher Matcher { get; } = matcher;
    }
}

/// <summary>
/// A compiled LIKE pattern. <c>%</c> matches any run of code points, <c>_</c> exactly one; an escape
/// character makes the next character literal. Runs of <c>%</c> collapse, so the matcher backtracks
/// over at most one wildcard position at a time.
/// </summary>
internal sealed class LikeMatcher
{
    private enum TokenKind
    {
        Literal,
        Any,
        One,
    }

    private readonly TokenKind[] _kinds;
    private readonly byte[][] _literals;

    private LikeMatcher(TokenKind[] kinds, byte[][] literals)
    {
        _kinds = kinds;
        _literals = literals;
    }

    /// <summary>
    /// Compiles a UTF-8 pattern, with an optional single-code-point escape. With
    /// <paramref name="fold"/>, each literal is lowered as LOWER lowers (ILIKE, D316); wildcards and
    /// the escape are read before that, as written.
    /// </summary>
    public static LikeMatcher Compile(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> escape, bool fold = false)
    {
        var kinds = new List<TokenKind>();
        var literals = new List<byte[]>();
        var current = new List<byte>();

        void FlushLiteral()
        {
            if (current.Count == 0)
            {
                return;
            }

            kinds.Add(TokenKind.Literal);
            literals.Add(fold ? Utf8Lowerer.LowerOnce(current.ToArray()) : current.ToArray());
            current.Clear();
        }

        for (var i = 0; i < pattern.Length;)
        {
            var width = Utf8Text.CodePointLength(pattern, i);
            var code = pattern.Slice(i, width);

            if (!escape.IsEmpty && code.SequenceEqual(escape))
            {
                i += width;
                if (i >= pattern.Length)
                {
                    // A trailing escape has nothing to escape; treat it as itself rather than failing
                    // mid-stream, since the pattern is a constant and this is not a plan error.
                    current.AddRange(escape);
                    break;
                }

                var nextWidth = Utf8Text.CodePointLength(pattern, i);
                current.AddRange(pattern.Slice(i, nextWidth));
                i += nextWidth;
                continue;
            }

            if (width == 1 && code[0] == (byte)'%')
            {
                FlushLiteral();
                if (kinds.Count == 0 || kinds[^1] != TokenKind.Any)
                {
                    kinds.Add(TokenKind.Any);
                    literals.Add([]);
                }

                i += width;
                continue;
            }

            if (width == 1 && code[0] == (byte)'_')
            {
                FlushLiteral();
                kinds.Add(TokenKind.One);
                literals.Add([]);
                i += width;
                continue;
            }

            current.AddRange(code);
            i += width;
        }

        FlushLiteral();
        return new LikeMatcher([.. kinds], [.. literals]);
    }

    public bool Matches(ReadOnlySpan<byte> value)
    {
        var token = 0;
        var position = 0;
        var starToken = -1;
        var starPosition = 0;

        while (position < value.Length)
        {
            if (token < _kinds.Length)
            {
                switch (_kinds[token])
                {
                    case TokenKind.Literal when value[position..].StartsWith(_literals[token]):
                        position += _literals[token].Length;
                        token++;
                        continue;
                    case TokenKind.One:
                        position += Utf8Text.CodePointLength(value, position);
                        token++;
                        continue;
                    case TokenKind.Any:
                        starToken = token++;
                        starPosition = position;
                        continue;
                    default:
                        break;
                }
            }

            if (starToken < 0)
            {
                return false;
            }

            // Give the last '%' one more code point and retry from just after it.
            if (starPosition >= value.Length)
            {
                return false;
            }

            starPosition += Utf8Text.CodePointLength(value, starPosition);

            position = starPosition;
            token = starToken + 1;
        }

        while (token < _kinds.Length && _kinds[token] == TokenKind.Any)
        {
            token++;
        }

        return token == _kinds.Length;
    }
}

/// <summary>
/// <c>TRIM</c>, <c>LTRIM</c> and <c>RTRIM</c> (F308): the code points of <c>chars</c> cut from the start,
/// the end or both, as PostgreSQL and DuckDB cut them, so <c>TRIM(BOTH 'xy' FROM s)</c> cuts any run of
/// x and y. With no <c>chars</c>, a space.
/// </summary>
internal sealed class TrimExpr : VectorExprBase
{
    private static readonly byte[] Space = [(byte)' '];

    private readonly IVectorExpr _value;
    private readonly IVectorExpr? _chars;
    private readonly bool _leading;
    private readonly bool _trailing;

    public TrimExpr(ChalkType type, IVectorExpr value, IVectorExpr? chars, bool leading, bool trailing)
        : base(type)
    {
        _value = value;
        _chars = chars;
        _leading = leading;
        _trailing = trailing;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var value = _value.Evaluate(context);
        var chars = _chars?.Evaluate(context);
        var rows = context.Length;
        var values = VarOperand.From(value);
        var sets = chars is { } given ? VarOperand.From(given) : default;

        Scratch.BeginVarLen(rows, nullable: true);
        for (var i = 0; i < rows; i++)
        {
            if (!IsValidAt(value, i) || (chars is { } c && !IsValidAt(c, i)))
            {
                Scratch.AppendNull();
                continue;
            }

            var text = values[i];
            var set = chars is null ? Space : sets[i];
            var start = 0;
            var end = text.Length;
            if (_leading)
            {
                while (start < end && Utf8Text.CodePointLength(text, start) is var width && Contains(set, text.Slice(start, width)))
                {
                    start += width;
                }
            }

            if (_trailing)
            {
                while (end > start && LastCodePoint(text[start..end]) is var last && Contains(set, last))
                {
                    end -= last.Length;
                }
            }

            Scratch.AppendValue(text[start..end]);
        }

        return Scratch.FinishVarLen();
    }

    /// <summary>Whether <paramref name="codePoint"/>, one code point's bytes, is one of <paramref name="set"/>'s.</summary>
    private static bool Contains(ReadOnlySpan<byte> set, ReadOnlySpan<byte> codePoint)
    {
        for (var at = 0; at < set.Length;)
        {
            var width = Utf8Text.CodePointLength(set, at);
            if (set.Slice(at, width).SequenceEqual(codePoint))
            {
                return true;
            }

            at += width;
        }

        return false;
    }

    /// <summary>The last code point's bytes: the continuation bytes back to its lead byte.</summary>
    private static ReadOnlySpan<byte> LastCodePoint(ReadOnlySpan<byte> text)
    {
        var start = text.Length - 1;
        while (start > 0 && (text[start] & 0xC0) == 0x80)
        {
            start--;
        }

        return text[start..];
    }
}

/// <summary>
/// <c>POSITION(needle IN haystack)</c> (F308): the 1-based code point where the needle first starts, 0
/// where it does not, and 1 for an empty needle, as SQL has it. UTF-8 matches only at code point
/// boundaries, so the search is on bytes. In a BINARY value it is the byte that is counted.
/// </summary>
internal sealed class PositionExpr : VectorExprBase
{
    private readonly IVectorExpr _needle;
    private readonly IVectorExpr _haystack;
    private readonly bool _bytes;

    public PositionExpr(ChalkType type, IVectorExpr needle, IVectorExpr haystack)
        : base(type)
    {
        _bytes = haystack.Type.Kind == TypeKind.Binary;
        _needle = needle;
        _haystack = haystack;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var needle = _needle.Evaluate(context);
        var haystack = _haystack.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, needle, haystack, context.SelectionMask);
        var result = Scratch.Values<int>(length);
        var needles = VarOperand.From(needle);
        var haystacks = VarOperand.From(haystack);
        for (var i = 0; i < length; i++)
        {
            if (!IsValidAt(needle, i) || !IsValidAt(haystack, i))
            {
                result[i] = 0;
                continue;
            }

            var text = haystacks[i];
            var at = text.IndexOf(needles[i]);
            result[i] = at < 0 ? 0 : (_bytes ? at : Utf8Text.CodePointCount(text[..at])) + 1;
        }

        return Scratch.Finish(length, nulls);
    }
}

/// <summary>
/// <c>REPLACE(value, search, replacement)</c> (F308): every occurrence of <c>search</c>, left to right and
/// not overlapping, replaced; an empty <c>search</c> leaves the value as it is, as PostgreSQL does.
/// </summary>
internal sealed class ReplaceExpr : VectorExprBase
{
    private readonly IVectorExpr _value;
    private readonly IVectorExpr _search;
    private readonly IVectorExpr _replacement;
    private byte[] _buffer = new byte[256];

    public ReplaceExpr(ChalkType type, IVectorExpr value, IVectorExpr search, IVectorExpr replacement)
        : base(type)
    {
        _value = value;
        _search = search;
        _replacement = replacement;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var value = _value.Evaluate(context);
        var search = _search.Evaluate(context);
        var replacement = _replacement.Evaluate(context);
        var rows = context.Length;
        var values = VarOperand.From(value);
        var searches = VarOperand.From(search);
        var replacements = VarOperand.From(replacement);

        Scratch.BeginVarLen(rows, nullable: true);
        for (var i = 0; i < rows; i++)
        {
            if (!IsValidAt(value, i) || !IsValidAt(search, i) || !IsValidAt(replacement, i))
            {
                Scratch.AppendNull();
                continue;
            }

            var text = values[i];
            var find = searches[i];
            if (find.IsEmpty || text.IndexOf(find) < 0)
            {
                Scratch.AppendValue(text);
                continue;
            }

            Scratch.AppendValue(Replace(text, find, replacements[i]));
        }

        return Scratch.FinishVarLen();
    }

    private ReadOnlySpan<byte> Replace(ReadOnlySpan<byte> text, ReadOnlySpan<byte> find, ReadOnlySpan<byte> with)
    {
        var written = 0;
        while (true)
        {
            var at = text.IndexOf(find);
            var take = at < 0 ? text.Length : at;
            Write(text[..take], ref written);
            if (at < 0)
            {
                return _buffer.AsSpan(0, written);
            }

            Write(with, ref written);
            text = text[(at + find.Length)..];
        }
    }

    private void Write(ReadOnlySpan<byte> bytes, ref int written)
    {
        if (written + bytes.Length > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, written + bytes.Length));
        }

        bytes.CopyTo(_buffer.AsSpan(written));
        written += bytes.Length;
    }
}

/// <summary>
/// <c>STARTS_WITH(value, prefix)</c> and <c>ENDS_WITH(value, suffix)</c> (F308): byte for byte, which in
/// UTF-8 is code point for code point. An empty affix is true.
/// </summary>
internal sealed class AffixExpr : VectorExprBase
{
    private readonly IVectorExpr _value;
    private readonly IVectorExpr _affix;
    private readonly bool _ends;

    public AffixExpr(ChalkType type, IVectorExpr value, IVectorExpr affix, bool ends)
        : base(type)
    {
        _value = value;
        _affix = affix;
        _ends = ends;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var value = _value.Evaluate(context);
        var affix = _affix.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, value, affix, context.SelectionMask);
        var result = Scratch.Values<byte>(length);
        var values = VarOperand.From(value);
        var affixes = VarOperand.From(affix);
        for (var i = 0; i < length; i++)
        {
            result[i] = (byte)(IsValidAt(value, i) && IsValidAt(affix, i)
                && (_ends ? values[i].EndsWith(affixes[i]) : values[i].StartsWith(affixes[i])) ? 1 : 0);
        }

        return Scratch.Finish(length, nulls);
    }
}
