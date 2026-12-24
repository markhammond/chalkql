using Apache.Arrow;
using Apache.Arrow.Types;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>A small result the endpoint makes itself: its columns, and its rows as one batch.</summary>
internal sealed class ConnectorAnswer(IReadOnlyList<TdsColumn> columns, RecordBatch rows)
{
    private static readonly TimestampType Stamp = new(TimeUnit.Microsecond, (string?)null);

    public IReadOnlyList<TdsColumn> Columns { get; } = columns;

    public RecordBatch Rows { get; } = rows;

    /// <summary>
    /// A result from its rows' values in order: text, whole numbers and bits. A timestamp column is for
    /// what ChalkQL has no value of, such as the day a table was made, and is always null.
    /// </summary>
    public static ConnectorAnswer Of((string Name, TypeKind Kind)[] columns, params object?[][] rows)
    {
        var arrays = new IArrowArray[columns.Length];
        var fields = new Field[columns.Length];
        for (var c = 0; c < columns.Length; c++)
        {
            switch (columns[c].Kind)
            {
                case TypeKind.String:
                    var text = new StringArray.Builder();
                    foreach (var row in rows)
                    {
                        if (row[c] is string value)
                        {
                            text.Append(value);
                        }
                        else
                        {
                            text.AppendNull();
                        }
                    }

                    arrays[c] = text.Build();
                    fields[c] = new Field(columns[c].Name, StringType.Default, nullable: true);
                    break;

                case TypeKind.I32:
                    var numbers = new Int32Array.Builder();
                    foreach (var row in rows)
                    {
                        if (row[c] is int value)
                        {
                            numbers.Append(value);
                        }
                        else
                        {
                            numbers.AppendNull();
                        }
                    }

                    arrays[c] = numbers.Build();
                    fields[c] = new Field(columns[c].Name, Int32Type.Default, nullable: true);
                    break;

                case TypeKind.I64:
                    var longs = new Int64Array.Builder();
                    foreach (var row in rows)
                    {
                        if (row[c] is long value)
                        {
                            longs.Append(value);
                        }
                        else
                        {
                            longs.AppendNull();
                        }
                    }

                    arrays[c] = longs.Build();
                    fields[c] = new Field(columns[c].Name, Int64Type.Default, nullable: true);
                    break;

                case TypeKind.Bool:
                    var bits = new BooleanArray.Builder();
                    foreach (var row in rows)
                    {
                        if (row[c] is bool value)
                        {
                            bits.Append(value);
                        }
                        else
                        {
                            bits.AppendNull();
                        }
                    }

                    arrays[c] = bits.Build();
                    fields[c] = new Field(columns[c].Name, BooleanType.Default, nullable: true);
                    break;

                case TypeKind.Timestamp:
                    var stamps = new TimestampArray.Builder(Stamp);
                    foreach (var _ in rows)
                    {
                        stamps.AppendNull();
                    }

                    arrays[c] = stamps.Build();
                    fields[c] = new Field(columns[c].Name, Stamp, nullable: true);
                    break;

                default:
                    throw new NotSupportedException($"An answer has no column of {columns[c].Kind} yet.");
            }
        }

        return new ConnectorAnswer(
            [.. columns.Select(c => TdsTypes.Column(c.Name, new ChalkType(c.Kind, Nullable: true)))],
            new RecordBatch(new Schema(fields, metadata: null), arrays, rows.Length));
    }
}

/// <summary>What an answer is made from: the server, and the database the connection named when it logged in.</summary>
internal sealed record ConnectorContext(TdsServer Server, string Database, RequestContext? Caller)
{
    /// <summary>The tables the caller may see, for a statement that asks what there is; empty for one that does not.</summary>
    public IReadOnlyList<CallerTable> Tables { get; init; } = [];
}

