using Chalk.Data;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// Excel's adapter: what Power Query's SQL Server connector sends by itself when it connects, lists what there
/// is and opens a table, and the answers in the shape it reads. Recorded from Excel for Mac 16.118, whose program
/// names itself "Mashup Engine".
/// </summary>
/// <remarks>
/// <para>
/// The answers say what ChalkQL is and has: they are not SQL Server's answers. The connector also asks for a
/// table's size, by a procedure any client may call (<see cref="SystemProcedures"/>).
/// </para>
/// <para>
/// A column the caller may only aggregate is listed, and its description names the aggregates. The connector opens
/// a table by naming every column listed, so one with such a column is refused, by name, until the column is
/// removed or grouped.
/// </para>
/// </remarks>
internal sealed class ExcelConnector : ICatalogAdapter
{
    /// <summary>The statements recorded.</summary>
    public static Recordings Recorded { get; } = new("excel");

    /// <summary>What the server is: sent first, and the connector decides by it what SQL to write.</summary>
    public static string ServerIdentity => Recorded["server-identity"];

    /// <summary>The tables there are, with when each was made and changed and its description: what the navigator lists.</summary>
    public static string Tables => Recorded["tables"];

    /// <summary>The stored procedures and functions there are, sent with the list of tables.</summary>
    public static string Routines => Recorded["routines"];

    /// <summary>The database's own description, if it has one.</summary>
    public static string DatabaseDescription => Recorded["database-description"];

    /// <summary>Every column of every table, with its type as SQL Server's catalog describes one: sent when a table is opened.</summary>
    public static string Columns => Recorded["columns"];

    /// <summary>The foreign keys between tables, column by column: sent when a table is opened, to offer its related tables.</summary>
    public static string ForeignKeys => Recorded["foreign-keys"];

    /// <summary>The columns of each table's primary key and unique indexes: sent when a table is opened.</summary>
    public static string UniqueKeys => Recorded["unique-keys"];

    /// <summary>How many rows a table has, and how much room it takes: sent when a table is opened, naming it. The one kept is for <c>[main].[trades]</c>.</summary>
    public static string TableSize => Recorded["table-size"];

    private static readonly Dictionary<string, Func<CatalogSession, CancellationToken, ValueTask<CatalogAnswer>>> ByForm = new(StringComparer.Ordinal)
    {
        [Recordings.Form(ServerIdentity)] = (session, _) => ValueTask.FromResult(Identity(session)),
        [Recordings.Form(Tables)] = TablesListedAsync,
        [Recordings.Form(Routines)] = (_, _) => ValueTask.FromResult(NoRoutines),
        [Recordings.Form(DatabaseDescription)] = (_, _) => ValueTask.FromResult(NoDescription),
        [Recordings.Form(Columns)] = ColumnsListedAsync,
        [Recordings.Form(ForeignKeys)] = (_, _) => ValueTask.FromResult(NoForeignKeys),
        [Recordings.Form(UniqueKeys)] = UniqueKeysListedAsync,
    };

    public async ValueTask<CatalogAnswer?> AnswerAsync(CatalogQuestion question, CatalogSession session, CancellationToken ct) =>
        question.Values.Count == 0 && ByForm.TryGetValue(question.Form, out var answer) ? await answer(session, ct).ConfigureAwait(false) : null;

    /// <summary>
    /// The version as SQL Server writes it, since the connector reads its number from that text, with the
    /// name ChalkQL in it; the edition of a server on its own machine, which is not a cloud service; and
    /// text that is not UTF-8 in <c>char</c> columns, since ChalkQL sends all text as <c>nvarchar</c>.
    /// </summary>
    private static CatalogAnswer Identity(CatalogSession session)
    {
        return CatalogAnswer.Of(
            "excel/server-identity",
            [("_VERSION", TypeKind.String), ("_EDITION", TypeKind.String), ("_IS_SAAS", TypeKind.I32), ("_UTF8_COLLATION", TypeKind.I32)],
            [
                VersionText(session.Options),
                "3",
                0,
                0,
            ]);
    }

    /// <summary>
    /// ChalkQL's schemas and tables the caller may see, each under the database the connection named, as a table and not a view.
    /// ChalkQL keeps no day a table was made or changed, and no descriptions: those are null.
    /// </summary>
    private static async ValueTask<CatalogAnswer> TablesListedAsync(CatalogSession session, CancellationToken ct) => new(
        "excel/tables",
        [
            ("TABLE_CATALOG", TypeKind.String), ("TABLE_SCHEMA", TypeKind.String), ("TABLE_NAME", TypeKind.String),
            ("TABLE_TYPE", TypeKind.String), ("CREATED_DATE", TypeKind.Timestamp), ("MODIFIED_DATE", TypeKind.Timestamp),
            ("DESCRIPTION", TypeKind.String),
        ],
        [
            .. (await session.TablesAsync(TablesWanted.All, ct).ConfigureAwait(false))
                .Select(t => new object?[] { session.Database, t.Schema, t.Name, "BASE TABLE", null, null, null }),
        ]);

