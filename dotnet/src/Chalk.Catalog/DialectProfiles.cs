using Chalk.Ir;

namespace Chalk.Catalog;

/// <summary>
/// The dialect profiles Chalk ships as data (D82, D85). Each is a starting point an adapter copies
/// and overrides: <c>DialectProfiles.Sqlite with { StringCollation = StringCollation.Binary }</c> is
/// not available on a class with <c>init</c> properties, so the presets expose
/// <see cref="With"/> — or just write a whole descriptor.
/// </summary>
/// <remarks>
/// <para>
/// A preset is a claim about a <em>typical</em> installation of that engine, and every claim here is
/// one the conformance kit checks. Two are deliberately conservative rather than typical:
/// </para>
/// <list type="bullet">
/// <item>
/// SQLite's default text collation is <c>BINARY</c>, but a column declared
/// <c>COLLATE NOCASE</c> — or a database built with a custom collation — is not, and nothing in the
/// schema tells the driver which. So <see cref="Sqlite"/> claims
/// <see cref="StringCollation.Binary"/> because that is the default the vast majority of tables
/// have, and the kit's collation probe is what makes the claim honest for a given database: rev 3's
/// lying adapter is exactly this preset over a <c>NOCASE</c> table.
/// </item>
/// <item>
/// None of the presets claims <see cref="DialectProfileDescriptor.ImplicitCoercionMatches"/>, so
/// every generated cast is explicit. That costs some SQL width and removes a whole class of silent
/// disagreement.
/// </item>
/// </list>
/// </remarks>
public static class DialectProfiles
{
    /// <summary>
    /// Standard SQL with nothing engine-specific: double-quoted identifiers, binary collation,
    /// explicit null placement. What an unknown SQL source should start from.
    /// </summary>
    public static DialectProfileDescriptor Ansi { get; } = new()
    {
        Dialect = "ansi",
        Quoting = IdentifierQuoting.DoubleQuote,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.Unchanged,
        CaseSensitiveIdentifiers = true,
        Conformance = SqlConformance.Default,
        MaxNumericPrecision = 38,
        MaxTimestampPrecision = 9,
        HasBoolean = true,
        DefaultNullCollation = NullCollation.High,
        SupportsNullOrderingClause = true,
        StringCollation = StringCollation.Binary,
        ParameterPlaceholder = ParameterPlaceholder.Question,
    };

    /// <summary>
    /// SQLite. Dynamic typing, so the declared column type is what Chalk trusts and the reader
    /// checks each value against it. <c>LIMIT … OFFSET …</c> rather than <c>FETCH</c>. NULLs sort
    /// first ascending (LOW), where Chalk sorts them last, and <c>NULLS FIRST/LAST</c> says where they
    /// go, which SQLite has taken since 3.30 (2019) and the engine Microsoft.Data.Sqlite bundles takes;
    /// without it no sort could be pushed (D384). A host on an older SQLite declares
    /// <c>DialectProfiles.Sqlite.With(supportsNullOrderingClause: false)</c>, and its sorts run in Chalk.
    /// <c>RIGHT JOIN</c> and <c>FULL JOIN</c> are sent as written, which SQLite has taken since 3.39 (2022):
    /// a host on an older one declares <see cref="SourceCapabilities.SupportsOuterJoin"/> false, and its
    /// outer joins run in Chalk.
    /// DECIMAL is REAL underneath, so the precision is the double's, and every floating-point value is
    /// an 8-byte double, a column declared <c>REAL</c> included (F356).
    /// </summary>
    public static DialectProfileDescriptor Sqlite { get; } = new()
    {
        Dialect = "sqlite",
        Quoting = IdentifierQuoting.DoubleQuote,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.Unchanged,
        CaseSensitiveIdentifiers = false,
        Conformance = SqlConformance.Lenient,
        MaxNumericPrecision = 15,
        MaxTimestampPrecision = 3,
        HasBoolean = false,
        DefaultNullCollation = NullCollation.Low,
        SupportsNullOrderingClause = true,
        StringCollation = StringCollation.Binary,
        ParameterPlaceholder = ParameterPlaceholder.NamedDollar,
        DynamicallyTyped = true,
        FloatsAreDoubles = true,
    };

