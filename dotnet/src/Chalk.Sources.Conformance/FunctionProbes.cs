using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Conformance;

/// <summary>
/// The scalar functions a source may declare beyond those every SQL engine spells alike (F323). Each
/// is asked at the edges where a database was measured to disagree with Chalk, in the words the
/// planner writes for the dialect, and a function the source does not declare is not asked.
/// </summary>
/// <remarks>
/// The spellings are the planner's, held in common with <c>chalk.planner.plan.ChalkSqlDialects</c>
/// as <see cref="DialectProbes"/> holds the integer division: a dialect profile has no field for
/// them, so both name the dialect. A dialect outside the three is asked in the ANSI words the
/// planner writes for it.
/// </remarks>
internal static class FunctionProbes
{
    public static async Task<IReadOnlyList<ConformanceFinding>> RunAsync(
        ConformanceContext context, CancellationToken ct) =>
    [
        await PositionAsync(context, ct).ConfigureAwait(false),
        await ReplaceAsync(context, ct).ConfigureAwait(false),
        await AffixAsync(context, ct).ConfigureAwait(false),
        await OneSidedTrimAsync(context, ct).ConfigureAwait(false),
        await PowerAsync(context, ct).ConfigureAwait(false),
        await ExpAsync(context, ct).ConfigureAwait(false),
        await TruncateAsync(context, ct).ConfigureAwait(false),
        .. await BitsAsync(context, ct).ConfigureAwait(false),
        .. context.Profile.BinaryFunctionsCountBytes
            ? [await BinaryAsync(context, ct).ConfigureAwait(false)]
            : Array.Empty<ConformanceFinding>(),
    ];

    /// <summary>One value a probe asks for: the SQL, the type to read it as, and Chalk's answer.</summary>
    private readonly record struct Case(string Sql, ChalkType Type, string Expected);

    private static Task<ConformanceFinding> PositionAsync(ConformanceContext context, CancellationToken ct)
    {
        var sqlite = Is(context, "sqlite");
        string Position(string needle, string text) =>
            sqlite ? $"INSTR({text}, {needle})" : $"POSITION({needle} IN {text})";
        return CheckAsync(
            context,
            "POSITION by code point",
            [FunctionId.Position],
            "counts code points and compares case, as Chalk does",
            [
                // ü, z, a musical symbol outside the Basic Multilingual Plane, a: b is the fifth.
                new($"CAST({Position("'b'", "'üz\U0001D11Eab'")} AS BIGINT)", ChalkType.Int64(true), "5"),
                new($"CAST({Position("'B'", "'ab'")} AS BIGINT)", ChalkType.Int64(true), "0"),
                new($"CAST({Position("''", "'ab'")} AS BIGINT)", ChalkType.Int64(true), "1"),
            ],
            ct);
    }

    private static Task<ConformanceFinding> ReplaceAsync(ConformanceContext context, CancellationToken ct) =>
        CheckAsync(
            context,
            "REPLACE",
            [FunctionId.Replace],
            "replaces what matches exactly, and leaves the text alone for an empty search",
            [
                new("REPLACE('aAa', 'a', 'x')", ChalkType.String(true), "xAx"),
                new("REPLACE('ab', '', 'q')", ChalkType.String(true), "ab"),
            ],
            ct);

    private static Task<ConformanceFinding> AffixAsync(ConformanceContext context, CancellationToken ct)
    {
        string Test(string text, string affix, bool prefix) =>
            $"CASE WHEN {AffixTest(context, $"'{text}'", affix, prefix)} THEN 1 ELSE 0 END";
        List<Case> cases =
        [
            new(Test("Alpha", "al", prefix: true), ChalkType.Int64(true), "0"),
            new(Test("a*b", "a*", prefix: true), ChalkType.Int64(true), "1"),
            new(Test("a%b", "a_", prefix: true), ChalkType.Int64(true), "0"),
            new(Test("ab", "", prefix: true), ChalkType.Int64(true), "1"),
            new(Test("x_y", "_y", prefix: false), ChalkType.Int64(true), "1"),
            new(Test("xay", "_y", prefix: false), ChalkType.Int64(true), "0"),
        ];
        if (Is(context, "sqlite"))
        {
            // A prefix that is not a literal is a range in SQLite, bounded by the prefix and the byte
            // FF, which UTF-8 never uses. Text that goes on past the prefix with U+10FFFF, the last
            // code point, is inside it, and text past the prefix's last character is not, where
            // SQLite compares bytes.
            string Range(string text, string prefix) =>
                $"CASE WHEN {text} >= {prefix} AND {text} < {prefix} || CAST(X'FF' AS VARCHAR) THEN 1 ELSE 0 END";
            cases.Add(new(Range("'Al\U0010FFFFx'", "'Al'"), ChalkType.Int64(true), "1"));
            cases.Add(new(Range("'Am'", "'Al'"), ChalkType.Int64(true), "0"));
            cases.Add(new(Range("'al'", "'Al'"), ChalkType.Int64(true), "0"));
        }

        return CheckAsync(
            context,
            "STARTS_WITH and ENDS_WITH",
            [FunctionId.StartsWith, FunctionId.EndsWith],
            "compare case, and read a wildcard in the text as itself, as Chalk does",
            cases,
            ct);
    }