/// <summary>
/// The statements a client's SQL Server connector sends by itself, before any a person writes, and what
/// the endpoint answers them with. Each is here because a client was recorded sending it, and is kept as
/// it arrived, byte for byte, in <c>Recorded</c>: none is guessed at. A statement of SQL Server's own that
/// is not here is refused, as any statement ChalkQL cannot read is, and its text can then be recorded and
/// added.
/// </summary>
/// <remarks>
/// <para>
/// A statement is recognised by its whole text, with runs of white space counted as one. The answers say
/// what ChalkQL is and has, in the shape the connector reads: they are not SQL Server's answers.
/// </para>
/// <para>
/// Recorded so far from Excel for Mac 16.118, whose program names itself "Mashup Engine": Power Query's
/// SQL Server connector, connecting, listing what there is, and opening a table.
/// </para>
/// <para>
/// Under an access policy the lists hold what the caller may use as a value, and no more: not a table or a
/// column that is not theirs, not a key naming one, and not how many rows a table has. A column they may only
/// aggregate is left out too, though a statement may aggregate it: the connector opens a table by naming
/// every column listed, so one that is refused as a value would leave the table impossible to open.
/// </para>
/// </remarks>
internal static class ConnectorStatements
{
    /// <summary>What the server is: sent first, and the connector decides by it what SQL to write.</summary>
    public static readonly string ServerIdentity = Load("server-identity");

    /// <summary>The tables there are, with when each was made and changed and its description: what the navigator lists.</summary>
    public static readonly string Tables = Load("tables");

    /// <summary>The stored procedures and functions there are, sent with the list of tables.</summary>
    public static readonly string Routines = Load("routines");

    /// <summary>The database's own description, if it has one.</summary>
    public static readonly string DatabaseDescription = Load("database-description");

    /// <summary>Every column of every table, with its type as SQL Server's catalog describes one: sent when a table is opened.</summary>
    public static readonly string Columns = Load("columns");

    /// <summary>The foreign keys between tables, column by column: sent when a table is opened, to offer its related tables.</summary>
    public static readonly string ForeignKeys = Load("foreign-keys");

    /// <summary>The columns of each table's primary key and unique indexes: sent when a table is opened.</summary>
    public static readonly string UniqueKeys = Load("unique-keys");

    /// <summary>
    /// How many rows a table has, and how much room it takes: sent when a table is opened, naming it. The
    /// one kept is for <c>[main].[trades]</c>; any table's name is taken in its place.
    /// </summary>
    public static readonly string TableSize = Load("table-size");

    private static readonly Dictionary<string, Func<ConnectorContext, ConnectorAnswer>> ByForm = new(StringComparer.Ordinal)
    {
        [Form(ServerIdentity)] = Identity,
        [Form(Tables)] = TablesListed,
        [Form(Routines)] = NoRoutines,
        [Form(DatabaseDescription)] = NoDescription,
        [Form(Columns)] = ColumnsListed,
        [Form(ForeignKeys)] = NoForeignKeys,
        [Form(UniqueKeys)] = UniqueKeysListed,
    };

    /// <summary>Those that ask what tables there are, or what is in them.</summary>
    private static readonly HashSet<string> AskForTables = new([Form(Tables), Form(Columns), Form(UniqueKeys)], StringComparer.Ordinal);

    /// <summary>Every recorded statement, by the name of its file, for the tests that replay them.</summary>
    public static IReadOnlyDictionary<string, string> Recorded { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["server-identity"] = ServerIdentity,
        ["tables"] = Tables,
        ["routines"] = Routines,
        ["database-description"] = DatabaseDescription,
        ["columns"] = Columns,
        ["foreign-keys"] = ForeignKeys,
        ["unique-keys"] = UniqueKeys,
        ["table-size"] = TableSize,
    };

