namespace Chalk.Tds;

/// <summary>
/// A name, or a pattern of names, as SQL Server's catalog procedures take one: <c>%</c> for any characters,
/// <c>_</c> for one, <c>[abc]</c> and <c>[a-c]</c> for one of a few, and <c>[^abc]</c> for one that is none of
/// them. Names are matched without regard to case, as ChalkQL reads them.
/// </summary>
internal static class NamePattern
{
    public static bool Matches(string pattern, string name)
    {
        // The last % seen, and how much of the name it has taken: on a mismatch it takes one more. No other
        // choice is ever gone back on, so the work is at most the two lengths multiplied.
        var (p, n) = (0, 0);
        var (anyAt, taken) = (-1, 0);
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '%')
            {
                anyAt = p++;
                taken = n;
            }
            else if (p < pattern.Length && One(pattern, p, name[n]) is > 0 and var next)
            {
                p = next;
                n++;
            }
            else if (anyAt >= 0)
            {
                p = anyAt + 1;
                n = ++taken;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '%')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>Where the pattern goes on after matching one character at <paramref name="p"/>; 0 when it does not match.</summary>
    private static int One(string pattern, int p, char c)
    {
        if (pattern[p] == '_')
        {
            return p + 1;
        }

        // A bracket that is never closed is a character like any other. One may be the first in its set.
        var not = p + 1 < pattern.Length && pattern[p + 1] == '^';
        var first = p + (not ? 2 : 1);
        var close = pattern[p] == '[' && first < pattern.Length ? pattern.IndexOf(']', first + (pattern[first] == ']' ? 1 : 0)) : -1;
        if (close < 0)
        {
            return Same(pattern[p], c) ? p + 1 : 0;
        }

        var found = false;
        for (var i = first; i < close; i++)
        {
            if (i + 2 < close && pattern[i + 1] == '-')
            {
                found |= Folded(c) >= Folded(pattern[i]) && Folded(c) <= Folded(pattern[i + 2]);
                i += 2;
            }
            else
            {
                found |= Same(pattern[i], c);
            }
        }

        return found != not ? close + 1 : 0;
    }

    private static char Folded(char c) => char.ToUpperInvariant(c);

    private static bool Same(char a, char b) => Folded(a) == Folded(b);
}