    /// <summary>
    /// <c>STARTS_WITH(text, 'affix')</c> as the planner writes it for the dialect, the affix a
    /// literal: <c>GLOB</c> in SQLite, an escaped <c>LIKE</c> in PostgreSQL, the function itself
    /// elsewhere.
    /// </summary>
    private static string AffixTest(ConformanceContext context, string text, string affix, bool prefix)
    {
        if (Is(context, "sqlite"))
        {
            var glob = affix.Replace("[", "[[]", StringComparison.Ordinal)
                .Replace("*", "[*]", StringComparison.Ordinal)
                .Replace("?", "[?]", StringComparison.Ordinal);
            return $"({text} GLOB '{(prefix ? glob + "*" : "*" + glob)}')";
        }

        if (Is(context, "postgresql") || Is(context, "postgres"))
        {
            var like = affix.Replace("!", "!!", StringComparison.Ordinal)
                .Replace("%", "!%", StringComparison.Ordinal)
                .Replace("_", "!_", StringComparison.Ordinal);
            return $"({text} LIKE '{(prefix ? like + "%" : "%" + like)}' ESCAPE '!')";
        }

        return $"{(prefix ? "STARTS_WITH" : "ENDS_WITH")}({text}, '{affix}')";
    }

    private static Task<ConformanceFinding> OneSidedTrimAsync(ConformanceContext context, CancellationToken ct)
    {
        var sqlite = Is(context, "sqlite");
        string Trim(string side, string text) =>
            sqlite ? $"{(side == "LEADING" ? "LTRIM" : "RTRIM")}({text})" : $"TRIM({side} ' ' FROM {text})";
        return CheckAsync(
            context,
            "LTRIM and RTRIM",
            [FunctionId.Ltrim, FunctionId.Rtrim],
            "remove the space alone, leaving a tab, as Chalk does",
            [
                new(Trim("LEADING", "' \tx '"), ChalkType.String(true), "\tx "),
                new(Trim("TRAILING", "' x\t '"), ChalkType.String(true), " x\t"),
            ],
            ct);
    }

    private static Task<ConformanceFinding> PowerAsync(ConformanceContext context, CancellationToken ct)
    {
        var number = context.Column("int_value");
        return CheckAsync(
            context,
            "POWER at its edges",
            [FunctionId.Power],
            "NaN for a negative to a fractional power and infinity for zero to a negative one, as "
            + "IEEE 754 and Chalk give",
            [
                new($"POWER(CAST({number} AS DOUBLE PRECISION), 0.5)", ChalkType.Float64(true), "NaN"),
                new($"POWER(CAST({number} + 7 AS DOUBLE PRECISION), -1)", ChalkType.Float64(true), "Infinity"),
            ],
            ct);
    }

    private static Task<ConformanceFinding> ExpAsync(ConformanceContext context, CancellationToken ct)
    {
        var number = context.Column("int_value");
        return CheckAsync(
            context,
            "EXP on overflow",
            [FunctionId.Exp],
            "infinity for a result too large for a double, as Chalk gives",
            [new($"EXP(CAST(-{number} * 200 AS DOUBLE PRECISION))", ChalkType.Float64(true), "Infinity")],
            ct);
    }