    /// <summary>
    /// Every column of every table, in the catalog's order, with its type under the SQL Server name it is
    /// sent as and the numbers SQL Server's catalog gives for that type. No column has a default or an
    /// expression, and none is writable: ChalkQL has no statements that change data.
    /// </summary>
    private static async ValueTask<CatalogAnswer> ColumnsListedAsync(CatalogSession session, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        foreach (var table in await session.TablesAsync(TablesWanted.All, ct).ConfigureAwait(false))
        {
            // Numbered among the columns listed: a gap would tell of one that is not.
            for (var i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                var type = SqlServerType.Of(column.Type);
                rows.Add(
                [
                    table.Schema, table.Name, column.Name, (long)(i + 1), column.Type.Nullable, type.Name, type.Radix, type.Precision,
                    type.Scale, type.DateTimePrecision, type.CharacterLength, SystemProcedures.DescriptionOf(column), null, null, 0, null,
                ]);
            }
        }

        return new CatalogAnswer(
            "excel/columns",
            [
                ("TABLE_SCHEMA", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("COLUMN_NAME", TypeKind.String),
                ("ORDINAL_POSITION", TypeKind.I64), ("IS_NULLABLE", TypeKind.Bool), ("DATA_TYPE", TypeKind.String),
                ("NUMERIC_PRECISION_RADIX", TypeKind.I32), ("NUMERIC_PRECISION", TypeKind.I32), ("NUMERIC_SCALE", TypeKind.I32),
                ("DATETIME_PRECISION", TypeKind.I32), ("CHARACTER_MAXIMUM_LENGTH", TypeKind.I32), ("DESCRIPTION", TypeKind.String),
                ("COLUMN_DEFAULT", TypeKind.String), ("COLUMN_EXPRESSION", TypeKind.String), ("IS_WRITABLE", TypeKind.I32),
                ("FIELD_CAPTION", TypeKind.I32),
            ],
            rows);
    }

    /// <summary>ChalkQL has no stored procedures or functions of a caller's own to call: no rows.</summary>
    private static CatalogAnswer NoRoutines => CatalogAnswer.Of(
        "excel/routines",
        [
            ("ROUTINE_SCHEMA", TypeKind.String), ("ROUTINE_NAME", TypeKind.String), ("ROUTINE_TYPE", TypeKind.String),
            ("CREATED_DATE", TypeKind.Timestamp), ("MODIFIED_DATE", TypeKind.Timestamp), ("DESCRIPTION", TypeKind.String),
        ]);

    /// <summary>Each table's unique keys, column by column in key order.</summary>
    private static async ValueTask<CatalogAnswer> UniqueKeysListedAsync(CatalogSession session, CancellationToken ct) => new CatalogAnswer(
        "excel/unique-keys",
        [
            ("TABLE_SCHEMA", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("INDEX_NAME", TypeKind.String),
            ("COLUMN_NAME", TypeKind.String), ("ORDINAL_POSITION", TypeKind.I64), ("PRIMARY_KEY", TypeKind.Bool),
        ],
        [
            .. (await session.TablesAsync(TablesWanted.All, ct).ConfigureAwait(false))
                .SelectMany(table => table.Keys.SelectMany(key => key.Columns.Select((column, i) =>
                    new object?[] { table.Schema, table.Name, SystemProcedures.KeyName(table, key), column, (long)(i + 1), key.First }))),
        ]).OrderedBy("INDEX_NAME", "TABLE_SCHEMA", "TABLE_NAME", "ORDINAL_POSITION");

    /// <summary>
    /// No foreign keys are listed. The catalog's relations are not offered to the connector yet: it would add a
    /// column of related rows to every table it opens, with statements of its own.
    /// </summary>
    private static CatalogAnswer NoForeignKeys => CatalogAnswer.Of(
        "excel/foreign-keys",
        [
            ("FK_NAME", TypeKind.String), ("ORDINAL", TypeKind.I64), ("TABLE_SCHEMA_1", TypeKind.String),
            ("TABLE_NAME_1", TypeKind.String), ("PK_COLUMN_NAME_1", TypeKind.String), ("TABLE_SCHEMA_2", TypeKind.String),
            ("TABLE_NAME_2", TypeKind.String), ("PK_COLUMN_NAME_2", TypeKind.String), ("constraint_object_id", TypeKind.I32),
            ("constraint_column_id", TypeKind.I32),
        ]);

    /// <summary>ChalkQL has no description of a database: no rows.</summary>
    private static CatalogAnswer NoDescription => CatalogAnswer.Of("excel/database-description", [("DESCRIPTION", TypeKind.String)]);

    /// <summary>The version as SQL Server writes it, with the server's own name in it.</summary>
    public static string VersionText(ChalkTdsOptions options)
    {
        var version = options.ReportedVersion;
        return $"Microsoft SQL Server {Year(version)} - {version.Major}.{version.Minor}.{Math.Max(0, version.Build)}.0 ({options.ServerName})";
    }

    private static string Year(Version version) => version.Major switch
    {
        >= 16 => "2022",
        15 => "2019",
        14 => "2017",
        13 => "2016",
        12 => "2014",
        _ => "2012",
    };
}
