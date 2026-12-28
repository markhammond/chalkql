using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using TypeKind = Chalk.Ir.TypeKind;

namespace Chalk.Tds;

/// <summary>
/// Who asks, and what they may be told: the caller's catalog, the server's options, the database the connection
/// named, and the caller's user name and request context.
/// </summary>
internal sealed record CatalogSession(CallerCatalog Catalog, ChalkTdsOptions Options, string Database, string User, RequestContext? Caller)
{
    /// <summary>The parameters of a statement of the caller's, each with the type it is used as.</summary>
    public required Func<string, CancellationToken, Task<IReadOnlyList<Client.ParameterDescriptor>>> ParametersOf { get; init; }

    public Task<IReadOnlyList<CallerTable>> TablesAsync(TablesWanted wanted, CancellationToken ct) => Catalog.TablesAsync(Caller, wanted, ct);
}

/// <summary>
/// SQL Server's catalog procedures, answered from what the caller may see: how a client that speaks its protocol
/// lists tables, columns, keys and indexes, and asks what a statement's parameters are, whichever client it is.
/// Their parameters, columns and codes are as Microsoft documents them.
/// </summary>
/// <remarks>
/// <para>
/// Only those a client was recorded calling are here. A client calls one by name, or writes the call as a
/// statement; its driver may also wrap the call in a script of its own, which that client's adapter unwraps.
/// </para>
/// <para>
/// A database is the one the connection named: ChalkQL's schemas and tables are told of under it, and a question
/// about any other is refused. A table the caller may not see is answered as one there is not, with no rows.
/// </para>
/// </remarks>
internal static class SystemProcedures
{
    private delegate ValueTask<CatalogAnswer> Procedure(Arguments arguments, CatalogSession session, CancellationToken ct);

    private static readonly string[] OfTables = ["@table_name", "@table_owner", "@table_qualifier"];

