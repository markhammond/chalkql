namespace Chalk.Catalog;

/// <summary>
/// Reads the SQL ChalkQL sends for its parameter markers. The planner writes each as <c>?</c>, and a
/// <c>?</c> in quotes or in a comment is not one.
/// </summary>
/// <remarks>
/// One reading for everything that counts markers. A native query (<see
/// cref="TableDescriptor.NativeQuery"/>) puts a host's own text among the planner's, and two readings
/// that disagreed about it would bind a value to the wrong marker.
/// </remarks>
internal static class SentSql
{
    /// <summary>
    /// The index just past the quoted text or comment that begins at <paramref name="start"/>, or
    /// <paramref name="start"/> itself where neither does. One that never ends reaches the end.
    /// </summary>
    public static int Skip(string sql, int start) => Skip(sql, start, out _);

    /// <summary>The same, and whether what began was ended.</summary>
    public static int Skip(string sql, int start, out bool ended)
    {
        ended = true;
        var c = sql[start];
        if (c is '\'' or '"' or '`')
        {
            // A doubled quote is one quote character, not the end.
            for (var i = start + 1; i < sql.Length; i++)
            {
                if (sql[i] != c)
                {
                    continue;
                }

                if (i + 1 >= sql.Length || sql[i + 1] != c)
                {
                    return i + 1;
                }

                i++;
            }

            ended = false;
            return sql.Length;
        }

        var next = start + 1 < sql.Length ? sql[start + 1] : '\0';
        if (c == '-' && next == '-')
        {
            var line = sql.IndexOf('\n', start);
            return line < 0 ? sql.Length : line + 1;
        }

        if (c == '/' && next == '*')
        {
            var close = sql.IndexOf("*/", start + 2, StringComparison.Ordinal);
            ended = close >= 0;
            return ended ? close + 2 : sql.Length;
        }

        return start;
    }

    /// <summary>The index of each marker, in order.</summary>
    public static IReadOnlyList<int> Markers(string sql)
    {
        var markers = new List<int>();
        for (var i = 0; i < sql.Length;)
        {
            var past = Skip(sql, i);
            if (past > i)
            {
                i = past;
                continue;
            }

            if (sql[i] == '?')
            {
                markers.Add(i);
            }

            i++;
        }

        return markers;
    }
}
