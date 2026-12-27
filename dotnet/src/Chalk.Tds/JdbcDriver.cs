using System.Text.RegularExpressions;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// The JDBC adapter: what Microsoft's driver sends by itself when a Java program asks a connection what there is,
/// and the answers in the shape it reads. Recorded from <c>mssql-jdbc</c> 13.6.3.
/// </summary>
/// <remarks>
/// <para>
/// Most of the driver's questions are calls of SQL Server's catalog procedures, which
/// <see cref="SystemProcedures"/> answers for any client. A few come wrapped in a script that keeps a procedure's
/// rows in a table variable and selects them again by JDBC's names for the columns. Such a script is recognised by
/// its whole text; the call within it is made, as the recording has it, and the adapter does what the rest of the
/// script would.
/// </para>
/// <para>
/// The others are a handful of fixed questions: the databases and schemas there are, the kinds of table, the
/// caller's name, and what ChalkQL has none of, such as types of a user's own.
/// </para>
/// </remarks>
internal sealed partial class JdbcDriver : ICatalogAdapter
{
    private delegate ValueTask<CatalogAnswer> Answer(CatalogQuestion question, CatalogSession session, CancellationToken ct);

    /// <summary>The statements recorded.</summary>
    public static Recordings Recorded { get; } = new("jdbc");

    private static readonly Dictionary<string, Answer> ByForm = new(StringComparer.Ordinal)
    {
        [Form("columns-100")] = Script("columns-100", Columns),
        [Form("columns-170")] = Script("columns-170", Columns),
        [Form("index-info")] = Script("index-info", Indexes),
        [Form("foreign-keys")] = Script("foreign-keys", ForeignKeys),
        [Form("engine-edition")] = (_, _, _) => One("engine-edition", string.Empty, TypeKind.I32, OnItsOwnMachine),
        [Form("user-name")] = (_, session, _) => One("user-name", string.Empty, TypeKind.String, session.User),
        [Form("schema-name")] = DefaultSchemaAsync,
        // Nothing changes data, so there is never a transaction.
        [Form("transaction-count")] = (_, _, _) => One("transaction-count", string.Empty, TypeKind.I32, 0),
        [Form("catalogs")] = (_, session, _) => One("catalogs", "TABLE_CAT", TypeKind.String, session.Database),
        // Everything ChalkQL lists is a table.
        [Form("table-types")] = (_, _, _) => One("table-types", "TABLE_TYPE", TypeKind.String, "TABLE"),
        [Form("schemas")] = (_, session, ct) => SchemasAsync("schemas", session, _ => true, ct),
        [Form("client-info-properties")] = None("client-info-properties"),
        [Form("udts")] = None("udts"),
        [Form("attributes")] = None("attributes"),
        [Form("super-types")] = None("super-types"),
        [Form("super-tables")] = None("super-tables"),
        [Form("pseudo-columns")] = None("pseudo-columns"),
    };

    /// <summary>SQL Server's number for an edition that is not a cloud service, which the driver would send other statements to.</summary>
    private const int OnItsOwnMachine = 3;