    /// <summary>
    /// DuckDB. PostgreSQL-shaped SQL with a full type system: exact DECIMAL to 38 digits,
    /// microsecond timestamps, a real BOOLEAN, and <c>NULLS FIRST/LAST</c> in <c>ORDER BY</c>.
    /// </summary>
    public static DialectProfileDescriptor DuckDb { get; } = new()
    {
        Dialect = "duckdb",
        Quoting = IdentifierQuoting.DoubleQuote,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.Unchanged,
        CaseSensitiveIdentifiers = false,
        Conformance = SqlConformance.Lenient,
        MaxNumericPrecision = 38,
        MaxTimestampPrecision = 6,
        HasBoolean = true,
        DefaultNullCollation = NullCollation.Last,
        SupportsNullOrderingClause = true,
        StringCollation = StringCollation.Binary,
        ParameterPlaceholder = ParameterPlaceholder.NamedDollar,
    };

    /// <summary>
    /// PostgreSQL. NULLs sort high by default; identifiers fold to lower case unquoted; DECIMAL is
    /// exact and TIMESTAMP is microseconds. The string collation is deliberately
    /// <see cref="StringCollation.Locale"/>: a PostgreSQL database's default collation comes from
    /// the cluster's locale, and only <c>C</c> / <c>POSIX</c> is binary. A host whose database is
    /// <c>C</c>-collated overrides the field and the kit's probe confirms it.
    /// <para>
    /// Its <c>LIKE</c> is Chalk's under any collation, though (D315): PostgreSQL's collation orders
    /// and compares, and <c>LIKE</c> matches code point by code point, case-sensitively, without
    /// consulting a deterministic one — and refuses outright under a nondeterministic one rather than
    /// answering differently. So <see cref="DialectProfileDescriptor.LikeMatchesCodePoints"/> is set,
    /// and a <c>LIKE</c> is pushed while ranges and sorts on strings stay local. The generated SQL
    /// writes <c>ESCAPE ''</c> on a <c>LIKE</c> that names no escape, because PostgreSQL's default
    /// escape is a backslash and Chalk's is none.
    /// </para>
    /// <para>
    /// Its equality is Chalk's too (design 88): under a deterministic collation PostgreSQL treats two
    /// strings as equal only when their bytes are, so
    /// <see cref="DialectProfileDescriptor.EqualityMatchesCodePoints"/> is set, and <c>=</c>,
    /// <c>IN</c>, joins on string keys, grouping and <c>DISTINCT</c> are pushed. Measured on
    /// PostgreSQL 16 under en_US.UTF-8: <c>'a' = 'A'</c>, precomposed <c>é</c> against decomposed, and
    /// <c>'a' = 'a '</c> are all false, and a <c>GROUP BY</c> keeps all three apart. A database whose
    /// default collation is nondeterministic clears it with
    /// <see cref="WithEqualityMatchesCodePoints"/>; discovery marks a column that compares otherwise.
    /// </para>
    /// </summary>
    public static DialectProfileDescriptor PostgreSql { get; } = new()
    {
        Dialect = "postgresql",
        Quoting = IdentifierQuoting.DoubleQuote,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.ToLower,
        CaseSensitiveIdentifiers = true,
        Conformance = SqlConformance.Lenient,
        MaxNumericPrecision = 38,
        MaxTimestampPrecision = 6,
        HasBoolean = true,
        DefaultNullCollation = NullCollation.High,
        SupportsNullOrderingClause = true,
        StringCollation = StringCollation.Locale,
        LikeMatchesCodePoints = true,
        EqualityMatchesCodePoints = true,
        ParameterPlaceholder = ParameterPlaceholder.NamedAt,
    };

    /// <summary>
    /// Oracle 23ai and later, measured on 26ai Free through ODP.NET Core (design 93, D402). Double
    /// quotes, unquoted names upper-cased, NULLs last ascending with <c>NULLS FIRST/LAST</c> written,
    /// NUMBER(38), nanoseconds, the <c>BOOLEAN</c> 23ai added, and <c>:1</c>, <c>:2</c> placeholders.
    /// Strings compare by code point under <c>NLS_COMP</c> and <c>NLS_SORT</c> <c>BINARY</c>, what
    /// ODP.NET's sessions have whatever the client's culture. For 18c to 21c, set
    /// <see cref="WithDatabaseMajorVersion"/> and clear <see cref="DialectProfileDescriptor.HasBoolean"/>.
    /// </summary>
    public static DialectProfileDescriptor Oracle { get; } = new()
    {
        Dialect = "oracle",
        Quoting = IdentifierQuoting.DoubleQuote,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.ToUpper,
        CaseSensitiveIdentifiers = true,
        Conformance = SqlConformance.Default,
        MaxNumericPrecision = 38,
        MaxTimestampPrecision = 9,
        HasBoolean = true,
        DatabaseMajorVersion = 23,
        DefaultNullCollation = NullCollation.High,
        SupportsNullOrderingClause = true,
        StringCollation = StringCollation.Binary,
        LikeMatchesCodePoints = true,
        EqualityMatchesCodePoints = true,
        ParameterPlaceholder = ParameterPlaceholder.OrdinalColon,
    };