    private static readonly Dictionary<string, (string[] Parameters, Procedure Answer)> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sp_tables"] = ([.. OfTables, "@table_type", "@fUsePattern"], TablesAsync),
        // The name scope says which of a table's sparse columns are wanted. ChalkQL has none.
        ["sp_columns_100"] = ([.. OfTables, "@column_name", "@NameScope", "@ODBCVer", "@fUsePattern"], ColumnsAsync),
        ["sp_columns_170"] = ([.. OfTables, "@column_name", "@NameScope", "@ODBCVer", "@fUsePattern"], ColumnsAsync),
        ["sp_pkeys"] = (OfTables, PrimaryKeysAsync),
        ["sp_fkeys"] = (["@pktable_name", "@pktable_owner", "@pktable_qualifier", "@fktable_name", "@fktable_owner", "@fktable_qualifier"], ForeignKeysAsync),
        ["sp_statistics"] = ([.. OfTables, "@index_name", "@is_unique", "@accuracy"], IndexesAsync),
        ["sp_statistics_100"] = ([.. OfTables, "@index_name", "@is_unique", "@accuracy"], IndexesAsync),
        ["sp_special_columns_100"] = ([.. OfTables, "@col_type", "@scope", "@nullable", "@ODBCVer"], RowIdentifierAsync),
        ["sp_table_privileges"] = ([.. OfTables, "@fUsePattern"], TablePrivilegesAsync),
        ["sp_column_privileges"] = ([.. OfTables, "@column_name"], ColumnPrivilegesAsync),
        ["sp_stored_procedures"] = (["@sp_name", "@sp_owner", "@sp_qualifier", "@fUsePattern"], NoProcedures),
        ["sp_sproc_columns_100"] =
            (["@procedure_name", "@procedure_owner", "@procedure_qualifier", "@column_name", "@ODBCVer", "@fUsePattern"], NoProcedureColumns),
        ["sp_datatype_info_100"] = (["@data_type", "@ODBCVer"], Types),
        ["sp_spaceused"] = (["@objname"], SizeAsync),
        ["sp_describe_undeclared_parameters"] = (["@tsql", "@params"], ParametersAsync),
    };

    /// <summary>What the procedure answers, or a refusal: of a procedure there is not, or of a call it does not take.</summary>
    public static ValueTask<CatalogAnswer> CallAsync(ProcedureCall call, CatalogSession session, CancellationToken ct) =>
        ByName.TryGetValue(call.Name, out var procedure)
            ? procedure.Answer(Arguments.Of(call, procedure.Parameters, session), session, ct)
            : throw new TdsRefusal(
                $"The procedure {call.Name} is not one this server has: it runs statements, and has only the procedures of SQL Server's that "
                + "say what there is.");

    // ------------------------------------------------------------------ tables and columns

    private static async ValueTask<CatalogAnswer> TablesAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        // Everything ChalkQL lists is a table: one it computes, too, is read as any other.
        var wanted = given.Text("@table_type") is not { } types || types.Contains("'TABLE'", StringComparison.OrdinalIgnoreCase);
        var tables = wanted ? await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: true), ct).ConfigureAwait(false) : [];
        return new CatalogAnswer(
            "sp_tables",
            [
                ("TABLE_QUALIFIER", TypeKind.String), ("TABLE_OWNER", TypeKind.String), ("TABLE_NAME", TypeKind.String),
                ("TABLE_TYPE", TypeKind.String), ("REMARKS", TypeKind.String),
            ],
            [.. tables.Select(t => new object?[] { session.Database, t.Schema, t.Name, "TABLE", null })]);
    }

    private static async ValueTask<CatalogAnswer> ColumnsAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        var version = given.Number("@ODBCVer") ?? 2;
        var named = given.Names("@column_name", patterns: true);
        var rows = new List<object?[]>();
        foreach (var table in await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: true), ct).ConfigureAwait(false))
        {
            // Numbered among the columns listed: a gap would tell of one that is not.
            for (var i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                if (!named(column.Name))
                {
                    continue;
                }

                var type = SqlServerType.Of(column.Type);
                var odbc = type.Odbc;
                rows.Add(
                [
                    session.Database, table.Schema, table.Name, column.Name, odbc.CodeIn(version), type.Name, odbc.Precision, odbc.Length,
                    odbc.Scale, odbc.Radix, column.Type.Nullable ? (short)1 : (short)0, DescriptionOf(column), null, odbc.DescriptorCode,
                    odbc.DateTimeCode, odbc.Octets, i + 1, column.Type.Nullable ? "YES" : "NO", (short)0, (short)0, (short)0, (short)0,
                    null, null, null, null, null, null, odbc.SqlServerCode,
                ]);
            }
        }

        return new CatalogAnswer(
            "sp_columns",
            [
                ("TABLE_QUALIFIER", TypeKind.String), ("TABLE_OWNER", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("COLUMN_NAME", TypeKind.String),
                ("DATA_TYPE", TypeKind.I16), ("TYPE_NAME", TypeKind.String), ("PRECISION", TypeKind.I32), ("LENGTH", TypeKind.I32),
                ("SCALE", TypeKind.I16), ("RADIX", TypeKind.I16), ("NULLABLE", TypeKind.I16), ("REMARKS", TypeKind.String),
                ("COLUMN_DEF", TypeKind.String), ("SQL_DATA_TYPE", TypeKind.I16), ("SQL_DATETIME_SUB", TypeKind.I16),
                ("CHAR_OCTET_LENGTH", TypeKind.I32), ("ORDINAL_POSITION", TypeKind.I32), ("IS_NULLABLE", TypeKind.String),
                ("SS_IS_SPARSE", TypeKind.I16), ("SS_IS_COLUMN_SET", TypeKind.I16), ("SS_IS_COMPUTED", TypeKind.I16), ("SS_IS_IDENTITY", TypeKind.I16),
                ("SS_UDT_CATALOG_NAME", TypeKind.String), ("SS_UDT_SCHEMA_NAME", TypeKind.String), ("SS_UDT_ASSEMBLY_TYPE_NAME", TypeKind.String),
                ("SS_XML_SCHEMACOLLECTION_CATALOG_NAME", TypeKind.String), ("SS_XML_SCHEMACOLLECTION_SCHEMA_NAME", TypeKind.String),
                ("SS_XML_SCHEMACOLLECTION_NAME", TypeKind.String), ("SS_DATA_TYPE", TypeKind.I16),
            ],
            rows);
    }

    /// <summary>What a column's description says: for one the caller may only aggregate, the aggregates; nothing for any other.</summary>
    /// <remarks><c>SUM0</c> is left out: a policy names it for the planner, and no statement can.</remarks>
    public static string? DescriptionOf(CallerColumn column) => column.Aggregates is { } aggregates
        ? $"Aggregates only: {string.Join(", ", aggregates.Where(a => !string.Equals(a, "SUM0", StringComparison.OrdinalIgnoreCase)))}."
        : null;

    /// <summary>
    /// A table's size: its row count as the catalog has it, and zero where nobody counted or the caller may not
    /// know. ChalkQL keeps no measure of the room a table takes: those are zero.
    /// </summary>
    private static async ValueTask<CatalogAnswer> SizeAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        var (schema, name) = ObjectNamed(given.Text("@objname"));
        var tables = await session.TablesAsync(new TablesWanted((s, t) => Same(s, schema) && Same(t, name)), ct).ConfigureAwait(false);
        if (tables.Count == 0)
        {
            // Word for word the same for a table there is not and one the caller may not see.
            throw new TdsRefusal("The table whose size was asked for is not one this server has.");
        }

        return CatalogAnswer.Of(
            "sp_spaceused",
            [
                ("name", TypeKind.String), ("rows", TypeKind.String), ("reserved", TypeKind.String), ("data", TypeKind.String),
                ("index_size", TypeKind.String), ("unused", TypeKind.String),
            ],
            [
                tables[0].Name, (session.Catalog.RowCountOf(tables[0]) ?? 0).ToString(CultureInfo.InvariantCulture), "0 KB", "0 KB", "0 KB", "0 KB",
            ]);
    }

    /// <summary>The schema and the table of a two-part name, with or without brackets.</summary>
    private static (string Schema, string Table) ObjectNamed(string? given)
    {
        var parts = new List<string>();
        for (var at = 0; given is not null && at <= given.Length;)
        {
            var part = new System.Text.StringBuilder();
            if (at < given.Length && given[at] == '[')
            {
                for (at++; at < given.Length && (given[at] != ']' || (at + 1 < given.Length && given[at + 1] == ']')); at++)
                {
                    at += given[at] == ']' ? 1 : 0;
                    part.Append(given[at]);
                }

                at++;
            }
            else
            {
                for (; at < given.Length && given[at] != '.'; at++)
                {
                    part.Append(given[at]);
                }
            }

            parts.Add(part.ToString());
            if (at < given.Length && given[at] != '.')
            {
                parts.Clear();
                break;
            }

            at++;
        }

        return parts is [var schema, var table]
            ? (schema, table)
            : throw new TdsRefusal("A table's size is asked for by its schema and its name, as in main.trades.");
    }

    // ------------------------------------------------------------------ keys, relations and indexes

    /// <summary>
    /// What a table's unique keys are called. ChalkQL's have no names, so each is named for its table; the first a
    /// table declares is called its primary key.
    /// </summary>
    public static string KeyName(CallerTable table, CallerKey key) => key.First
        ? "PK_" + table.Name
        : string.Create(CultureInfo.InvariantCulture, $"UQ_{table.Name}_{table.Keys.ToList().IndexOf(key) + 1}");

    private static async ValueTask<CatalogAnswer> PrimaryKeysAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        foreach (var table in await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: false, required: true), ct).ConfigureAwait(false))
        {
            if (table.Keys.FirstOrDefault(k => k.First) is { } key)
            {
                rows.AddRange(key.Columns.Select((column, i) => new object?[]
                {
                    session.Database, table.Schema, table.Name, column, (short)(i + 1), KeyName(table, key),
                }));
            }
        }

        return new CatalogAnswer(
            "sp_pkeys",
            [
                ("TABLE_QUALIFIER", TypeKind.String), ("TABLE_OWNER", TypeKind.String), ("TABLE_NAME", TypeKind.String),
                ("COLUMN_NAME", TypeKind.String), ("KEY_SEQ", TypeKind.I16), ("PK_NAME", TypeKind.String),
            ],
            rows);
    }

    /// <summary>
    /// The relations to a table, from one, or between two. Nothing here changes data, so what a change would do is
    /// always "no action".
    /// </summary>
    private static async ValueTask<CatalogAnswer> ForeignKeysAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        if (given.Text("@pktable_name") is null && given.Text("@fktable_name") is null)
        {
            throw new TdsRefusal("sp_fkeys is asked about a table: give @pktable_name, @fktable_name or both.");
        }

        const short NoAction = 1;
        const short NotDeferrable = 7;
        var relations = await session.Catalog.RelationsAsync(
            session.Caller,
            given.Tables("@fktable_name", "@fktable_owner", patterns: false),
            given.Tables("@pktable_name", "@pktable_owner", patterns: false),
            ct).ConfigureAwait(false);
        var referenced = relations.Select(r => r.To).ToHashSet();
        var tables = (await session.TablesAsync(new TablesWanted((schema, table) => referenced.Contains((schema, table))), ct).ConfigureAwait(false))
            .ToDictionary(t => (t.Schema, t.Name));

        var rows = new List<object?[]>();
        foreach (var (relation, name) in Named(relations))
        {
            var parent = tables[relation.To];
            var key = parent.Keys.FirstOrDefault(k => k.Columns.Order(StringComparer.Ordinal).SequenceEqual(relation.ReferencedColumns.Order(StringComparer.Ordinal)));
            rows.AddRange(relation.Columns.Select((column, i) => new object?[]
            {
                session.Database, relation.To.Schema, relation.To.Table, relation.ReferencedColumns[i],
                session.Database, relation.From.Schema, relation.From.Table, column,
                (short)(i + 1), NoAction, NoAction, name, key is null ? null : KeyName(parent, key), NotDeferrable,
            }));
        }

        return new CatalogAnswer(
            "sp_fkeys",
            [
                ("PKTABLE_QUALIFIER", TypeKind.String), ("PKTABLE_OWNER", TypeKind.String), ("PKTABLE_NAME", TypeKind.String), ("PKCOLUMN_NAME", TypeKind.String),
                ("FKTABLE_QUALIFIER", TypeKind.String), ("FKTABLE_OWNER", TypeKind.String), ("FKTABLE_NAME", TypeKind.String), ("FKCOLUMN_NAME", TypeKind.String),
                ("KEY_SEQ", TypeKind.I16), ("UPDATE_RULE", TypeKind.I16), ("DELETE_RULE", TypeKind.I16), ("FK_NAME", TypeKind.String),
                ("PK_NAME", TypeKind.String), ("DEFERRABILITY", TypeKind.I16),
            ],
            [
                .. rows
                    .OrderBy(r => (string)r[5]!, StringComparer.Ordinal)
                    .ThenBy(r => (string)r[6]!, StringComparer.Ordinal)
                    .ThenBy(r => (short)r[8]!)
                    .ThenBy(r => (string)r[11]!, StringComparer.Ordinal),
            ]);
    }

    /// <summary>Each relation with its name: the host's, or one made from its two tables' names, and numbered from the second on.</summary>
    public static IEnumerable<(CallerRelation Relation, string Name)> Named(IReadOnlyList<CallerRelation> relations)
    {
        var unnamed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var relation in relations)
        {
            var name = relation.Name;
            if (name.Length == 0)
            {
                var made = $"FK_{relation.From.Table}_{relation.To.Table}";
                var count = unnamed[made] = unnamed.GetValueOrDefault(made) + 1;
                name = count == 1 ? made : string.Create(CultureInfo.InvariantCulture, $"{made}_{count}");
            }

            yield return (relation, name);
        }
    }

    /// <summary>
    /// A table's unique keys and declared indexes, column by column, after one row of the table itself with its
    /// row count, where the caller may know it.
    /// </summary>
    private static async ValueTask<CatalogAnswer> IndexesAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        const short Clustered = 1;
        const short Hashed = 2;
        const short Other = 3;
        var named = given.Names("@index_name", patterns: true);
        var uniqueOnly = given.Text("@is_unique")?.Trim().Equals("Y", StringComparison.OrdinalIgnoreCase) == true;
        var rows = new List<object?[]>();
        foreach (var table in await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: false, required: true), ct).ConfigureAwait(false))
        {
            var count = session.Catalog.RowCountOf(table) is <= int.MaxValue and var known ? (int?)known : null;
            rows.Add([session.Database, table.Schema, table.Name, null, null, null, (short)0, null, null, null, count, null, null]);
            var indexes = table.Keys
                .Select(k => (Name: KeyName(table, k), Unique: true, Type: Other, k.Columns, Descending: (IReadOnlyList<bool>)[.. k.Columns.Select(_ => false)]))
                .Concat(table.Indexes.Select(i => (
                    i.Name,
                    i.Unique,
                    Type: i.Kind switch { Ir.IndexKind.Clustered => Clustered, Ir.IndexKind.Hash => Hashed, _ => Other },
                    i.Columns,
                    i.Descending)))
                .Where(i => named(i.Name) && (i.Unique || !uniqueOnly))
                .OrderBy(i => !i.Unique).ThenBy(i => i.Type).ThenBy(i => i.Name, StringComparer.Ordinal);
            foreach (var index in indexes)
            {
                rows.AddRange(index.Columns.Select((column, i) => new object?[]
                {
                    session.Database, table.Schema, table.Name, index.Unique ? (short)0 : (short)1, table.Name, index.Name, index.Type, (short)(i + 1), column,
                    index.Type == Hashed ? null : index.Descending[i] ? "D" : "A", null, null, null,
                }));
            }
        }

        return new CatalogAnswer(
            "sp_statistics",
            [
                ("TABLE_QUALIFIER", TypeKind.String), ("TABLE_OWNER", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("NON_UNIQUE", TypeKind.I16),
                ("INDEX_QUALIFIER", TypeKind.String), ("INDEX_NAME", TypeKind.String), ("TYPE", TypeKind.I16), ("SEQ_IN_INDEX", TypeKind.I16),
                ("COLUMN_NAME", TypeKind.String), ("COLLATION", TypeKind.String), ("CARDINALITY", TypeKind.I32), ("PAGES", TypeKind.I32),
                ("FILTER_CONDITION", TypeKind.String),
            ],
            rows);
    }

    /// <summary>
    /// The columns that tell one row of a table from another: its first unique key, or the first with no column
    /// that may be NULL when none may. No column changes by itself when its row does, which is the other question
    /// this answers.
    /// </summary>
    private static async ValueTask<CatalogAnswer> RowIdentifierAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        var version = given.Number("@ODBCVer") ?? 2;
        var changing = given.Text("@col_type")?.Trim().Equals("V", StringComparison.OrdinalIgnoreCase) == true;
        var neverNull = given.Text("@nullable")?.Trim().Equals("O", StringComparison.OrdinalIgnoreCase) == true;
        var rows = new List<object?[]>();
        foreach (var table in changing
            ? []
            : await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: false, required: true), ct).ConfigureAwait(false))
        {
            var columns = table.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
            var key = table.Keys.FirstOrDefault(k => !neverNull || k.Columns.All(c => !columns[c].Type.Nullable));
            rows.AddRange((key?.Columns ?? []).Select(c =>
            {
                var type = SqlServerType.Of(columns[c].Type);
                return new object?[]
                {
                    (short)0, c, type.Odbc.CodeIn(version), type.Name, type.Odbc.Precision, type.Odbc.Length, type.Odbc.Scale, (short)1,
                };
            }));
        }

        return new CatalogAnswer(
            "sp_special_columns",
            [
                ("SCOPE", TypeKind.I16), ("COLUMN_NAME", TypeKind.String), ("DATA_TYPE", TypeKind.I16), ("TYPE_NAME", TypeKind.String),
                ("PRECISION", TypeKind.I32), ("LENGTH", TypeKind.I32), ("SCALE", TypeKind.I16), ("PSEUDO_COLUMN", TypeKind.I16),
            ],
            rows);
    }

    // ------------------------------------------------------------------ what may be done with them

    /// <summary>What the caller may do with a table they may see: read it.</summary>
    private static async ValueTask<CatalogAnswer> TablePrivilegesAsync(Arguments given, CatalogSession session, CancellationToken ct) => new(
        "sp_table_privileges",
        [
            ("TABLE_QUALIFIER", TypeKind.String), ("TABLE_OWNER", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("GRANTOR", TypeKind.String),
            ("GRANTEE", TypeKind.String), ("PRIVILEGE", TypeKind.String), ("IS_GRANTABLE", TypeKind.String),
        ],
        [
            .. (await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: true), ct).ConfigureAwait(false))
                .Select(t => new object?[] { session.Database, t.Schema, t.Name, t.Schema, session.User, "SELECT", "NO" }),
        ]);

    /// <summary>
    /// What the caller may do with each column: read it. One they may only aggregate is not here, since there is
    /// no word for that.
    /// </summary>
    private static async ValueTask<CatalogAnswer> ColumnPrivilegesAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        var named = given.Names("@column_name", patterns: true);
        return new CatalogAnswer(
            "sp_column_privileges",
            [
                ("TABLE_QUALIFIER", TypeKind.String), ("TABLE_OWNER", TypeKind.String), ("TABLE_NAME", TypeKind.String), ("COLUMN_NAME", TypeKind.String),
                ("GRANTOR", TypeKind.String), ("GRANTEE", TypeKind.String), ("PRIVILEGE", TypeKind.String), ("IS_GRANTABLE", TypeKind.String),
            ],
            [
                .. (await session.TablesAsync(given.Tables("@table_name", "@table_owner", patterns: false, required: true), ct).ConfigureAwait(false))
                    .SelectMany(t => t.Columns
                        .Where(c => c.Aggregates is null && named(c.Name))
                        .OrderBy(c => c.Name, StringComparer.Ordinal)
                        .Select(c => new object?[] { session.Database, t.Schema, t.Name, c.Name, t.Schema, session.User, "SELECT", "NO" })),
            ]);
    }

    // ------------------------------------------------------------------ procedures, of which there are none, and types

    private static ValueTask<CatalogAnswer> NoProcedures(Arguments given, CatalogSession session, CancellationToken ct) =>
        ValueTask.FromResult(CatalogAnswer.Of(
            "sp_stored_procedures",
            [
                ("PROCEDURE_QUALIFIER", TypeKind.String), ("PROCEDURE_OWNER", TypeKind.String), ("PROCEDURE_NAME", TypeKind.String),
                ("NUM_INPUT_PARAMS", TypeKind.I32), ("NUM_OUTPUT_PARAMS", TypeKind.I32), ("NUM_RESULT_SETS", TypeKind.I32),
                ("REMARKS", TypeKind.String), ("PROCEDURE_TYPE", TypeKind.I16),
            ]));

    private static ValueTask<CatalogAnswer> NoProcedureColumns(Arguments given, CatalogSession session, CancellationToken ct) =>
        ValueTask.FromResult(CatalogAnswer.Of(
            "sp_sproc_columns",
            [
                ("PROCEDURE_QUALIFIER", TypeKind.String), ("PROCEDURE_OWNER", TypeKind.String), ("PROCEDURE_NAME", TypeKind.String),
                ("COLUMN_NAME", TypeKind.String), ("COLUMN_TYPE", TypeKind.I16), ("DATA_TYPE", TypeKind.I16), ("TYPE_NAME", TypeKind.String),
                ("PRECISION", TypeKind.I32), ("LENGTH", TypeKind.I32), ("SCALE", TypeKind.I16), ("RADIX", TypeKind.I16), ("NULLABLE", TypeKind.I16),
                ("REMARKS", TypeKind.String), ("COLUMN_DEF", TypeKind.String), ("SQL_DATA_TYPE", TypeKind.I16), ("SQL_DATETIME_SUB", TypeKind.I16),
                ("CHAR_OCTET_LENGTH", TypeKind.I32), ("ORDINAL_POSITION", TypeKind.I32), ("IS_NULLABLE", TypeKind.String),
            ]));

    /// <summary>The types a column can be, each at the size the endpoint sends it, and how a constant of it is written.</summary>
    private static ValueTask<CatalogAnswer> Types(Arguments given, CatalogSession session, CancellationToken ct)
    {
        // How a value may be searched for, in ODBC's numbers, which are JDBC's too.
        const short NotWithLike = 2;
        const short AnyWay = 3;
        var version = given.Number("@ODBCVer") ?? 2;
        var wanted = given.Number("@data_type") is { } code && code != 0 ? code : (int?)null;
        var rows = Listed.Select(l =>
        {
            var type = SqlServerType.Of(new ChalkType(l.Kind, Nullable: true, Precision: l.Kind == TypeKind.Decimal ? 38 : 0));
            var odbc = type.Odbc;
            var numeric = odbc.Radix is not null;
            (short? Least, short? Most) scale = l.Kind switch
            {
                TypeKind.Decimal => (0, 38),
                TypeKind.Time or TypeKind.Timestamp or TypeKind.TimestampTz => (7, 7),
                TypeKind.I16 or TypeKind.I32 or TypeKind.I64 or TypeKind.Date => (0, 0),
                _ => (null, null),
            };
            return new object?[]
            {
                type.Name, odbc.CodeIn(version), odbc.Precision, l.Before, l.After, l.Kind == TypeKind.Decimal ? "precision,scale" : null, (short)1,
                // Text is compared as it is written, whatever collation its columns are declared with.
                l.Kind == TypeKind.String ? (short)1 : (short)0, l.Kind == TypeKind.String ? AnyWay : NotWithLike,
                numeric ? (short)0 : null, (short)0, numeric ? (short)0 : null, type.Name, scale.Least, scale.Most, odbc.DescriptorCode, odbc.DateTimeCode,
                (int?)odbc.Radix, null, (short)0,
            };
        });
        return ValueTask.FromResult(new CatalogAnswer(
            "sp_datatype_info",
            [
                ("TYPE_NAME", TypeKind.String), ("DATA_TYPE", TypeKind.I16), ("PRECISION", TypeKind.I32), ("LITERAL_PREFIX", TypeKind.String),
                ("LITERAL_SUFFIX", TypeKind.String), ("CREATE_PARAMS", TypeKind.String), ("NULLABLE", TypeKind.I16), ("CASE_SENSITIVE", TypeKind.I16),
                ("SEARCHABLE", TypeKind.I16), ("UNSIGNED_ATTRIBUTE", TypeKind.I16), ("MONEY", TypeKind.I16), ("AUTO_INCREMENT", TypeKind.I16),
                ("LOCAL_TYPE_NAME", TypeKind.String), ("MINIMUM_SCALE", TypeKind.I16), ("MAXIMUM_SCALE", TypeKind.I16), ("SQL_DATA_TYPE", TypeKind.I16),
                ("SQL_DATETIME_SUB", TypeKind.I16), ("NUM_PREC_RADIX", TypeKind.I32), ("INTERVAL_PRECISION", TypeKind.I16), ("USERTYPE", TypeKind.I16),
            ],
            [.. rows.Where(r => wanted is null || (short)r[1]! == wanted).OrderBy(r => (short)r[1]!)]));
    }

    private static readonly (TypeKind Kind, string? Before, string? After)[] Listed =
    [
        (TypeKind.Bool, null, null),
        (TypeKind.I16, null, null),
        (TypeKind.I32, null, null),
        (TypeKind.I64, null, null),
        (TypeKind.Fp32, null, null),
        (TypeKind.Fp64, null, null),
        (TypeKind.Decimal, null, null),
        (TypeKind.String, "N'", "'"),
        (TypeKind.Binary, "0x", null),
        (TypeKind.Date, "'", "'"),
        (TypeKind.Time, "'", "'"),
        (TypeKind.Timestamp, "'", "'"),
        (TypeKind.TimestampTz, "'", "'"),
        (TypeKind.Uuid, "'", "'"),
    ];

    // ------------------------------------------------------------------ a statement's parameters

    /// <summary>
    /// The parameters of a statement that <c>@params</c> declares no type for, each with the type the statement
    /// uses it as.
    /// </summary>
    private static async ValueTask<CatalogAnswer> ParametersAsync(Arguments given, CatalogSession session, CancellationToken ct)
    {
        var sql = given.Text("@tsql") ?? throw new TdsRefusal("sp_describe_undeclared_parameters is asked about a statement: give @tsql.");
        var declared = TdsRequests.DeclaredNames(given.Text("@params"));
        var parameters = (await session.ParametersOf(sql, ct).ConfigureAwait(false))
            .Where(p => !declared.Contains("@" + p.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return new CatalogAnswer(
            "sp_describe_undeclared_parameters",
            [
                ("parameter_ordinal", TypeKind.I32), ("name", TypeKind.String), ("suggested_system_type_id", TypeKind.I32),
                ("suggested_system_type_name", TypeKind.String), ("suggested_max_length", TypeKind.I16), ("suggested_precision", TypeKind.I16),
                ("suggested_scale", TypeKind.I16), ("suggested_user_type_id", TypeKind.I32), ("suggested_user_type_database", TypeKind.String),
                ("suggested_user_type_schema", TypeKind.String), ("suggested_user_type_name", TypeKind.String),
                ("suggested_assembly_qualified_type_name", TypeKind.String), ("suggested_xml_collection_id", TypeKind.I32),
                ("suggested_xml_collection_database", TypeKind.String), ("suggested_xml_collection_schema", TypeKind.String),
                ("suggested_xml_collection_name", TypeKind.String), ("suggested_is_xml_document", TypeKind.Bool),
                ("suggested_is_case_sensitive", TypeKind.Bool), ("suggested_is_fixed_length_clr_type", TypeKind.Bool), ("suggested_is_input", TypeKind.Bool),
                ("suggested_is_output", TypeKind.Bool), ("formal_parameter_name", TypeKind.String), ("suggested_tds_type_id", TypeKind.I32),
                ("suggested_tds_length", TypeKind.I32),
            ],
            [
                .. parameters.Select((p, i) =>
                {
                    var type = SqlServerType.Of(p.Type);
                    var (id, length) = type.System;
                    var token = type.Name switch
                    {
                        "smallint" or "int" or "bigint" => TdsTypes.IntN,
                        "real" or "float" => TdsTypes.FloatN,
                        _ => id,
                    };
                    return new object?[]
                    {
                        i + 1, "@" + (p.Name ?? string.Create(CultureInfo.InvariantCulture, $"P{i}")), id, type.Declaration, length,
                        (short)type.Precision, (short)(type.Scale ?? 0), null, null, null, null, null, null, null, null, null, false,
                        type.Name == "nvarchar", false, true, false, null, token, length < 0 ? 0xFFFF : length,
                    };
                }),
            ]);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ a call's values

    /// <summary>A call's values by its procedure's parameters, with what a name among them means.</summary>
    private sealed class Arguments
    {
        /// <summary>The longest a name of 128 characters is with each of them in brackets, which is also SQL Server's limit.</summary>
        private const int MostCharacters = 384;

        private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);
        private string _procedure = string.Empty;

        public static Arguments Of(ProcedureCall call, string[] parameters, CatalogSession session)
        {
            var given = new Arguments { _procedure = call.Name };
            for (var i = 0; i < call.Arguments.Count; i++)
            {
                var (name, value) = call.Arguments[i];
                var parameter = string.IsNullOrEmpty(name)
                    ? i < parameters.Length ? parameters[i] : throw new TdsRefusal($"{call.Name} takes {parameters.Length} values, and was given {call.Arguments.Count}.")
                    : parameters.FirstOrDefault(p => Same(p, name)) ?? throw new TdsRefusal($"{call.Name} has no parameter {name}.");
                if (!given._values.TryAdd(parameter, value))
                {
                    throw new TdsRefusal($"{call.Name} was given {parameter} twice.");
                }
            }

            foreach (var qualifier in parameters.Where(p => p.EndsWith("_qualifier", StringComparison.OrdinalIgnoreCase)))
            {
                if (given.Text(qualifier) is { } database && !Same(database, session.Database))
                {
                    throw new TdsRefusal($"This connection is to the database {session.Database}, and {call.Name} was asked about another. Connect to that one.");
                }
            }

            return given;
        }

        public string? Text(string parameter) => _values.GetValueOrDefault(parameter) switch
        {
            null => null,
            string text => text,
            var other => Convert.ToString(other, CultureInfo.InvariantCulture),
        };

        public int? Number(string parameter) => Text(parameter) is not { } text
            ? null
            : int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                ? number
                : throw new TdsRefusal($"{_procedure} takes a whole number for {parameter}.");

        /// <summary>Whether a name is one asked for: any, when none was given.</summary>
        public Func<string, bool> Names(string parameter, bool patterns)
        {
            if (Text(parameter) is not { } wanted)
            {
                return _ => true;
            }

            if (wanted.Length > MostCharacters)
            {
                throw new TdsRefusal($"{_procedure} takes a name or a pattern of at most {MostCharacters} characters for {parameter}.");
            }

            // A client can say that the names it gives are names, and % in one is a character of it.
            patterns &= Text("@fUsePattern") is not ("0" or "False");
            return patterns ? name => NamePattern.Matches(wanted, name) : name => Same(name, wanted);
        }

        /// <summary>
        /// The tables asked for. Where no owner is given, those of every schema: a schema is ChalkQL's owner of a
        /// table, and each row says which it is of.
        /// </summary>
        public TablesWanted Tables(string table, string owner, bool patterns, bool required = false)
        {
            if (required && Text(table) is null)
            {
                throw new TdsRefusal($"{_procedure} is asked about a table: give {table}.");
            }

            var (names, owners) = (Names(table, patterns), Names(owner, patterns));
            return new TablesWanted((schema, name) => owners(schema) && names(name));
        }
    }
}