    /// <summary>
    /// D388: <c>TRUNCATE</c> towards zero, over a decimal to a digit count, none and a negative one,
    /// and over a double to none, which is what the planner sends. PostgreSQL and DuckDB spell it
    /// <c>trunc</c>, and so does Oracle, where the planner sends it over a decimal only (design 93),
    /// so only those cases are asked, read back through a <c>BINARY_DOUBLE</c>.
    /// </summary>
    private static Task<ConformanceFinding> TruncateAsync(ConformanceContext context, CancellationToken ct)
    {
        var number = context.Column("int_value");
        var oracle = Is(context, "oracle");
        var trunc = oracle || Is(context, "postgresql") || Is(context, "postgres") || Is(context, "duckdb");
        string Truncate(string operands) => trunc ? $"TRUNC({operands})" : $"TRUNCATE({operands})";
        var decimalValue = $"CAST({number} AS DECIMAL(10,4))";
        var asDouble = oracle ? "BINARY_DOUBLE" : "DOUBLE PRECISION";
        List<Case> cases =
        [
            // -7 * 0.25 is -1.75, and -7 * -1000 - 250 is 6750; read as doubles, so a decimal's
            // scale does not show.
            new($"CAST({Truncate($"{decimalValue} * 0.25, 1")} AS {asDouble})", ChalkType.Float64(true), "-1.7"),
            new($"CAST({Truncate($"{decimalValue} * 0.25")} AS {asDouble})", ChalkType.Float64(true), "-1"),
            new($"CAST({Truncate($"{decimalValue} * -1000 - 250, -2")} AS {asDouble})", ChalkType.Float64(true), "6700"),
        ];
        if (!oracle)
        {
            cases.Add(new(Truncate($"CAST({number} AS DOUBLE PRECISION) / 4"), ChalkType.Float64(true), "-1"));
            cases.Add(new(Truncate($"CAST({number} AS DOUBLE PRECISION) / 14"), ChalkType.Float64(true), "-0"));
        }

        return CheckAsync(
            context,
            "TRUNCATE towards zero",
            [FunctionId.Truncate],
            oracle
                ? "drops a decimal's digits past the count towards zero, as Chalk does"
                : "drops a decimal's digits past the count and a double's fraction towards zero, as Chalk does",
            cases,
            ct);
    }

    /// <summary>
    /// The bitwise functions (D434), one finding for each, over the row whose <c>int_value</c> is -7: the
    /// sign's bit is a bit like the others, and the answer has a sign.
    /// </summary>
    private static async Task<IReadOnlyList<ConformanceFinding>> BitsAsync(ConformanceContext context, CancellationToken ct)
    {
        var number = context.Column("int_value");
        var mysql = Is(context, "mysql");
        string Signed(string sql) => mysql ? $"CAST({sql} AS SIGNED)" : sql;
        string Pair(string sign, string a, string b) => Signed($"({a} {sign} {b})");
        string Xor(string a, string b) => Is(context, "duckdb") ? $"XOR({a}, {b})" : Pair(mysql ? "^" : "#", a, b);
        string And(string a, string b) => Is(context, "oracle") ? $"BITAND({a}, {b})" : Pair("&", a, b);
        Task<ConformanceFinding> Check(FunctionId function, string name, params Case[] cases) =>
            CheckAsync(context, name, [function], "works bit by bit, the sign's included, as Chalk does", cases, ct);
        Case Is64(string sql, string expected) => new(sql, ChalkType.Int64(true), expected);
        return
        [
            await Check(
                FunctionId.BitAnd, "BITAND", Is64(And(number, "12"), "8"), Is64(And(number, "-2"), "-8"),
                Is64(And("9223372036854775807", number), "9223372036854775801"),
                Is64(And(number, "NULL"), "NULL")).ConfigureAwait(false),
            await Check(
                FunctionId.BitOr, "BITOR", Is64(Pair("|", number, "4"), "-3"), Is64(Pair("|", "8", "3"), "11"),
                Is64(Pair("|", "NULL", number), "NULL")).ConfigureAwait(false),
            await Check(
                FunctionId.BitXor, "BITXOR", Is64(Xor(number, "5"), "-4"), Is64(Xor(number, "-7"), "0"),
                Is64(Xor(number, "NULL"), "NULL")).ConfigureAwait(false),
            await Check(
                FunctionId.BitNot, "BITNOT", Is64(Signed($"(~ {number})"), "6"), Is64(Signed("(~ 0)"), "-1")).ConfigureAwait(false),
        ];
    }