    /// <summary>The preset a name selects, case-insensitively. <see cref="Ansi"/> for anything else.</summary>
    public static DialectProfileDescriptor ByName(string? name) => name?.ToLowerInvariant() switch
    {
        "sqlite" => Sqlite,
        "duckdb" => DuckDb,
        "postgresql" or "postgres" => PostgreSql,
        "oracle" => Oracle,
        _ => Ansi,
    };

    /// <summary>
    /// A copy of <paramref name="profile"/> with the given overrides — the <c>with</c> expression an
    /// <c>init</c>-property class does not get. Every parameter left null keeps the preset's value.
    /// </summary>
    public static DialectProfileDescriptor With(
        this DialectProfileDescriptor profile,
        StringCollation? stringCollation = null,
        bool? supportsNullOrderingClause = null,
        NullCollation? defaultNullCollation = null,
        SqlConformance? conformance = null,
        IReadOnlyList<SqlLibrary>? libraries = null,
        uint? maxNumericPrecision = null,
        uint? maxTimestampPrecision = null,
        bool? hasBoolean = null,
        string? timeZone = null,
        DecimalPushdown? decimalPushdown = null,
        bool? approximateDistinctCount = null,
        bool? approximateTopN = null,
        bool? implicitCoercionMatches = null,
        ParameterPlaceholder? parameterPlaceholder = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Copy(
            profile,
            stringCollation,
            supportsNullOrderingClause,
            defaultNullCollation,
            conformance,
            libraries,
            maxNumericPrecision,
            maxTimestampPrecision,
            hasBoolean,
            timeZone,
            decimalPushdown,
            approximateDistinctCount,
            approximateTopN,
            implicitCoercionMatches,
            parameterPlaceholder,
            likeMatchesCodePoints: null,
            equalityMatchesCodePoints: null);
    }

