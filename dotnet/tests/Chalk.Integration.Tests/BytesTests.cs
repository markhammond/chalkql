using System.Globalization;
using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// D417: <c>X'ABCDEF'</c> is three bytes on every source, however its database writes them, and the
/// functions over a binary value count and join its bytes. Nothing reads bytes as text unasked.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class BytesTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncLifetime
{
    private readonly PeopleSources _people = new(sidecar, postgres);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _people.DisposeAsync();

    public static TheoryData<string> Sources => PeopleSources.All;

    /// <summary>
    /// The codes are ABCDEF, AB, 616263, 00CD00, no bytes, CDCDABCD and NULL. Sent as written, DuckDB
    /// read the literal as the text <c>xABCDEF</c> and kept the wrong rows; PostgreSQL refused it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_literal_is_its_bytes_to_every_database(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (condition, expected) in new[]
        {
            ("code = X'ABCDEF'", "1"),
            ("code <> X'AB'", "1,3,4,5,6"),
            ("code > X'AB'", "1,6"),
            ("code BETWEEN X'61' AND X'AB'", "2,3"),
            ("code IN (X'00CD00', X'', X'616263')", "3,4,5"),
            ("code = X''", "5"),
            ("COALESCE(code, X'FF') = X'FF'", "7"),
            ("CASE WHEN id = 1 THEN X'01' ELSE code END = X'01'", "1"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {condition}", ct: Ct);
            var ids = (await PeopleSources.RowsAsync(engine, statement)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture));

            Assert.Equal((condition, expected), (condition, string.Join(",", ids.Order())));

            // The database works the filter out, so it was asked in its own form.
            Assert.All(PeopleSources.Sent(statement), sql => Assert.Contains("WHERE", sql, StringComparison.Ordinal));
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_function_counts_and_joins_bytes(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (call, expected) in new[]
        {
            ("X'0102'", "0102,0102,0102,0102,0102,0102,0102"),
            ("COALESCE(code, X'FF')", "ABCDEF,AB,616263,00CD00,,CDCDABCD,FF"),
            ("NULLIF(code, X'AB')", "ABCDEF,NULL,616263,00CD00,,CDCDABCD,NULL"),
            ("LENGTH(code)", "3,1,3,3,0,4,NULL"),
            ("OCTET_LENGTH(code)", "3,1,3,3,0,4,NULL"),
            ("code || X'01'", "ABCDEF01,AB01,61626301,00CD0001,01,CDCDABCD01,NULL"),
            ("SUBSTRING(code FROM 2 FOR 1)", "CD,,62,CD,,CD,NULL"),
            ("SUBSTRING(code FROM 2)", "CDEF,,6263,CD00,,CDABCD,NULL"),
            ("SUBSTRING(code FROM -1 FOR 3)", "AB,AB,61,00,,CD,NULL"),
            ("POSITION(X'CD' IN code)", "2,0,0,2,0,1,NULL"),
            ("POSITION(X'' IN code)", "1,1,1,1,1,1,NULL"),
            ("LEFT(code, 2)", "ABCD,AB,6162,00CD,,CDCD,NULL"),
            ("RIGHT(code, 2)", "CDEF,AB,6263,CD00,,ABCD,NULL"),
            ("LEFT(code, id)", "AB,AB,616263,00CD00,,CDCDABCD,NULL"),
            ("RIGHT(code, id)", "EF,AB,616263,00CD00,,CDCDABCD,NULL"),
            ("OVERLAY(code PLACING X'0102' FROM 2 FOR 1)", "AB0102EF,AB0102,61010263,00010200,0102,CD0102ABCD,NULL"),
            ("OVERLAY(code PLACING X'01' FROM 1)", "01CDEF,01,016263,01CD00,01,01CDABCD,NULL"),
            ("STARTS_WITH(code, X'AB')", "True,True,False,False,False,False,NULL"),
            ("ENDS_WITH(code, X'CD')", "False,False,False,False,False,True,NULL"),

            // Cut to a length, and not padded to one.
            ("CAST(code AS VARBINARY(2))", "ABCD,AB,6162,00CD,,CDCD,NULL"),
            ("CAST(code AS BINARY(2))", "ABCD,AB,6162,00CD,,CDCD,NULL"),
            ("CAST(code AS VARBINARY)", "ABCDEF,AB,616263,00CD00,,CDCDABCD,NULL"),
            ("CAST(NULL AS VARBINARY)", "NULL,NULL,NULL,NULL,NULL,NULL,NULL"),
        })
        {
            Assert.Equal((call, expected), (call, await ColumnAsync(engine, call)));
        }

        Assert.Equal(",CDCDABCD,6", await OneAsync(engine, "SELECT MIN(code), MAX(code), COUNT(DISTINCT code) FROM db.people"));
        Assert.Equal("1", await OneAsync(engine, "SELECT id FROM db.people WHERE SUBSTRING(code FROM 2 FOR 1) = X'CD' AND LENGTH(code) = 3 AND LEFT(code, 1) = X'AB'"));
    }

    /// <summary>
    /// A parameter's bytes are what the same bytes written as a literal are. Alone in a function a
    /// parameter is read as text, so the cast says it is bytes.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_parameter_is_its_bytes_too(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        foreach (var (condition, expected) in new[]
        {
            ("code = @b", "1"),
            ("code > @b", "6"),
            ("code IN (@b, X'AB')", "1,2"),
            ("LEFT(code, 1) = LEFT(CAST(@b AS VARBINARY), 1)", "1,2"),
            ("RIGHT(CAST(@b AS VARBINARY), 2) = X'CDEF' AND id = 1", "1"),
            ("LENGTH(code) = LENGTH(CAST(@b AS VARBINARY))", "1,3,4"),
            ("POSITION(code IN CAST(@b AS VARBINARY)) = 1", "1,2,5"),
            ("code || X'CDEF' = @b", "2"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {condition}", ct: Ct);
            var rows = await PeopleSources.RowsAsync(engine, statement, new { b = new byte[] { 0xAB, 0xCD, 0xEF } });

            Assert.Equal((condition, expected), (condition, string.Join(",", rows.Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).Order())));
        }
    }

    /// <summary>What the planner works out for a constant is what a column gives.</summary>
    [Theory]
    [InlineData("LENGTH(X'ABCDEF')", "3")]
    [InlineData("OCTET_LENGTH(X'')", "0")]
    [InlineData("LEFT(X'ABCDEF', 1)", "AB")]
    [InlineData("RIGHT(X'ABCDEF', 2)", "CDEF")]
    [InlineData("RIGHT(X'AB', 2)", "AB")]
    [InlineData("SUBSTRING(X'ABCDEF' FROM 2 FOR 1)", "CD")]
    [InlineData("POSITION(X'CD' IN X'ABCDEF')", "2")]
    [InlineData("OVERLAY(X'ABCDEF' PLACING X'0102' FROM 2 FOR 1)", "AB0102EF")]
    [InlineData("CAST(X'ABCDEF' AS VARBINARY(2))", "ABCD")]
    [InlineData("X'AB' || X'CD'", "ABCD")]
    public async Task A_constant_is_worked_out_alike(string call, string expected)
    {
        await using var engine = await _people.EngineAsync("poco");

        Assert.Equal(expected, await OneAsync(engine, "SELECT " + call));
    }

    /// <summary>
    /// Bytes are not text. <c>CHAR_LENGTH(X'ABCDEF')</c> was 6, the number of its hexadecimal digits, and
    /// over a column each database was asked for the length of a text of its own.
    /// </summary>
    [Theory]
    [InlineData("CHAR_LENGTH(code)", "Cannot apply 'CHAR_LENGTH'")]
    [InlineData("CHAR_LENGTH(X'ABCDEF')", "Cannot apply 'CHAR_LENGTH'")]
    [InlineData("UPPER(code)", "Cannot apply 'UPPER'")]
    [InlineData("OCTET_LENGTH(name)", "Cannot apply 'OCTET_LENGTH'")]
    [InlineData("code = 'abc'", "Cannot apply '='")]
    [InlineData("code = name", "Cannot apply '='")]
    [InlineData("X'616263' = '616263'", "Cannot apply '='")]
    [InlineData("code IN ('abc')", "compatible types")]
    [InlineData("name || X'41'", "Cannot apply '||'")]
    [InlineData("COALESCE(code, 'x')", "Illegal mixing of types")]
    [InlineData("REPLACE(code, X'AB', X'01')", "REPLACE over a binary value")]
    [InlineData("LTRIM(code)", "TRIM over a binary value")]
    [InlineData("LEFT(code, -1)", "LEFT of -1")]
    [InlineData("CAST(code AS VARCHAR)", "CAST of a binary value to text")]
    [InlineData("CAST(code AS VARCHAR(2))", "CAST of a binary value to text")]
    [InlineData("CAST(X'616263' AS VARCHAR)", "CAST of a binary value to text")]
    [InlineData("CAST(X'616263' AS CHAR(2))", "CAST of a binary value to text")]
    [InlineData("CAST(name AS VARBINARY)", "BINARY")]
    public async Task Bytes_are_never_read_as_text(string expression, string message)
    {
        foreach (var source in new[] { "poco", "sqlite", "duckdb" })
        {
            await using var engine = await _people.EngineAsync(source);

            var refused = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await PeopleSources.RowsAsync(engine, await engine.PrepareAsync($"SELECT {expression} FROM db.people", ct: Ct)));
            Assert.Contains(message, refused.ToString(), StringComparison.Ordinal);
        }
    }

    private static async Task<string> ColumnAsync(ChalkEngine engine, string expression)
    {
        var statement = await engine.PrepareAsync($"SELECT {expression} AS v FROM db.people ORDER BY id", ct: Ct);
        return string.Join(",", (await PeopleSources.RowsAsync(engine, statement)).Select(r => Shown(r[0])));
    }

    private static async Task<string> OneAsync(ChalkEngine engine, string sql) =>
        string.Join(",", Assert.Single(await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(sql, ct: Ct))).Select(Shown));

    private static string Shown(object? value) => value switch
    {
        null => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };
}