    /// <summary>
    /// D416: what <c>BinaryFunctionsCountBytes</c> claims of the declared functions, over bytes written as
    /// the planner writes them, and that two binary values compare byte by byte from the left, each byte a
    /// number from 0 to 255.
    /// </summary>
    private static Task<ConformanceFinding> BinaryAsync(ConformanceContext context, CancellationToken ct)
    {
        string Bytes(string hex) => Is(context, "mssql") ? $"0x{hex}" : $"X'{hex}'";
        Case Holds(string condition) => new($"CASE WHEN {condition} THEN 1 ELSE 0 END", ChalkType.Int64(true), "1");
        List<Case> cases = [Holds($"{Bytes("7F")} < {Bytes("80")}"), Holds($"{Bytes("AB")} < {Bytes("AB00")}")];
        var asked = new List<FunctionId>();
        void Ask(FunctionId function, params string[] conditions)
        {
            if (context.Capabilities.PushableFunctions.Contains(function))
            {
                asked.Add(function);
                cases.AddRange(conditions.Select(Holds));
            }
        }

        Ask(FunctionId.OctetLength, $"OCTET_LENGTH({Bytes("ABCDEF")}) = 3", $"OCTET_LENGTH({Bytes("00")}) = 1");
        Ask(FunctionId.Substring, $"SUBSTRING({Bytes("ABCDEF")} FROM 2 FOR 1) = {Bytes("CD")}");
        Ask(FunctionId.Position, $"POSITION({Bytes("CD")} IN {Bytes("ABCDEF")}) = 2", $"POSITION({Bytes("BC")} IN {Bytes("ABCDEF")}) = 0");
        Ask(FunctionId.Concat, $"{Bytes("AB")} || {Bytes("CD")} = {Bytes("ABCD")}");
        return CheckAsync(
            context,
            "functions over binary values",
            asked.Count == 0 ? [FunctionId.OctetLength] : asked,
            "BinaryFunctionsCountBytes: they work in bytes, as Chalk's do, and binary values compare byte by byte, each from 0 to 255",
            cases,
            ct,
            "Clear the claim with WithBinaryFunctionsCountBytes(false)");
    }

    /// <summary>
    /// Asks every case in one statement, over the row whose <c>int_value</c> is -7, and compares the
    /// answers with Chalk's. Not declared is skipped; an error, where Chalk answers, is a failure.
    /// </summary>
    private static async Task<ConformanceFinding> CheckAsync(
        ConformanceContext context,
        string subject,
        IReadOnlyList<FunctionId> functions,
        string claim,
        IReadOnlyList<Case> cases,
        CancellationToken ct,
        string? advice = null)
    {
        var declared = functions.Where(context.Capabilities.PushableFunctions.Contains).ToList();
        var names = string.Join(" and ", functions.Select(f => $"FunctionId.{f}"));
        if (declared.Count == 0)
        {
            return new ConformanceFinding
            {
                Subject = subject,
                Declared = $"{names} {(functions.Count == 1 ? "is" : "are")} not pushable",
                Observed = "not asked, since nothing would be sent",
                Outcome = ConformanceOutcome.Skipped,
            };
        }

        var number = context.Column("int_value");
        var sql = "SELECT "
            + string.Join(", ", cases.Select((c, i) => $"{c.Sql} AS {context.Column("v" + i)}"))
            + $" FROM {context.TableName()} WHERE {number} = -7";
        IReadOnlyList<ColumnDescriptor> columns =
            [.. cases.Select((c, i) => new ColumnDescriptor { Name = "v" + i, Type = c.Type })];
        var remove = advice ?? $"Remove {string.Join(" and ", declared.Select(f => $"FunctionId.{f}"))} from "
            + "PushableFunctions";

        IReadOnlyList<object?[]> rows;
        try
        {
            rows = await context.QueryAsync(sql, columns, ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return new ConformanceFinding
            {
                Subject = subject,
                Declared = claim,
                Observed = $"the source raised an error where Chalk answers: {failure.Message}",
                Outcome = ConformanceOutcome.Fail,
                Advice = $"{remove}: a pushed call would fail the statement. The query was: {sql}",
            };
        }

        if (rows.Count == 0)
        {
            return new ConformanceFinding
            {
                Subject = subject,
                Declared = claim,
                Observed = "no row came back",
                Outcome = ConformanceOutcome.Skipped,
                Advice = $"The query was: {sql}",
            };
        }

        var wrong = cases
            .Select((c, i) => (c, Observed: ConformanceValues.Text(rows[0][i])))
            .Where(x => x.Observed != x.c.Expected)
            .Select(x => $"{x.c.Sql} = {Shown(x.Observed)} where Chalk gives {Shown(x.c.Expected)}")
            .ToList();
        return wrong.Count == 0
            ? new ConformanceFinding
            {
                Subject = subject,
                Declared = claim,
                Observed = cases.Count == 1 ? "the answer is Chalk's" : $"all {cases.Count} answers are Chalk's",
                Outcome = ConformanceOutcome.Pass,
            }
            : new ConformanceFinding
            {
                Subject = subject,
                Declared = claim,
                Observed = string.Join("; ", wrong),
                Outcome = ConformanceOutcome.Fail,
                Advice = $"{remove}: a pushed call would give a different answer.",
            };
    }

    private static string Shown(string value) =>
        value.Replace("\t", "\\t", StringComparison.Ordinal);

    private static bool Is(ConformanceContext context, string dialect) =>
        context.Profile.Dialect.Equals(dialect, StringComparison.OrdinalIgnoreCase);
}