    /// <summary>
    /// A copy of <paramref name="profile"/> that says whether its source's <c>LIKE</c> matches code
    /// points whatever its collation (D315). An overload of its own rather than another optional
    /// parameter above, so that a host compiled against 0.3 binds to the same method it did; chain it
    /// with the other: <c>profile.With(stringCollation: …).With(likeMatchesCodePoints: true)</c>.
    /// </summary>
    public static DialectProfileDescriptor With(
        this DialectProfileDescriptor profile, bool likeMatchesCodePoints)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Copy(
            profile,
            stringCollation: null,
            supportsNullOrderingClause: null,
            defaultNullCollation: null,
            conformance: null,
            libraries: null,
            maxNumericPrecision: null,
            maxTimestampPrecision: null,
            hasBoolean: null,
            timeZone: null,
            decimalPushdown: null,
            approximateDistinctCount: null,
            approximateTopN: null,
            implicitCoercionMatches: null,
            parameterPlaceholder: null,
            likeMatchesCodePoints,
            equalityMatchesCodePoints: null);
    }

    /// <summary>
    /// A copy of <paramref name="profile"/> that says whether two strings its source compares as
    /// equal are equal byte for byte, whatever its collation (design 88). A method of its own, since
    /// an overload of <c>With</c> taking one <see cref="bool"/> is <c>likeMatchesCodePoints</c>'s; a
    /// host whose PostgreSQL database has a nondeterministic default collation writes
    /// <c>DialectProfiles.PostgreSql.WithEqualityMatchesCodePoints(false)</c>.
    /// </summary>
    public static DialectProfileDescriptor WithEqualityMatchesCodePoints(
        this DialectProfileDescriptor profile, bool equalityMatchesCodePoints)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Copy(
            profile,
            stringCollation: null,
            supportsNullOrderingClause: null,
            defaultNullCollation: null,
            conformance: null,
            libraries: null,
            maxNumericPrecision: null,
            maxTimestampPrecision: null,
            hasBoolean: null,
            timeZone: null,
            decimalPushdown: null,
            approximateDistinctCount: null,
            approximateTopN: null,
            implicitCoercionMatches: null,
            parameterPlaceholder: null,
            likeMatchesCodePoints: null,
            equalityMatchesCodePoints);
    }

    private static DialectProfileDescriptor Copy(
        DialectProfileDescriptor profile,
        StringCollation? stringCollation,
        bool? supportsNullOrderingClause,
        NullCollation? defaultNullCollation,
        SqlConformance? conformance,
        IReadOnlyList<SqlLibrary>? libraries,
        uint? maxNumericPrecision,
        uint? maxTimestampPrecision,
        bool? hasBoolean,
        string? timeZone,
        DecimalPushdown? decimalPushdown,
        bool? approximateDistinctCount,
        bool? approximateTopN,
        bool? implicitCoercionMatches,
        ParameterPlaceholder? parameterPlaceholder,
        bool? likeMatchesCodePoints,
        bool? equalityMatchesCodePoints,
        uint? databaseMajorVersion = null,
        bool? binaryFunctionsCountBytes = null) => new()
    {
        Dialect = profile.Dialect,
        Quoting = profile.Quoting,
        QuotedCasing = profile.QuotedCasing,
        UnquotedCasing = profile.UnquotedCasing,
        CaseSensitiveIdentifiers = profile.CaseSensitiveIdentifiers,
        Conformance = conformance ?? profile.Conformance,
        Libraries = libraries ?? profile.Libraries,
        MaxNumericPrecision = maxNumericPrecision ?? profile.MaxNumericPrecision,
        MaxTimestampPrecision = maxTimestampPrecision ?? profile.MaxTimestampPrecision,
        HasBoolean = hasBoolean ?? profile.HasBoolean,
        TimeZone = timeZone ?? profile.TimeZone,
        DefaultNullCollation = defaultNullCollation ?? profile.DefaultNullCollation,
        SupportsNullOrderingClause = supportsNullOrderingClause ?? profile.SupportsNullOrderingClause,
        StringCollation = stringCollation ?? profile.StringCollation,
        LikeMatchesCodePoints = likeMatchesCodePoints ?? profile.LikeMatchesCodePoints,
        EqualityMatchesCodePoints = equalityMatchesCodePoints ?? profile.EqualityMatchesCodePoints,
        DecimalPushdown = decimalPushdown ?? profile.DecimalPushdown,
        ApproximateDistinctCount = approximateDistinctCount ?? profile.ApproximateDistinctCount,
        ApproximateTopN = approximateTopN ?? profile.ApproximateTopN,
        ImplicitCoercionMatches = implicitCoercionMatches ?? profile.ImplicitCoercionMatches,
        ParameterPlaceholder = parameterPlaceholder ?? profile.ParameterPlaceholder,

        // What no With asks about is the dialect's own, and stays as it was (F357: DynamicallyTyped
        // was dropped, so a SQLite profile tuned with With read through the typed getters).
        DynamicallyTyped = profile.DynamicallyTyped,
        FloatsAreDoubles = profile.FloatsAreDoubles,
        DatabaseMajorVersion = databaseMajorVersion ?? profile.DatabaseMajorVersion,
        BinaryFunctionsCountBytes = binaryFunctionsCountBytes ?? profile.BinaryFunctionsCountBytes,
    };

    /// <summary>
    /// A copy of <paramref name="profile"/> that says its database's functions over binary values count
    /// and join bytes as Chalk's do, so that they may be sent there (D416). For a database Chalk has not
    /// measured, such as one of <see cref="Ansi"/>'s; see
    /// <see cref="DialectProfileDescriptor.BinaryFunctionsCountBytes"/>.
    /// </summary>
    public static DialectProfileDescriptor WithBinaryFunctionsCountBytes(
        this DialectProfileDescriptor profile, bool binaryFunctionsCountBytes)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Copy(
            profile, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            binaryFunctionsCountBytes: binaryFunctionsCountBytes);
    }

    /// <summary>
    /// A copy of <paramref name="profile"/> for a server of <paramref name="majorVersion"/>: Oracle's
    /// dialect writes booleans, a boolean <c>CASE</c> and <c>OFFSET … FETCH</c> by it.
    /// </summary>
    public static DialectProfileDescriptor WithDatabaseMajorVersion(
        this DialectProfileDescriptor profile, uint majorVersion)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Copy(profile, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, majorVersion);
    }
}
