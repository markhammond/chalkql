using Chalk.Catalog;
using Chalk.Ir;
using SourceCapabilities = Chalk.Catalog.SourceCapabilities;

namespace Chalk.Sources.Ado;

/// <summary>
/// What an ADO.NET source over a given dialect can be asked to do (§3). A starting point, not a
/// promise: <see cref="For"/> describes what the <em>engine</em> supports, and whether a particular
/// database matches is what the conformance kit answers.
/// </summary>
/// <remarks>
/// Every claim here is one the engine's own documentation makes, and every one that depends on the
/// database rather than the engine is left to the profile: string comparison, null placement,
/// numeric precision. The pushdown gate then applies the drift rules of D89 on top, so a claim that
/// would change an answer is refused even where it was made honestly.
/// </remarks>
public static class AdoCapabilities
{
    /// <summary>
    /// A full descriptor for a dialect Chalk ships a profile for. Everything a mainstream SQL engine
    /// does: comparisons, ranges, <c>IN</c>, <c>IS NULL</c>, <c>LIKE</c>, conjunction and
    /// disjunction, projection, sorting, fetching, grouping, and every join shape.
    /// </summary>
    /// <param name="profile">The dialect. Its string collation gates the string shapes.</param>
    /// <param name="maxInList">The longest <c>IN</c> list to push. 1 000 is well under every engine's limit.</param>
    public static SourceCapabilities For(DialectProfileDescriptor profile, int maxInList = 1000)
    {
        ArgumentNullException.ThrowIfNull(profile);

        List<PredicateShape> shapes =
        [
            PredicateShape.Eq,
            PredicateShape.Range,
            PredicateShape.In,
            PredicateShape.IsNull,
            PredicateShape.Not,
            PredicateShape.And,
            PredicateShape.Or,
        ];

        // A LIKE the source evaluates under another collation matches different rows, and the
        // catalog validator refuses the pair outright — so the shape is only claimed where the
        // profile says the comparison is Chalk's own (D89), or where it says the source's LIKE never
        // consults its collation at all (D315), which is PostgreSQL's under any deterministic one.
        //
        // SQLite is the exception, and the conformance kit is what found it: its `=` really is
        // binary, but its `LIKE` folds ASCII case unless the connection has set
        // `PRAGMA case_sensitive_like = ON`. So the preset does not claim the LIKE shapes there; a
        // host that has set the pragma adds them back and runs the kit to confirm.
        if (SearchesAsChalkDoes(profile) && !profile.Dialect.Equals("sqlite", StringComparison.OrdinalIgnoreCase))
        {
            shapes.Add(PredicateShape.Like);
            shapes.Add(PredicateShape.LikePrefix);
        }

        return new SourceCapabilities
        {
            QueryLanguage = QueryLanguage.Sql,
            PushablePredicates = shapes,
            PushableFunctions = [.. ScalarFunctions, .. MeasuredFunctions(profile)],
            PushableAggregates = Aggregates,
            SupportsProject = true,
            SupportsSort = true,
            SupportsLimit = true,
            SupportsOffset = true,
            SupportsDistinct = true,
            SupportsGroupBy = true,
            SupportsHaving = true,
            SupportsInnerJoin = true,
            SupportsOuterJoin = true,
            SupportsSemiAntiJoin = true,
            MaxInList = maxInList,
            SupportsParameters = true,

            // `x IN (VALUES (…), (…))` is a join against an inline relation, and every dialect this
            // source ships a profile for parses it: PostgreSQL and DuckDB natively, SQLite since
            // 3.8.3, where VALUES is a select statement in its own right. That is what makes
            // JOIN_STRATEGY_BROADCAST possible (M5).
            SupportsValuesJoin = maxInList > 0,

            // F50: `(a, b) IN ((?, ?), (?, ?))`. Declared for the two dialects it was measured on
            // — DuckDB 1.5.1 and PostgreSQL 16, both on 2026-09-11, both accepting it with `?`
            // placeholders bound positionally — and not for SQLite, which is left to the hash join
            // the composite case has always taken. SQLite's own row values would parse it (3.15
            // and later), but nothing here has measured that, and an undeclared capability costs a
            // plan shape rather than an answer.
            SupportsRowValueInList = maxInList > 0 && RowValuesMeasured(profile.Dialect),
        };
    }

