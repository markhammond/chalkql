using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Execution;
using Chalk.Sources;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// D417: <c>X'ABCDEF'</c> is three bytes on every source, however its database writes them, and the
/// functions over a binary value count and join its bytes. D416: a cast between bytes and text is
/// UTF-8 both ways, and nothing reads bytes as text without one.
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
            ("CAST(code AS BLOB)", "ABCDEF,AB,616263,00CD00,,CDCDABCD,NULL"),
            ("CAST(NULL AS BLOB)", "NULL,NULL,NULL,NULL,NULL,NULL,NULL"),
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
    /// <c>POSITION</c> and <c>OVERLAY</c> over bytes, against a model of them written out here, in a select
    /// list and in a filter, on every source under each executor. The values hold bytes that are no
    /// UTF-8, zero bytes, and matches that overlap; the needles are of none, one and several, longer
    /// than the value, and NULL.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Position_and_overlay_answer_alike_everywhere(string source)
    {
        byte[]?[] codes = [[0xAB, 0xCD, 0xEF], [0xAB], [0x61, 0x62, 0x63], [0x00, 0xCD, 0x00], [], [0xCD, 0xCD, 0xAB, 0xCD], null];
        byte[]?[] others = [[], [0x00], [0x80], [0xCD], [0xCD, 0xCD], [0xAB, 0xCD], [0x62, 0x63], [0xFF, 0xFE, 0x00, 0x80, 0xC3], null];
        var asked = new List<(string Call, Func<byte[], object?> Model)>();
        foreach (var other in others)
        {
            var written = other is null ? "CAST(NULL AS VARBINARY)" : $"X'{Convert.ToHexString(other)}'";
            asked.Add(($"POSITION({written} IN code)", code => other is null ? null : Position(other, code)));
            asked.Add(($"POSITION(code IN {written})", code => other is null ? null : Position(code, other)));
            asked.Add(($"POSITION(X'CD' IN code || {written})", code => other is null ? null : Position([0xCD], [.. code, .. other])));
            foreach (var (from, count) in new (int From, int? Count)[] { (1, null), (1, 0), (2, 1), (2, 9), (3, 0), (9, 2) })
            {
                asked.Add((
                    $"OVERLAY(code PLACING {written} FROM {from}{(count is null ? "" : $" FOR {count}")})",
                    code => other is null ? null : Overlay(code, other, from, count ?? other.Length)));
            }
        }

        asked.Add(("OVERLAY(code PLACING code FROM 2 FOR 1)", code => Overlay(code, code, 2, 1)));
        asked.Add(("OVERLAY(code PLACING X'FF' FROM id)", code => Overlay(code, [0xFF], Array.FindIndex(codes, c => ReferenceEquals(c, code)) + 1, 1)));
        asked.Add(("POSITION(SUBSTRING(code FROM 2 FOR 1) IN code)", code => Position(code.Length > 1 ? [code[1]] : [], code)));

        foreach (var executor in new[] { ExecutionEngine.Vectorised, ExecutionEngine.Reference })
        {
            await using var engine = await _people.EngineAsync(source, executor);
            foreach (var chunk in asked.Chunk(12))
            {
                var list = string.Join(", ", chunk.Select((c, i) => $"{c.Call} AS c{i}"));
                var rows = await PeopleSources.RowsAsync(engine, await engine.PrepareAsync($"SELECT {list} FROM db.people ORDER BY id", Options(executor), Ct));
                for (var i = 0; i < chunk.Length; i++)
                {
                    var expected = codes.Select(code => Shown(code is null ? null : chunk[i].Model(code)));
                    Assert.Equal((executor, chunk[i].Call, string.Join(",", expected)), (executor, chunk[i].Call, string.Join(",", rows.Select(r => Shown(r[i])))));
                }
            }

            var sent = new List<string>();
            foreach (var (call, model) in asked)
            {
                var answer = model(codes[0]!);
                if (answer is null)
                {
                    continue;
                }

                var kept = codes.Select((code, i) => (code, Id: i + 1))
                    .Where(c => c.code is not null && Shown(model(c.code)) == Shown(answer)).Select(c => c.Id);
                var compared = answer is byte[] bytes ? $"X'{Convert.ToHexString(bytes)}'" : Shown(answer);
                var statement = await engine.PrepareAsync($"SELECT id FROM db.people WHERE {call} = {compared}", Options(executor), Ct);
                var ids = (await PeopleSources.RowsAsync(engine, statement)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).Order();
                Assert.Equal((executor, call, string.Join(",", kept)), (executor, call, string.Join(",", ids)));
                sent.AddRange(PeopleSources.Sent(statement).Where(sql => sql.Contains("WHERE", StringComparison.Ordinal)).Select(_ => call));
            }

            // PostgreSQL, MySQL and SQLite find bytes as ChalkQL does, and are asked. DuckDB has no POSITION of a
            // blob, and an OVERLAY is worked out in the host whatever the source.
            var asksTheDatabase = executor == ExecutionEngine.Vectorised && source is ("postgres" or "sqlite");
            Assert.Equal(asksTheDatabase, sent.Contains("POSITION(X'CD' IN code)"));
            Assert.DoesNotContain(sent, call => call.StartsWith("OVERLAY", StringComparison.Ordinal));
        }

        static int Position(byte[] needle, byte[] value)
        {
            for (var at = 0; at + needle.Length <= value.Length; at++)
            {
                if (value.AsSpan(at, needle.Length).SequenceEqual(needle))
                {
                    return at + 1;
                }
            }

            return 0;
        }

        static byte[] Overlay(byte[] value, byte[] placed, int from, int count) =>
            [.. value.Take(from - 1), .. placed, .. value.Skip(from - 1 + count)];
    }

    /// <summary>
    /// The bytes are the text's UTF-8, whichever database holds them and whichever executor reads them.
    /// PostgreSQL would answer <c>\xabcdef</c> and DuckDB <c>\xAB\xCD\xEF</c>, so neither is asked.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_cast_between_bytes_and_text_is_utf8(string source)
    {
        foreach (var executor in new[] { ExecutionEngine.Vectorised, ExecutionEngine.Reference })
        {
            await using var engine = await _people.EngineAsync(source, executor);
            foreach (var (call, expected) in new[]
            {
                ("CAST(name AS VARBINARY)", "534D495448,6162,616263,61F09F98806263,,20782079,NULL"),
                ("CAST(name AS BLOB)", "534D495448,6162,616263,61F09F98806263,,20782079,NULL"),

                // Cut to bytes, which may be part of a character.
                ("CAST(name AS VARBINARY(2))", "534D,6162,6162,61F0,,2078,NULL"),
                ("OCTET_LENGTH(name)", "5,2,3,7,0,4,NULL"),
                ("CHAR_LENGTH(name)", "5,2,3,4,0,4,NULL"),
                ("CAST(CAST(name AS VARBINARY) AS VARCHAR)", "SMITH,ab,abc,a\U0001F600bc,, x y,NULL"),
                ("CAST(CAST(name AS BLOB) AS TEXT)", "SMITH,ab,abc,a\U0001F600bc,, x y,NULL"),

                // Cut to characters, once read.
                ("CAST(CAST(name AS VARBINARY) AS VARCHAR(2))", "SM,ab,ab,a\U0001F600,, x,NULL"),
                ("CAST(CASE WHEN id IN (3, 5) THEN code END AS VARCHAR)", "NULL,NULL,abc,NULL,,NULL,NULL"),
                ("CAST(name AS VARBINARY) || X'FF'", "534D495448FF,6162FF,616263FF,61F09F98806263FF,FF,20782079FF,NULL"),
                ("CASE WHEN CAST(name AS VARBINARY) = code THEN 1 ELSE 0 END", "0,0,1,0,1,0,0"),
            })
            {
                Assert.Equal((executor, call, expected), (executor, call, await ColumnAsync(engine, call, Options(executor))));
            }

            Assert.Equal("3,5", string.Join(",", (await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(
                "SELECT id FROM db.people WHERE CAST(name AS VARBINARY) = code ORDER BY id", Options(executor), Ct))).Select(r => Shown(r[0]))));

            // 00CD00 holds a byte that starts a character and is followed by none that continues it.
            foreach (var call in new[] { "CAST(code AS VARCHAR)", "CAST(code AS VARCHAR(1))", "UPPER(CAST(code AS TEXT))" })
            {
                var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await ColumnAsync(engine, call, Options(executor)));
                var cause = Causes(refused).OfType<InvalidUtf8Exception>().First();
                Assert.Contains("CAST of a binary value to text", cause.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("ABCDEF", refused.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            // The two ways to ask for NULL that the message and the documentation name.
            foreach (var (safely, library) in new[] { ("SAFE_CAST", SqlLibrary.BigQuery), ("TRY_CAST", SqlLibrary.Mssql) })
            {
                foreach (var (cast, expected) in new[]
                {
                    ("(code AS VARCHAR)", "NULL,NULL,abc,NULL,,NULL,NULL"),
                    ("(code AS VARCHAR(2))", "NULL,NULL,ab,NULL,,NULL,NULL"),
                    ("(name AS VARBINARY(1))", "53,61,61,61,,20,NULL"),
                })
                {
                    var call = safely + cast;
                    var rows = await PeopleSources.RowsAsync(
                        engine, await engine.PrepareAsync($"SELECT {call} AS v FROM db.people ORDER BY id", Options(executor, library), Ct));
                    Assert.Equal((executor, call, expected), (executor, call, string.Join(",", rows.Select(r => Shown(r[0])))));
                }
            }
        }
    }

    /// <summary>
    /// A cast to bytes with no length keeps every byte: SQL Server's <c>VARBINARY</c> alone keeps 30, and an
    /// Oracle <c>RAW</c> has at most 2,000 or 32,767.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_cast_with_no_length_cuts_nothing(string source)
    {
        await using var engine = await _people.EngineAsync(source);
        var bytes = Enumerable.Range(0, 40_000).Select(i => (byte)(i * 7)).ToArray();
        foreach (var type in new[] { "BLOB", "blob", "VARBINARY" })
        {
            var statement = await engine.PrepareAsync(
                $"SELECT CAST(@b AS {type}) AS b, OCTET_LENGTH(CAST(@b AS {type})) AS n, CAST(X'{Convert.ToHexString(bytes)}' AS {type}) AS c, "
                + $"CAST(code || CAST(@b AS {type}) AS {type}) AS j FROM db.people WHERE id = 1",
                ct: Ct);
            var row = Assert.Single(await PeopleSources.RowsAsync(engine, statement, new { b = bytes }));

            Assert.Equal(bytes, row[0]);
            Assert.Equal(bytes.Length, Convert.ToInt32(row[1], CultureInfo.InvariantCulture));
            Assert.Equal(bytes, row[2]);
            Assert.Equal([0xAB, 0xCD, 0xEF, .. bytes], (byte[])row[3]!);
        }
    }

    /// <summary>What the planner works out for a constant, it works out as UTF-8 and not as hexadecimal digits.</summary>
    [Theory]
    [InlineData("CAST(X'616263' AS VARCHAR)", "abc")]
    [InlineData("CAST(X'61F09F98806263' AS VARCHAR(2))", "a\U0001F600")]
    [InlineData("CAST(X'' AS VARCHAR)", "")]
    [InlineData("CAST('a\U0001F600' AS VARBINARY)", "61F09F9880")]
    [InlineData("CAST('a\U0001F600' AS BLOB)", "61F09F9880")]
    [InlineData("CAST('a\U0001F600' AS VARBINARY(3))", "61F09F")]
    [InlineData("OCTET_LENGTH('a\U0001F600')", "5")]
    [InlineData("CAST(LEFT(X'616263', 2) AS VARCHAR)", "ab")]
    [InlineData("CAST('ab' || 'c' AS VARBINARY) = X'616263'", "True")]
    [InlineData("SAFE_CAST(X'AB' AS VARCHAR)", "NULL")]
    [InlineData("SAFE_CAST(X'61' AS VARCHAR)", "a")]
    [InlineData("TRY_CAST(X'AB' AS VARCHAR)", "NULL")]
    [InlineData("TRY_CAST(X'61' AS VARCHAR)", "a")]
    [InlineData("CAST(X'AB' AS VARCHAR)", null)]
    [InlineData("CAST(X'61AB' AS VARCHAR(1))", null)]
    public async Task A_constant_cast_between_bytes_and_text_is_utf8(string call, string? expected)
    {
        foreach (var executor in new[] { ExecutionEngine.Vectorised, ExecutionEngine.Reference })
        {
            await using var engine = await _people.EngineAsync("poco", executor);
            var options = Options(executor, SqlLibrary.BigQuery, SqlLibrary.Mssql);
            async Task<string> Answer(string sql) =>
                Shown(Assert.Single(await PeopleSources.RowsAsync(engine, await engine.PrepareAsync(sql, options, Ct)))[0]);

            foreach (var sql in new[] { $"SELECT {call} AS v", $"SELECT {call} AS v FROM db.people WHERE id = 1" })
            {
                if (expected is null)
                {
                    var refused = await Assert.ThrowsAnyAsync<Exception>(() => Answer(sql));
                    Assert.Contains(Causes(refused), e => e is InvalidUtf8Exception);
                }
                else
                {
                    Assert.Equal((executor, sql, expected), (executor, sql, await Answer(sql)));
                }
            }
        }
    }

    /// <summary>
    /// MySQL's, BigQuery's and Oracle's <c>CONCAT</c> join bytes as they join text, and treat a NULL alike.
    /// PostgreSQL's and SQL Server's take text alone. None mixes the two, as <c>||</c> does not.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_librarys_CONCAT_joins_bytes(string source)
    {
        foreach (var executor in new[] { ExecutionEngine.Vectorised, ExecutionEngine.Reference })
        {
            await using var engine = await _people.EngineAsync(source, executor);
            foreach (var (library, skipsNull) in new[]
            {
                (SqlLibrary.Mysql, false), (SqlLibrary.BigQuery, false), (SqlLibrary.Oracle, true),
            })
            {
                var options = Options(executor, library);
                foreach (var (call, joined) in new[]
                {
                    ("CONCAT(code, X'01')", skipsNull ? "COALESCE(code, X'') || X'01'" : "code || X'01'"),
                    ("CONCAT(X'AB', X'CD')", "X'ABCD'"),
                })
                {
                    var rows = await PeopleSources.RowsAsync(
                        engine, await engine.PrepareAsync($"SELECT {call} AS a, {joined} AS b FROM db.people ORDER BY id", options, Ct));
                    Assert.Equal(7, rows.Count);
                    Assert.All(rows, row => Assert.Equal((executor, library, call, Shown(row[1])), (executor, library, call, Shown(row[0]))));
                }
            }

            foreach (var (library, call) in new[]
            {
                (SqlLibrary.Mysql, "CONCAT(code, 'a')"), (SqlLibrary.BigQuery, "CONCAT(name, X'01')"), (SqlLibrary.Oracle, "CONCAT(code, 'a')"),
                (SqlLibrary.Postgresql, "CONCAT(code, 'a')"), (SqlLibrary.Postgresql, "CONCAT(code, X'01')"), (SqlLibrary.Mssql, "CONCAT(code, X'01')"),
            })
            {
                var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await engine.PrepareAsync($"SELECT {call} AS a FROM db.people", Options(executor, library), Ct));
                Assert.Contains("write CAST(b AS VARCHAR)", refused.Message, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// Bytes are not text without a cast. <c>CHAR_LENGTH(X'ABCDEF')</c> was 6, the number of its hexadecimal
    /// digits, and over a column each database was asked for the length of a text of its own.
    /// </summary>
    [Theory]
    [InlineData("CHAR_LENGTH(code)", "Cannot apply 'CHAR_LENGTH'")]
    [InlineData("CHAR_LENGTH(X'ABCDEF')", "Cannot apply 'CHAR_LENGTH'")]
    [InlineData("UPPER(code)", "Cannot apply 'UPPER'")]
    [InlineData("LOWER(code)", "Cannot apply 'LOWER'")]
    [InlineData("TRIM(code)", "TRIM")]
    [InlineData("code LIKE 'a%'", "Cannot apply 'LIKE'")]
    [InlineData("code = 'abc'", "write CAST(b AS VARCHAR) to read bytes as UTF-8 text, or CAST(t AS VARBINARY)")]
    [InlineData("code = name", "write CAST(b AS VARCHAR)")]
    [InlineData("CAST(code AS BLOB) = name", "'<VARBINARY> = <VARCHAR")]
    [InlineData("UPPER(CAST(code AS BLOB))", "write CAST(b AS VARCHAR)")]
    [InlineData("X'616263' = '616263'", "Cannot apply '='")]
    [InlineData("code IN ('abc')", "VARBINARY and CHAR(3). Bytes and text are kept apart: write CAST(b AS VARCHAR)")]
    [InlineData("name IN ('abc', X'61')", "The values of an IN")]
    [InlineData("name || X'41'", "write CAST(b AS VARCHAR)")]
    [InlineData("COALESCE(code, 'x')", "The values of a CASE or COALESCE are of types VARBINARY and CHAR(1)")]
    [InlineData("CASE WHEN id = 1 THEN name WHEN id = 2 THEN X'01' END", "write CAST(b AS VARCHAR)")]
    [InlineData("NULLIF(code, 'x')", "write CAST(b AS VARCHAR)")]
    [InlineData("REPLACE(code, X'AB', X'01')", "REPLACE over a binary value")]
    [InlineData("LTRIM(code)", "TRIM over a binary value")]
    [InlineData("RTRIM(code)", "TRIM over a binary value")]
    [InlineData("LEFT(code, -1)", "LEFT of -1")]
    [InlineData("CAST(code AS INTEGER)", "Cast")]
    [InlineData("CAST(qty AS VARBINARY)", "Cast")]
    public async Task Bytes_are_not_text_without_a_cast(string expression, string message)
    {
        foreach (var source in new[] { "poco", "sqlite", "duckdb" })
        {
            await using var engine = await _people.EngineAsync(source);

            var refused = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await PeopleSources.RowsAsync(engine, await engine.PrepareAsync($"SELECT {expression} FROM db.people", ct: Ct)));
            Assert.Contains(message, refused.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>The reference executor runs a plan that pushes nothing, so its answers are its own.</summary>
    private static PrepareOptions Options(ExecutionEngine executor, params SqlLibrary[] libraries) => new()
    {
        Pushdown = executor == ExecutionEngine.Reference ? PushdownLevel.None : PushdownLevel.Full,
        Libraries = libraries,
    };

    private static IEnumerable<Exception> Causes(Exception error)
    {
        for (var at = error; at is not null; at = at.InnerException)
        {
            yield return at;
        }
    }

    private static async Task<string> ColumnAsync(ChalkEngine engine, string expression, PrepareOptions? options = null)
    {
        var statement = await engine.PrepareAsync($"SELECT {expression} AS v FROM db.people ORDER BY id", options, Ct);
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