    public async ValueTask<CatalogAnswer?> AnswerAsync(CatalogQuestion question, CatalogSession session, CancellationToken ct)
    {
        if (ByForm.TryGetValue(question.Form, out var answer))
        {
            return await answer(question, session, ct).ConfigureAwait(false);
        }

        return question.Values.Count == 1 && question.Form == SchemasLike(session.Database)
            ? await SchemasAsync(
                "schemas-like", session, question.Values[0].Value is string pattern ? name => NamePattern.Matches(pattern, name) : _ => true, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// The statement whose columns the driver asks for without running it, which it does for
    /// <c>PreparedStatement.getMetaData</c>; null when that is not what <paramref name="sql"/> asks.
    /// </summary>
    public static string? Described(string sql) => ColumnsOnly().Match(sql) is { Success: true } match ? match.Groups["sql"].Value : null;

    [GeneratedRegex(@"^set fmtonly on (?<sql>.+)\nset fmtonly off$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ColumnsOnly();

    private static string Form(string name) => Recordings.Form(Recorded[name]);

    // ------------------------------------------------------------------ scripts around a procedure

    /// <summary>A script's answer: that of the call within it, in the shape its last SELECT gives it.</summary>
    private static Answer Script(string name, Func<CatalogAnswer, string, CatalogAnswer> shape)
    {
        var call = CallWithin().Match(Recorded[name]) is { Success: true } match
            ? match.Groups["call"].Value
            : throw new InvalidOperationException($"The recorded statement 'jdbc/{name}' keeps no procedure's rows.");
        return async (question, session, ct) => shape(
            await SystemProcedures.CallAsync(ProcedureCall.Read(call, question.Values)!, session, ct).ConfigureAwait(false), "jdbc/" + name);
    }

    [GeneratedRegex(@"INSERT INTO @\w+ (?<call>EXEC [^;]+);", RegexOptions.CultureInvariant)]
    private static partial Regex CallWithin();

    private static CatalogAnswer Columns(CatalogAnswer answer, string name) => answer.Select(
        name,
        ("TABLE_QUALIFIER", "TABLE_CAT"),
        ("TABLE_OWNER", "TABLE_SCHEM"),
        "TABLE_NAME",
        "COLUMN_NAME",
        AnswerColumn.Wider("DATA_TYPE", "DATA_TYPE"),
        "TYPE_NAME",
        ("PRECISION", "COLUMN_SIZE"),
        ("LENGTH", "BUFFER_LENGTH"),
        AnswerColumn.Wider("SCALE", "DECIMAL_DIGITS"),
        AnswerColumn.Wider("RADIX", "NUM_PREC_RADIX"),
        AnswerColumn.Wider("NULLABLE", "NULLABLE"),
        "REMARKS",
        "COLUMN_DEF",
        AnswerColumn.Wider("SQL_DATA_TYPE", "SQL_DATA_TYPE"),
        AnswerColumn.Wider("SQL_DATETIME_SUB", "SQL_DATETIME_SUB"),
        "CHAR_OCTET_LENGTH",
        "ORDINAL_POSITION",
        "IS_NULLABLE",
        new AnswerColumn("SCOPE_CATALOG", null),
        new AnswerColumn("SCOPE_SCHEMA", null),
        new AnswerColumn("SCOPE_TABLE", null),
        ("SS_DATA_TYPE", "SOURCE_DATA_TYPE"),
        YesOrNo("SS_IS_IDENTITY", "IS_AUTOINCREMENT"),
        YesOrNo("SS_IS_COMPUTED", "IS_GENERATEDCOLUMN"),
        "SS_IS_SPARSE",
        "SS_IS_COLUMN_SET",
        "SS_UDT_CATALOG_NAME",
        "SS_UDT_SCHEMA_NAME",
        "SS_UDT_ASSEMBLY_TYPE_NAME",
        "SS_XML_SCHEMACOLLECTION_CATALOG_NAME",
        "SS_XML_SCHEMACOLLECTION_SCHEMA_NAME",
        "SS_XML_SCHEMACOLLECTION_NAME");

    private static AnswerColumn YesOrNo(string from, string name) => new(name, from)
    {
        Kind = TypeKind.String,
        Of = value => value is (short)0 ? "NO" : "YES",
    };

    /// <remarks>The script's second half adds SQL Server's column-store indexes, which ChalkQL has none of.</remarks>
    private static CatalogAnswer Indexes(CatalogAnswer answer, string name) => answer.Select(
        name,
        ("TABLE_QUALIFIER", "TABLE_CAT"),
        ("TABLE_OWNER", "TABLE_SCHEM"),
        "TABLE_NAME",
        "NON_UNIQUE",
        "INDEX_QUALIFIER",
        "INDEX_NAME",
        "TYPE",
        ("SEQ_IN_INDEX", "ORDINAL_POSITION"),
        "COLUMN_NAME",
        ("COLLATION", "ASC_OR_DESC"),
        "CARDINALITY",
        "PAGES",
        "FILTER_CONDITION");

    private static CatalogAnswer ForeignKeys(CatalogAnswer answer, string name) => answer.Select(
        name,
        ("PKTABLE_QUALIFIER", "PKTABLE_CAT"),
        ("PKTABLE_OWNER", "PKTABLE_SCHEM"),
        "PKTABLE_NAME",
        "PKCOLUMN_NAME",
        ("FKTABLE_QUALIFIER", "FKTABLE_CAT"),
        ("FKTABLE_OWNER", "FKTABLE_SCHEM"),
        "FKTABLE_NAME",
        "FKCOLUMN_NAME",
        "KEY_SEQ",
        Rule("UPDATE_RULE"),
        Rule("DELETE_RULE"),
        "FK_NAME",
        "PK_NAME",
        "DEFERRABILITY").OrderedBy("PKTABLE_CAT", "PKTABLE_SCHEM", "PKTABLE_NAME", "KEY_SEQ");

    /// <summary>
    /// What a change does to the rows that refer to it, by JDBC's number. Nothing here changes data, so it is
    /// always "no action": 1 to the procedure, and 3 to JDBC.
    /// </summary>
    private static AnswerColumn Rule(string name) => new(name, name) { Kind = TypeKind.I32, Of = _ => 3 };

    // ------------------------------------------------------------------ fixed questions

    /// <summary>The schemas that hold a table the caller may see.</summary>
    private static async ValueTask<CatalogAnswer> SchemasAsync(string name, CatalogSession session, Func<string, bool> wanted, CancellationToken ct) => new(
        "jdbc/" + name,
        [("TABLE_SCHEM", TypeKind.String), ("TABLE_CATALOG", TypeKind.String)],
        [
            .. (await session.TablesAsync(new((schema, _) => wanted(schema)), ct).ConfigureAwait(false))
                .Select(t => t.Schema)
                .Distinct(StringComparer.Ordinal)
                .Select(schema => new object?[] { schema, session.Database }),
        ]);

    /// <summary>
    /// The schema a table's name belongs to when a statement gives none; NULL for a caller who may see no table
    /// in it, to whom no listing names it either.
    /// </summary>
    private static async ValueTask<CatalogAnswer> DefaultSchemaAsync(CatalogQuestion question, CatalogSession session, CancellationToken ct)
    {
        var schema = session.Catalog.DefaultSchema;
        var seen = await session.TablesAsync(new((s, _) => s == schema), ct).ConfigureAwait(false);
        return CatalogAnswer.Of("jdbc/schema-name", [(string.Empty, TypeKind.String)], [seen.Count > 0 ? schema : null]);
    }

    /// <summary>
    /// The question for the schemas of a pattern, which the driver writes the connection's database into. The
    /// recording's is <c>chalk</c>; the same question about another database is not this one.
    /// </summary>
    private static string SchemasLike(string database) => SchemasLikeForm
        .Replace("[chalk]", "[" + database.Replace("]", "]]", StringComparison.Ordinal) + "]", StringComparison.Ordinal)
        .Replace("'chalk'", "'" + database.Replace("'", "''", StringComparison.Ordinal) + "'", StringComparison.Ordinal);

    private static readonly string SchemasLikeForm = Form("schemas-like");

    private static ValueTask<CatalogAnswer> One(string name, string column, TypeKind kind, object value) =>
        ValueTask.FromResult(CatalogAnswer.Of("jdbc/" + name, [(column, kind)], [value]));

    /// <summary>
    /// The answer about what ChalkQL has none of: no rows. The driver asks for that itself, with a SELECT of the
    /// columns JDBC names and a condition that is never true, and the columns are read from it.
    /// </summary>
    private static Answer None(string name)
    {
        var columns = NamedColumn().Matches(Recorded[name])
            .Select(m => (m.Groups["name"].Value, m.Groups["type"].Value switch
            {
                "int" => TypeKind.I32,
                "smallint" => TypeKind.I16,
                _ => TypeKind.String,
            }))
            .ToArray();
        var answer = CatalogAnswer.Of("jdbc/" + name, columns);
        return (_, _, _) => ValueTask.FromResult(answer);
    }

    [GeneratedRegex(@"cast\((?:NULL|0) as (?<type>char\(1\)|int|smallint)\) as (?<name>\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex NamedColumn();
}