    /// <summary>
    /// The scalar functions claimed beyond <see cref="ScalarFunctions"/> for the dialects Chalk ships a
    /// profile for, each on a measurement rather than a manual (Oracle's, design 93, are TRUNCATE and BITAND): every one was run in all
    /// three databases against Chalk's own answer, at its edges, on 2026-12-15 (SQLite through
    /// Microsoft.Data.Sqlite, DuckDB 1.5.1, PostgreSQL 16), and the conformance kit asks each again
    /// of the database a host points it at. A dialect outside the three gets none of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>LTRIM</c> and <c>RTRIM</c> everywhere: the planner writes <c>TRIM(LEADING ' ' FROM s)</c>
    /// where SQLite takes <c>LTRIM(s)</c>, and all three remove the space alone, leaving a tab and a
    /// no-break space as Chalk does.
    /// </para>
    /// <para>
    /// <c>POSITION</c>, <c>REPLACE</c>, <c>STARTS_WITH</c> and <c>ENDS_WITH</c> search one string for
    /// another, so they are claimed only where a <c>LIKE</c> would be: where the profile says the
    /// database compares code points as Chalk does. Measured with a combining accent, a character
    /// outside the Basic Multilingual Plane, case, an empty search, and <c>%</c>, <c>_</c>,
    /// <c>*</c>, <c>?</c> and <c>[</c> in the text. SQLite runs <c>POSITION</c> as <c>INSTR</c>
    /// and the two tests as <c>GLOB</c> (its <c>LIKE</c> ignores ASCII case), but a prefix that is
    /// not a literal as a range bounded by the byte <c>FF</c>, which its index can seek.
    /// PostgreSQL runs the two tests as an escaped <c>LIKE</c>, having no <c>ends_with</c>; DuckDB
    /// has all four itself.
    /// </para>
    /// <para>
    /// Of the arithmetic, only what agrees at the edges. DuckDB's <c>POWER</c> answers NaN, an
    /// infinity and a negative zero where Chalk does, so <c>POWER</c> and the <c>SQRT</c> the
    /// planner writes as <c>POWER(x, 0.5)</c> go there; SQLite answers NULL for a NaN and
    /// PostgreSQL raises an error for <c>POWER(0, -1)</c> and <c>POWER(-1, 0.5)</c>. <c>EXP</c>
    /// overflows to infinity in SQLite and DuckDB, as in Chalk, and raises in PostgreSQL.
    /// <c>LN</c> and <c>LOG10</c> go nowhere: of 0 and a negative, SQLite answers NULL and the
    /// other two raise, where Chalk answers minus infinity and NaN. Nor does <c>SIGN</c>: DuckDB
    /// answers it in a one-byte integer whatever the argument, and PostgreSQL in a double for an
    /// integer and 0 for a NaN.
    /// </para>
    /// <para>
    /// <c>TRUNCATE</c> goes to PostgreSQL and DuckDB, which spell it <c>trunc</c>, where they answer it
    /// as Chalk does (D388): over a decimal to any digit count, a negative one and one past the scale
    /// included, and over a double to none. The planner keeps the rest: a double to a digit count,
    /// which PostgreSQL has no function for and DuckDB scales by a power of ten first, where Chalk
    /// truncates the exact value; and a float or an integer, which PostgreSQL answers as a double.
    /// SQLite has no <c>trunc</c>.
    /// </para>
    /// <para>
    /// The bitwise functions go where the database has them as signed operators over integers (D434):
    /// all four to DuckDB, PostgreSQL and MySQL, which computes unsigned and is asked to cast it back,
    /// all but <c>BITXOR</c> to SQLite, which has none, and <c>BITAND</c> alone to Oracle, which has no
    /// other.
    /// </para>
    /// </remarks>
    private static IEnumerable<FunctionId> MeasuredFunctions(DialectProfileDescriptor profile)
    {
        var sqlite = profile.Dialect.Equals("sqlite", StringComparison.OrdinalIgnoreCase);
        var duckdb = profile.Dialect.Equals("duckdb", StringComparison.OrdinalIgnoreCase);
        var postgres = profile.Dialect.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
            || profile.Dialect.Equals("postgres", StringComparison.OrdinalIgnoreCase);
        if (profile.Dialect.Equals("oracle", StringComparison.OrdinalIgnoreCase))
        {
            // Design 93: TRUNC of a NUMBER cuts towards zero as Chalk does, measured on 26ai and 21c;
            // the planner keeps a double's. Nothing else is claimed until it is measured.
            yield return FunctionId.Truncate;
            yield return FunctionId.BitAnd;
            yield break;
        }

        var mysql = profile.Dialect.Equals("mysql", StringComparison.OrdinalIgnoreCase);
        if (sqlite || duckdb || postgres || mysql)
        {
            yield return FunctionId.BitAnd;
            yield return FunctionId.BitOr;
            yield return FunctionId.BitNot;
            if (!sqlite)
            {
                yield return FunctionId.BitXor;
            }
        }

        if (!sqlite && !duckdb && !postgres)
        {
            yield break;
        }

        yield return FunctionId.Ltrim;
        yield return FunctionId.Rtrim;

        if (SearchesAsChalkDoes(profile))
        {
            yield return FunctionId.Position;
            yield return FunctionId.Replace;
            yield return FunctionId.StartsWith;
            yield return FunctionId.EndsWith;
        }

        if (duckdb)
        {
            yield return FunctionId.Power;
        }

        if (duckdb || sqlite)
        {
            yield return FunctionId.Exp;
        }

        if (duckdb || postgres)
        {
            yield return FunctionId.Truncate;
        }
    }