    /// <summary>The names of the statements kept in the assembly, as files: each must have an answer.</summary>
    public static IReadOnlyList<string> Files { get; } =
    [
        .. typeof(ConnectorStatements).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..^4])
            .Order(StringComparer.Ordinal),
    ];

    private const string Prefix = "Chalk.Tds.Recorded.";

    /// <summary>The name a recorded statement is kept under, for the log.</summary>
    public static string NameOf(string sql)
    {
        var form = Form(sql);
        return Recorded.FirstOrDefault(r => Form(r.Value) == form).Key ?? "table-size";
    }

    /// <summary>The answer to <paramref name="sql"/>, when it is a statement a connector was recorded sending.</summary>
    public static async ValueTask<ConnectorAnswer?> AnswerAsync(string sql, ConnectorContext context, CancellationToken ct)
    {
        var form = Form(sql);
        if (ByForm.TryGetValue(form, out var answer))
        {
            return answer(AskForTables.Contains(form)
                ? context with { Tables = await context.Server.TablesAsync(context.Caller, named: null, ct).ConfigureAwait(false) }
                : context);
        }

        if (SizeOf.Match(form) is not { Success: true } match)
        {
            return null;
        }

        var (schema, table) = (Unquoted(match.Groups["schema"].Value), Unquoted(match.Groups["table"].Value));
        var found = await context.Server.TablesAsync(context.Caller, (schema, table), ct).ConfigureAwait(false);
        return found.Count == 0
            // Word for word the same for a table there is not and one the caller may not see.
            ? throw new TdsRefusal("The table whose size was asked for is not one this server has.")
            : SizeListed(table, context.Server.RowCountFor(schema, table));
    }

    /// <summary>The recorded call for a table's size, with the table's two-part name as its one moving part.</summary>
    private static readonly System.Text.RegularExpressions.Regex SizeOf = new(
        @"^sp_spaceused N'\[(?<schema>(?:[^\]]|\]\])*)\]\.\[(?<table>(?:[^\]]|\]\])*)\]';$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>A name as it was before it was put in brackets, inside a text literal.</summary>
    private static string Unquoted(string name) =>
        name.Replace("]]", "]", StringComparison.Ordinal).Replace("''", "'", StringComparison.Ordinal);

    /// <summary>A statement's text as it is compared: trimmed, with each run of white space as one space.</summary>
    internal static string Form(string sql)
    {
        var form = new System.Text.StringBuilder(sql.Length);
        var gap = false;
        foreach (var c in sql)
        {
            if (char.IsWhiteSpace(c))
            {
                gap = form.Length > 0;
                continue;
            }

            if (gap)
            {
                form.Append(' ');
                gap = false;
            }

            form.Append(c);
        }

        return form.ToString();
    }

    private static string Load(string name)
    {
        using var stream = typeof(ConnectorStatements).Assembly.GetManifestResourceStream(Prefix + name + ".sql")
            ?? throw new InvalidOperationException($"The recorded statement '{name}' is not in the assembly.");
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// The version as SQL Server writes it, since the connector reads its number from that text, with the
    /// name ChalkQL in it; the edition of a server on its own machine, which is not a cloud service; and
    /// text that is not UTF-8 in <c>char</c> columns, since ChalkQL sends all text as <c>nvarchar</c>.
    /// </summary>
    private static ConnectorAnswer Identity(ConnectorContext context)
    {
        var server = context.Server;
        var version = server.Options.ReportedVersion;
        return ConnectorAnswer.Of(
            [("_VERSION", TypeKind.String), ("_EDITION", TypeKind.String), ("_IS_SAAS", TypeKind.I32), ("_UTF8_COLLATION", TypeKind.I32)],
            [
                $"Microsoft SQL Server {Year(version)} - {version.Major}.{version.Minor}.{Math.Max(0, version.Build)}.0 ({server.Options.ServerName})",
                "3",
                0,
                0,
            ]);
    }

    /// <summary>
    /// ChalkQL's schemas and tables the caller may see, each under the database the connection named, as a table and not a view.
    /// ChalkQL keeps no day a table was made or changed, and no descriptions: those are null.
    /// </summary>
    private static ConnectorAnswer TablesListed(ConnectorContext context)
    {
        var rows = context.Tables
            .Select(t => new object?[] { context.Database, t.Schema, t.Name, "BASE TABLE", null, null, null })
            .ToArray();
        return ConnectorAnswer.Of(
            [
                ("TABLE_CATALOG", TypeKind.String), ("TABLE_SCHEMA", TypeKind.String), ("TABLE_NAME", TypeKind.String),
                ("TABLE_TYPE", TypeKind.String), ("CREATED_DATE", TypeKind.Timestamp), ("MODIFIED_DATE", TypeKind.Timestamp),
                ("DESCRIPTION", TypeKind.String),
            ],
            rows);
    }

    /// <summary>
    /// Every column of every table, in the catalog's order, with its type under the SQL Server name it is
    /// sent as and the numbers SQL Server's catalog gives for that type. A column the caller may only
    /// aggregate says so in its description, and names the aggregates. No column has a default or an
    /// expression, and none is writable: ChalkQL has no statements that change data.
    /// </summary>
    private static ConnectorAnswer ColumnsListed(ConnectorContext context)
    {
        var rows = new List<object?[]>();
        foreach (var table in context.Tables)
        {
            // Numbered among the columns listed: a gap would tell of one that is not.
            for (var i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                var type = SqlServerType.Of(column.Type);
                rows.Add(
                [
                    table.Schema, table.Name, column.Name, (long)(i + 1), column.Type.Nullable, type.Name, type.Radix, type.Precision,
                    type.Scale, type.DateTimePrecision, type.CharacterLength, DescriptionOf(column), null, null, 0, null,
                ]);
            }
        }

        return ConnectorAnswer.Of(
            [
                ("TABLE_SCHEMA", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("COLUMN_NAME", TypeKind.String),
                ("ORDINAL_POSITION", TypeKind.I64), ("IS_NULLABLE", TypeKind.Bool), ("DATA_TYPE", TypeKind.String),
                ("NUMERIC_PRECISION_RADIX", TypeKind.I32), ("NUMERIC_PRECISION", TypeKind.I32), ("NUMERIC_SCALE", TypeKind.I32),
                ("DATETIME_PRECISION", TypeKind.I32), ("CHARACTER_MAXIMUM_LENGTH", TypeKind.I32), ("DESCRIPTION", TypeKind.String),
                ("COLUMN_DEFAULT", TypeKind.String), ("COLUMN_EXPRESSION", TypeKind.String), ("IS_WRITABLE", TypeKind.I32),
                ("FIELD_CAPTION", TypeKind.I32),
            ],
            [.. rows]);
    }

    /// <remarks><c>SUM0</c> is left out: a policy names it for the planner, and no statement can.</remarks>
    private static string? DescriptionOf(CallerColumn column) => column.Aggregates is { } aggregates
        ? $"Aggregates only: {string.Join(", ", aggregates.Where(a => !string.Equals(a, "SUM0", StringComparison.OrdinalIgnoreCase)))}."
        : null;

    /// <summary>ChalkQL has no stored procedures or functions of a caller's own to call: no rows.</summary>
    private static ConnectorAnswer NoRoutines(ConnectorContext context) =>
        ConnectorAnswer.Of(
            [
                ("ROUTINE_SCHEMA", TypeKind.String), ("ROUTINE_NAME", TypeKind.String), ("ROUTINE_TYPE", TypeKind.String),
                ("CREATED_DATE", TypeKind.Timestamp), ("MODIFIED_DATE", TypeKind.Timestamp), ("DESCRIPTION", TypeKind.String),
            ]);

    /// <summary>
    /// Each table's unique keys, column by column in key order. ChalkQL's keys have no names, so each is
    /// named for its table; the first a table declares is called its primary key.
    /// </summary>
    private static ConnectorAnswer UniqueKeysListed(ConnectorContext context)
    {
        var rows = new List<object?[]>();
        foreach (var table in context.Tables)
        {
            for (var k = 0; k < table.Keys.Count; k++)
            {
                var key = table.Keys[k];
                var name = key.First ? "PK_" + table.Name : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"UQ_{table.Name}_{k + 1}");
                for (var i = 0; i < key.Columns.Count; i++)
                {
                    rows.Add([table.Schema, table.Name, name, key.Columns[i], (long)(i + 1), key.First]);
                }
            }
        }

        return ConnectorAnswer.Of(
            [
                ("TABLE_SCHEMA", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("INDEX_NAME", TypeKind.String),
                ("COLUMN_NAME", TypeKind.String), ("ORDINAL_POSITION", TypeKind.I64), ("PRIMARY_KEY", TypeKind.Bool),
            ],
            [.. rows
                .OrderBy(r => (string)r[2]!, StringComparer.Ordinal)
                .ThenBy(r => (string)r[0]!, StringComparer.Ordinal)
                .ThenBy(r => (string)r[1]!, StringComparer.Ordinal)
                .ThenBy(r => (long)r[4]!)]);
    }

    /// <summary>
    /// A table's row count as the catalog has it, in the columns <c>sp_spaceused</c> answers with. ChalkQL
    /// keeps no measure of the room a table takes: those are zero.
    /// </summary>
    private static ConnectorAnswer SizeListed(string table, long rowCount) =>
        ConnectorAnswer.Of(
            [
                ("name", TypeKind.String), ("rows", TypeKind.String), ("reserved", TypeKind.String), ("data", TypeKind.String),
                ("index_size", TypeKind.String), ("unused", TypeKind.String),
            ],
            [
                table,
                Math.Max(0, rowCount).ToString(System.Globalization.CultureInfo.InvariantCulture),
                "0 KB",
                "0 KB",
                "0 KB",
                "0 KB",
            ]);

    /// <summary>
    /// No foreign keys are listed. The catalog's referential constraints are not offered to the connector
    /// yet: it would add a column of related rows to every table it opens, with statements of its own.
    /// </summary>
    private static ConnectorAnswer NoForeignKeys(ConnectorContext context) =>
        ConnectorAnswer.Of(
            [
                ("FK_NAME", TypeKind.String), ("ORDINAL", TypeKind.I64), ("TABLE_SCHEMA_1", TypeKind.String),
                ("TABLE_NAME_1", TypeKind.String), ("PK_COLUMN_NAME_1", TypeKind.String), ("TABLE_SCHEMA_2", TypeKind.String),
                ("TABLE_NAME_2", TypeKind.String), ("PK_COLUMN_NAME_2", TypeKind.String), ("constraint_object_id", TypeKind.I32),
                ("constraint_column_id", TypeKind.I32),
            ]);

    /// <summary>ChalkQL has no description of a database: no rows.</summary>
    private static ConnectorAnswer NoDescription(ConnectorContext context) =>
        ConnectorAnswer.Of([("DESCRIPTION", TypeKind.String)]);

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

/// <summary>
/// A ChalkQL type as SQL Server's catalog would describe the type it is sent as (see <see cref="TdsTypes"/>):
/// its name, and the numbers <c>sys.columns</c> holds for it.
/// </summary>
internal readonly record struct SqlServerType(string Name, int? Radix, int Precision, int? Scale, int? DateTimePrecision, int? CharacterLength)
{
    public static SqlServerType Of(ChalkType type) => type.Kind switch
    {
        TypeKind.Bool => new("bit", 10, 1, 0, null, null),
        TypeKind.I8 or TypeKind.I16 => new("smallint", 10, 5, 0, null, null),
        TypeKind.I32 => new("int", 10, 10, 0, null, null),
        TypeKind.I64 => new("bigint", 10, 19, 0, null, null),
        TypeKind.Fp32 => new("real", 2, 24, null, null, null),
        TypeKind.Fp64 => new("float", 2, 53, null, null, null),
        TypeKind.Decimal => new("decimal", 10, type.Precision is > 0 and <= 38 ? type.Precision : 38, Math.Clamp(type.Scale, 0, 38), null, null),
        TypeKind.Binary => new("varbinary", null, 0, 0, null, -1),
        TypeKind.Date => new("date", null, 10, 0, 0, null),
        TypeKind.Time => new("time", null, 16, 7, 7, null),
        TypeKind.Timestamp => new("datetime2", null, 27, 7, 7, null),
        TypeKind.TimestampTz => new("datetimeoffset", null, 34, 7, 7, null),
        TypeKind.Uuid => new("uniqueidentifier", null, 0, 0, null, null),
        // Text, and what is sent as text. An unbounded nvarchar's length comes out as 0 by the recorded
        // statement's own arithmetic, half of the -1 SQL Server keeps for it.
        _ => new("nvarchar", null, 0, 0, null, 0),
    };
}
