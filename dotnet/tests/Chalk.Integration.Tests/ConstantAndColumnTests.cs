// Expressions derived from Apache Calcite, licensed under the Apache License 2.0:
//   testkit/src/main/java/org/apache/calcite/test/SqlOperatorTest.java
//   Copyright 2012-2026 The Apache Software Foundation
// The expressions are Calcite's. The expected answers are not, and none is stated: see NOTICE.
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Execution;
using Chalk.Sources;
using Chalk.Sources.Poco;

namespace Chalk.Integration.Tests;

/// <summary>
/// An expression answers alike whether its values are written in the statement or read from a column,
/// under both executors. The planner works out the first with Calcite's evaluator and the executors
/// work out the second, so a filter that compares the two loses rows wherever they differ.
/// </summary>
/// <remarks>
/// No answer is stated here, so one that is wrong both ways passes. Each case is an expression and the
/// values it is over: <c>{0}</c> is the value itself in one statement and a column holding it in the
/// other, whose <c>CASE</c> keeps the planner from seeing through it.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class ConstantAndColumnTests(SharedSidecar sidecar)
{
    private sealed record One(int K);

    /// <summary>
    /// The registered defects, by expression. Each must still differ: one that no longer does is fixed,
    /// and comes off this list.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> KnownDefects = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // A cast to BINARY(n) does not cut a column.
        ["CAST(X'abcdef' AS BINARY(2))"] = "F465",

        // Over a column, neither answers as its own database does.
        ["CONCAT('a', CAST(NULL AS VARCHAR))"] = "F466",
        ["DAYOFWEEK(DATE '2008-02-24')"] = "F466",

        // The planner works out a constant by Calcite's rules, and the column is right.
        ["CAST(U&'\\001F1\\001F' AS INTEGER)"] = "F467",
        ["CAST(U&'\\001F1.5\\001F' AS DOUBLE)"] = "F467",
        ["CAST(U&'\\001F2020-01-02\\001F' AS DATE)"] = "F467",
        ["CAST(.48 AS VARCHAR(10))"] = "F467",
        ["CAST(-0.29 AS VARCHAR(10))"] = "F467",
        ["CAST(1.23E45 AS CHAR(7))"] = "F467",
        ["CAST(-1.20E-07 AS CHAR(7))"] = "F467",
        ["CAST(CAST(0 AS DOUBLE) AS CHAR(3))"] = "F467",
        ["CAST(1.5E10 AS VARCHAR)"] = "F467",
        ["CAST(TRUE AS CHAR(4))"] = "F467",
        ["CAST(FALSE AS VARCHAR(6))"] = "F467",
        ["CAST(FALSE AS VARCHAR(4))"] = "F467",
        ["CAST('abc' AS CHAR)"] = "F467",
        ["CAST('12:42:25.34' AS TIME)"] = "F467",
        ["CAST('1945-02-24 12:42:25.34' AS TIMESTAMP)"] = "F467",
        ["EXTRACT(DOW FROM DATE '2008-02-23')"] = "F467",
        ["EXTRACT(DOW FROM DATE '2008-02-24')"] = "F467",
        ["CHAR_LENGTH('a\U0001F600b')"] = "F467",
        ["UPPER('straße')"] = "F467",
        ["SUBSTRING('a\U0001F600b' FROM 1 FOR 2)"] = "F467",
        ["SAFE_CAST(1.5 AS INTEGER)"] = "F467",

        // The start is past the text's end, or the text is bytes.
        ["POSITION(X'bb' IN X'aabbcc')"] = "F470",
        ["SUBSTRING('abc' FROM 2147483650)"] = "F470",

        // The reference executor joins no bytes.
        ["X'fe' || X'df'"] = "F474",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]

    // Numbers to numbers.
    [InlineData("CAST({0} AS TINYINT)", "-128")]
    [InlineData("CAST({0} AS BIGINT)", "-9223372036854775808")]
    [InlineData("CAST({0} AS DECIMAL(5, 2))", "-999.99")]
    [InlineData("CAST({0} AS INTEGER)", "1.234E3")]
    [InlineData("CAST({0} AS INTEGER)", "-1.25")]
    [InlineData("CAST(CAST({0} AS DOUBLE) AS INTEGER)", "-1.25")]
    [InlineData("CAST({0} AS FLOAT)", "-2.3")]
    [InlineData("CAST({0} AS REAL)", "0E0")]

    // Text to numbers and booleans.
    [InlineData("CAST({0} AS TINYINT)", "'127'")]
    [InlineData("CAST({0} AS INTEGER)", "' -123 '")]
    [InlineData("CAST({0} AS BIGINT)", "'654342432412312'")]
    [InlineData("CAST({0} AS DECIMAL(5, 2))", "'999.99'")]
    [InlineData("CAST({0} AS DECIMAL(2, 1))", "'1.21'")]
    [InlineData("CAST({0} AS DOUBLE)", "'1'")]
    [InlineData("CAST({0} AS BOOLEAN)", "'  tr' || 'Ue'")]
    [InlineData("CAST({0} AS INTEGER)", "U&'\\00091\\0009'")]
    [InlineData("CAST({0} AS INTEGER)", "U&'\\001F1\\001F'")]
    [InlineData("CAST({0} AS DOUBLE)", "U&'\\001F1.5\\001F'")]
    [InlineData("CAST({0} AS DATE)", "U&'\\001F2020-01-02\\001F'")]

    // Numbers and booleans to text.
    [InlineData("CAST({0} AS VARCHAR(3))", "127")]
    [InlineData("CAST({0} AS VARCHAR(11))", "CAST(-2147483648 AS INTEGER)")]
    [InlineData("CAST({0} AS VARCHAR(20))", "CAST(-9223372036854775808 AS BIGINT)")]
    [InlineData("CAST({0} AS CHAR(7))", "CAST(-999.99 AS DECIMAL(5, 2))")]
    [InlineData("CAST({0} AS VARCHAR(10))", "1.29")]
    [InlineData("CAST({0} AS VARCHAR(10))", ".48")]
    [InlineData("CAST({0} AS VARCHAR(10))", "-0.29")]
    [InlineData("CAST({0} AS CHAR(7))", "1.23E45")]
    [InlineData("CAST({0} AS CHAR(7))", "-1.20E-07")]
    [InlineData("CAST({0} AS CHAR(3))", "CAST(0 AS DOUBLE)")]
    [InlineData("CAST({0} AS VARCHAR)", "1.5E10")]
    [InlineData("CAST({0} AS CHAR(4))", "TRUE")]
    [InlineData("CAST({0} AS VARCHAR(6))", "FALSE")]

    // Text cut to a length.
    [InlineData("CAST({0} AS CHAR(2))", "2.523")]
    [InlineData("CAST({0} AS VARCHAR(4))", "1.3243232E0")]
    [InlineData("CAST({0} AS CHAR(2))", "'ABCD'")]
    [InlineData("CAST(CAST({0} AS VARCHAR) AS VARCHAR(3))", "'ABCD'")]
    [InlineData("CAST({0} AS VARCHAR(4))", "FALSE")]
    [InlineData("CAST(CAST({0} AS VARCHAR(10)) AS VARCHAR(6))", "' abc  '")]
    [InlineData("CHAR_LENGTH(CAST({0} AS VARCHAR(3)))", "' x '")]
    [InlineData("CAST({0} AS CHAR)", "'abc'")]
    [InlineData("CAST({0} AS BINARY(2))", "X'abcdef'")]

    // Dates and times.
    [InlineData("CAST({0} AS TIME)", "TIMESTAMP '1945-02-24 12:42:25.34'")]
    [InlineData("CAST({0} AS TIME(2))", "TIME '12:42:25.34'")]
    [InlineData("CAST({0} AS DATE)", "TIMESTAMP '1945-02-24 12:42:25.34'")]
    [InlineData("CAST({0} AS TIMESTAMP)", "DATE '1945-02-24'")]
    [InlineData("CAST({0} AS VARCHAR(8))", "TIME '12:42:25'")]
    [InlineData("CAST({0} AS VARCHAR(19))", "TIMESTAMP '1945-02-24 12:42:25'")]
    [InlineData("CAST({0} AS CHAR(10))", "DATE '1945-02-24'")]
    [InlineData("CAST({0} AS TIME)", "'12:42:25.34'")]
    [InlineData("CAST({0} AS TIME(2))", "'12:42:25.34'")]
    [InlineData("CAST({0} AS TIMESTAMP)", "'1945-02-24 12:42:25.34'")]
    [InlineData("CAST({0} AS TIMESTAMP(2))", "'1945-02-24 12:42:25.34'")]
    [InlineData("CAST({0} AS DATE)", "'1945-02-24'")]
    [InlineData("EXTRACT(YEAR FROM {0})", "DATE '2008-02-23'")]
    [InlineData("EXTRACT(QUARTER FROM {0})", "DATE '2008-02-23'")]
    [InlineData("EXTRACT(DOY FROM {0})", "DATE '2008-02-23'")]
    [InlineData("EXTRACT(DOW FROM {0})", "DATE '2008-02-23'")]
    [InlineData("EXTRACT(DOW FROM {0})", "DATE '2008-02-24'")]
    [InlineData("EXTRACT(EPOCH FROM {0})", "DATE '2008-02-23'")]
    [InlineData("EXTRACT(EPOCH FROM {0})", "TIMESTAMP '2008-02-23 12:34:56'")]
    [InlineData("EXTRACT(HOUR FROM {0})", "TIMESTAMP '1969-12-31 21:13:17.357'")]
    [InlineData("EXTRACT(SECOND FROM {0})", "TIMESTAMP '1969-12-31 21:13:17.357'")]
    [InlineData("EXTRACT(DOY FROM {0})", "TIMESTAMP '1969-12-31 21:13:17.357'")]
    [InlineData("FLOOR({0} TO SECOND)", "TIMESTAMP '2015-02-19 12:34:56.78'")]
    [InlineData("FLOOR({0} TO YEAR)", "DATE '2015-02-19'")]
    [InlineData("CEIL({0} TO MONTH)", "TIMESTAMP '2015-02-19 12:34:56'")]
    [InlineData("CEIL({0} TO YEAR)", "DATE '2015-02-19'")]

    // Arithmetic and rounding.
    [InlineData("ABS({0})", "CAST(-20 AS SMALLINT)")]
    [InlineData("ABS({0})", "-9.32E-2")]
    [InlineData("SIGN({0})", "CAST(-1 AS DECIMAL(1, 0))")]
    [InlineData("MOD({0}, {1})", "-12", "7")]
    [InlineData("MOD({0}, {1})", "12", "-7")]
    [InlineData("MOD({0}, {1})", "CAST(9 AS DECIMAL(2, 0))", "7")]
    [InlineData("MOD({0}, {1})", "4", "CAST(NULL AS TINYINT)")]
    [InlineData("MOD({0}, CASE 'a' WHEN 'a' THEN {1} END)", "3", "0")]
    [InlineData("1 + {0} % 3 % 4 * 14 % 17", "5")]
    [InlineData("CEIL({0})", "-1.7")]
    [InlineData("FLOOR({0})", "CAST(-1.2E0 AS REAL)")]
    [InlineData("ROUND({0}, {1})", "CAST(-42.346 AS DECIMAL(5, 3))", "2")]
    [InlineData("ROUND({0}, {1})", "42", "CAST(2 AS INTEGER)")]
    [InlineData("ROUND({0}, {1})", "43.21", "CAST(NULL AS INTEGER)")]
    [InlineData("TRUNCATE({0}, {1})", "CAST(-42.345 AS DECIMAL(5, 3))", "2")]
    [InlineData("TRUNCATE({0})", "CAST(42.324 AS FLOAT)")]

    // Text.
    [InlineData("{0} || {1}", "'a'", "'b'")]
    [InlineData("{0} || {1}", "'a'", "CAST(NULL AS CHAR(2))")]
    [InlineData("{0} || {1}", "X'fe'", "X'df'")]
    [InlineData("CHAR_LENGTH({0})", "'abc'")]
    [InlineData("CHAR_LENGTH({0})", "'a\U0001F600b'")]
    [InlineData("UPPER({0})", "'a'")]
    [InlineData("UPPER({0})", "'straße'")]
    [InlineData("LOWER({0})", "'A'")]
    [InlineData("POSITION({0} IN {1})", "'b'", "'abc'")]
    [InlineData("POSITION({0} IN {1})", "''", "'abc'")]
    [InlineData("POSITION({0} IN {1})", "X'bb'", "X'aabbcc'")]
    [InlineData("SUBSTRING({0} FROM {1} FOR 2)", "'abc'", "1")]
    [InlineData("SUBSTRING({0} FROM {1})", "'abc'", "2147483650")]
    [InlineData("SUBSTRING({0} FROM {1})", "'abc'", "CAST(NULL AS INTEGER)")]
    [InlineData("SUBSTRING({0} FROM 1 FOR 2)", "'a\U0001F600b'")]
    [InlineData("TRIM(BOTH 'a' FROM {0})", "'aAa'")]
    [InlineData("TRIM(TRAILING 'a' FROM {0})", "'aAa'")]
    [InlineData("REPLACE({0}, 'a', 'ciao')", "'ciAao'")]
    [InlineData("OVERLAY({0} PLACING 'xx' FROM {1} FOR 3)", "'abcdef'", "2")]
    public Task A_constant_and_a_column_answer_alike(string expression, params string[] values) => AlikeAsync(null, expression, values);

    /// <summary>The same, of a function from a library.</summary>
    [Theory]
    [InlineData("BIG_QUERY", "SAFE_CAST({0} AS INTEGER)", "1.5")]
    [InlineData("BIG_QUERY", "SAFE_CAST({0} AS INTEGER)", "'x'")]
    [InlineData("BIG_QUERY", "SUBSTR({0}, {1}, 2)", "'abc'", "2")]
    [InlineData("MYSQL", "DAYOFWEEK({0})", "DATE '2008-02-24'")]
    [InlineData("POSTGRESQL", "CONCAT({0}, {1})", "'a'", "CAST(NULL AS VARCHAR)")]
    [InlineData("POSTGRESQL", "CONCAT({0}, {1})", "'a'", "'b'")]
    public Task A_library_function_answers_alike(string library, string expression, params string[] values) => AlikeAsync(library, expression, values);

    private async Task AlikeAsync(string? library, string expression, string[] values)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var written = string.Format(CultureInfo.InvariantCulture, expression, values);
        var read = string.Format(CultureInfo.InvariantCulture, expression, [.. values.Select((_, i) => (object)$"t.v{i}")]);
        var held = string.Join(", ", values.Select((v, i) => $"CASE WHEN k = 1 THEN {v} END AS v{i}"));

        List<string> answers = [];
        foreach (var executor in new[] { ExecutionEngine.Vectorised, ExecutionEngine.Reference })
        {
            await using var engine = await ChalkEngine.CreateAsync(
                new ChalkEngineOptions
                {
                    ContextId = "constant-and-column",
                    Sources = [new PocoSourceBuilder("db", "db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("one", [new One(1)]).Build()],
                    Planner = sidecar.CreatePlanner(),
                    Execution = new ExecutionOptions { Engine = executor },
                },
                Ct);
            answers.Add(await AnswerAsync(engine, $"SELECT {written}", library));
            answers.Add(await AnswerAsync(engine, $"SELECT {read} FROM (SELECT {held} FROM db.one) AS t", library));
        }

        var alike = answers.Distinct(StringComparer.Ordinal).Count() == 1;
        var said = $"{written} is {answers[0]} as a constant and {answers[1]} over a column; by the reference executor, {answers[2]} and {answers[3]}.";
        if (KnownDefects.TryGetValue(written, out var registered))
        {
            Assert.False(alike, $"{registered} no longer shows here, so take it off {nameof(KnownDefects)}. {said}");
            return;
        }

        Assert.True(alike, said);
    }

    /// <summary>The one value, or that the statement failed when it ran. One that does not plan is a mistake in the case.</summary>
    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql, string? library)
    {
        var statement = await engine.PrepareAsync(sql, new PrepareOptions { Libraries = library is null ? [] : [SqlLibrary.Named(library)] }, Ct);
        try
        {
            return Shown(Assert.Single(await PeopleSources.RowsAsync(engine, statement))[0]);
        }
        catch (ExecutionException)
        {
            return "a failure";
        }
    }

    private static string Shown(object? value) => value switch
    {
        null => "NULL",
        byte[] bytes => Convert.ToHexString(bytes),
        DateOnly or DateTime or TimeOnly => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => $"'{value}'",
    };
}