    /// <summary>
    /// Whether the database finds one string in another by code point, as Chalk does: under a binary
    /// collation, or where the profile says its <c>LIKE</c> matches code points whatever the
    /// collation (D315). The condition the LIKE shapes are claimed under, without SQLite's exception,
    /// which is about its <c>LIKE</c> alone.
    /// </summary>
    private static bool SearchesAsChalkDoes(DialectProfileDescriptor profile) =>
        profile.StringCollation == StringCollation.Binary
        || (profile.LikeMatchesCodePoints && profile.StringCollation != StringCollation.CaseInsensitive);

    /// <summary>
    /// The dialects whose row-constructor <c>IN</c> list Chalk has measured (F50, ADR 0027). A
    /// preset claims only what was run against it.
    /// </summary>
    private static bool RowValuesMeasured(string dialect) =>
        dialect.Equals("duckdb", StringComparison.OrdinalIgnoreCase)
        || dialect.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
        || dialect.Equals("postgres", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The same, restricted to predicates and projection — a source Chalk should fetch from but not
    /// compute in. What a host reaches for when a database is shared with something latency-sensitive.
    /// </summary>
    public static SourceCapabilities FiltersOnly(DialectProfileDescriptor profile, int maxInList = 1000)
    {
        var full = For(profile, maxInList);
        return new SourceCapabilities
        {
            QueryLanguage = QueryLanguage.Sql,
            PushablePredicates = full.PushablePredicates,
            PushableFunctions = full.PushableFunctions,
            SupportsProject = true,
            MaxInList = maxInList,
            SupportsParameters = true,

            // A join against an inline relation, and a row-value list, narrow what is fetched
            // rather than compute: kept as the full descriptor declares them.
            SupportsValuesJoin = full.SupportsValuesJoin,
            SupportsRowValueInList = full.SupportsRowValueInList,
        };
    }

    /// <summary>
    /// The scalar functions the in-box source claims. Deliberately the arithmetic, comparison and
    /// string operations every SQL engine spells the same way — anything whose spelling or
    /// semantics varies (date arithmetic, string padding, regular expressions) is left out, because
    /// a function that means something slightly different in the source is exactly the silent wrong
    /// answer D89 exists to prevent.
    /// </summary>
    public static IReadOnlyList<FunctionId> ScalarFunctions { get; } =
    [
        FunctionId.Add,
        FunctionId.Subtract,
        FunctionId.Multiply,

        // F27 (ADR 0027): DIVIDE is declared here for all three dialects, and for DuckDB only
        // because the planner writes `//` there. DuckDB's `/` is real division whatever its
        // operands are -- `5 / 2` is 2.5 and `-7 / 3` is -2.3333333333333335, both DOUBLE, measured
        // on 1.5.1 -- so a pushed integer division came back a DOUBLE against a declared integer,
        // and inside a pushed predicate it was evaluated as real division, which nothing would have
        // caught. `//` truncates towards zero and answers in the operands' own type, which is what
        // SQLite, PostgreSQL and Chalk all do with `/`. The dialect and the kit's integer-division
        // probe together are the evidence, and neither alone would be -- the probe passed the
        // DOUBLE for a year because it cast the result before looking at it.
        FunctionId.Divide,

        // D168: MOD and `||` are declared on the kit's own evidence rather than on a reading of
        // three manuals. The `modulus of a negative` probe says all three dialects take the sign of
        // the dividend, as Chalk does, and the `empty string versus NULL` probe says an empty string
        // is a value -- which between them are what a pushed MOD and a pushed concatenation depend
        // on. A dialect that answered otherwise would fail the kit before a query reached it, which
        // is the model D89 asks for.
        //
        // The sign is not the whole of MOD, though, and this list is what found the rest (V53, ADR
        // 0024). That probe casts to DOUBLE on purpose, so it is silent about the *type* a source
        // answers in: SQLite's own mod() is a floating-point math function that returns REAL and
        // loses a wide dividend through a double. What makes MOD pushable there is the planner's
        // SQLite dialect writing `a % b`, which is exact and integral; the probe and the dialect
        // together are the evidence, and neither alone would be.
        FunctionId.Modulus,
        FunctionId.Concat,
        FunctionId.Negate,
        FunctionId.Abs,
        FunctionId.Upper,
        FunctionId.Lower,
        FunctionId.CharLength,
        // The number of bytes; the planner sends it to a dialect it was measured on.
        FunctionId.OctetLength,
        FunctionId.Trim,
        FunctionId.Coalesce,
        FunctionId.Nullif,
    ];

    /// <summary>
    /// The aggregates the in-box source claims. <c>COUNT</c>, <c>MIN</c> and <c>MAX</c> are exact
    /// everywhere; <c>SUM</c> and <c>SUM0</c> are exact for integers and follow the profile's
    /// precision for decimals, which the gate checks. <c>AVG</c> is not here: the planner reduces it
    /// to <c>SUM / COUNT</c> before a rule ever sees it (A12), and a source's own <c>AVG</c> may
    /// round differently.
    /// </summary>
    public static IReadOnlyList<AggregateFunctionId> Aggregates { get; } =
    [
        AggregateFunctionId.Count,
        AggregateFunctionId.Sum,
        AggregateFunctionId.Sum0,
        AggregateFunctionId.Min,
        AggregateFunctionId.Max,
    ];
}
