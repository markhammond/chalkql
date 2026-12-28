namespace Chalk.Catalog.Tests;

/// <summary>
/// Where the values go in SQL ChalkQL sends: at each <c>?</c>, but not one in quotes or in a comment, which
/// a native query can hold. Miscounted, a value would be bound to another's place.
/// </summary>
public sealed class SentSqlTests
{
    [Theory]
    [InlineData("SELECT a FROM t WHERE a = ? AND b = ?", 2)]
    [InlineData("SELECT '?' FROM t WHERE a = ?", 1)]
    [InlineData("SELECT 'it''s ?' FROM t WHERE a = ?", 1)]
    [InlineData("SELECT \"?\", `?` FROM t WHERE a = ?", 1)]
    [InlineData("SELECT a -- isn't it?\nFROM t WHERE a = ?", 1)]
    [InlineData("SELECT a /* isn't it? */ FROM t WHERE a = ?", 1)]
    [InlineData("SELECT a - ? / ? FROM t", 2)]
    [InlineData("SELECT a -- ?", 0)]
    [InlineData("SELECT a /* ?", 0)]
    [InlineData("SELECT '?", 0)]
    [InlineData("-", 0)]
    [InlineData("", 0)]
    public void Only_a_marker_outside_quotes_and_comments_counts(string sql, int count)
    {
        var markers = SentSql.Markers(sql);
        Assert.Equal(count, markers.Count);
        Assert.All(markers, at => Assert.Equal('?', sql[at]));
    }
}
