using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Ado;

/// <summary>
/// A query in the database's own SQL registered as a table (D426, <c>docs/design/98-native-queries.md</c>):
/// what is checked of its text, and how the database is asked for its columns.
/// </summary>
internal static partial class AdoNativeQuery
{
    /// <summary>
    /// The query as a <c>FROM</c> reads it: the text in brackets, then the name. The line break ends a
    /// comment on the last line. No <c>AS</c>, which Oracle doesn't take before a table's name.
    /// </summary>
    public static void AppendFrom(StringBuilder sql, string text, string name, DialectProfileDescriptor profile)
    {
        sql.Append('(').Append(text).Append("\n) ");
        AdoQuoting.AppendIdentifier(sql, name, profile);
    }

    /// <summary>
    /// The text without a closing semicolon, once it is known to hold no parameter. ChalkQL and the
    /// driver put values where a marker is, so one in the text would take a value meant for another.
    /// </summary>
    public static string Checked(string name, string sql, DialectProfileDescriptor profile)
    {
        var text = sql.Trim();
        if (text.EndsWith(';'))
        {
            text = text[..^1].TrimEnd();
        }

        var ended = true;
        var open = 0;
        for (var i = 0; i < text.Length && ended;)
        {
            var past = SentSql.Skip(text, i, out ended);
            if (past > i)
            {
                i = past;
                continue;
            }

            open += text[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (open < 0)
            {
                throw Refuse(name, "it closes a bracket it doesn't open, and would end the ones ChalkQL sends it in.");
            }

            if (text[i] == '?')
            {
                throw Refuse(
                    name,
                    "it holds a '?' outside quotes and comments, which is read as a parameter, and a native "
                    + "query takes none. Write an operator spelled with '?' as its function: "
                    + "jsonb_exists(doc, 'key') for PostgreSQL's doc ? 'key'.");
            }

            if (Marker(profile).Match(text, i) is { Success: true } marker && marker.Index == i
                && (i == 0 || !IsPartOfName(text[i - 1])))
            {
                throw Refuse(
                    name,
                    $"it holds '{marker.Value}', which is how ChalkQL's own values are marked for this "
                    + "database, and a native query takes none. Write the value itself.");
            }

            i++;
        }

        return ended
            ? text
            : throw Refuse(
                name,
                "it leaves a quote or a comment open, as ChalkQL reads it. Write a quote inside quoted text "
                + "twice (''), not after a backslash, and begin a comment with -- or /*.");
    }

    private static bool IsPartOfName(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '@' or ':';

    /// <summary>What a parameter looks like to this database's driver, beside the names ChalkQL gives its own.</summary>
    private static Regex Marker(DialectProfileDescriptor profile) => profile.ParameterPlaceholder switch
    {
        ParameterPlaceholder.NamedAt => AdoDiscovery.IsPostgres(profile) ? AtOrOrdinal() : At(),
        ParameterPlaceholder.NamedDollar or ParameterPlaceholder.OrdinalDollar => Dollar(),
        ParameterPlaceholder.OrdinalColon => Colon(),
        _ => Nothing(),
    };

    [GeneratedRegex(@"\G@p\d+")]
    private static partial Regex At();

    [GeneratedRegex(@"\G(@p\d+|\$\d+)")]
    private static partial Regex AtOrOrdinal();

    [GeneratedRegex(@"\G\$p?\d+")]
    private static partial Regex Dollar();

    [GeneratedRegex(@"\G:\d+")]
    private static partial Regex Colon();

    [GeneratedRegex(@"(?!)")]
    private static partial Regex Nothing();

    /// <summary>One column as the database describes it: its type's name, and a size where it says one.</summary>
    private readonly record struct Described(string Name, string Type, int Precision, int Scale, string? Uncertain);

    /// <summary>
    /// The query's columns, by asking for the query as it will be sent and for none of its rows. That
    /// also shows that the database takes it in brackets and finds no parameter in it.
    /// </summary>
    /// <remarks>
    /// Not <see cref="CommandBehavior.SchemaOnly"/>: the DuckDB, SQLite and MySQL drivers run the
    /// query for it, and PostgreSQL then lets a stray <c>$1</c> by.
    /// </remarks>
    public static IReadOnlyList<ColumnDescriptor> Describe(
        DbConnection connection, string name, string text, DialectProfileDescriptor profile)
    {
        var from = new StringBuilder(" FROM ");
        AppendFrom(from, text, name, profile);

        IReadOnlyList<Described> described;
        HashSet<string> differing;
        try
        {
            described = Is(profile, "duckdb")
                ? FromDuckDb(connection, "DESCRIBE SELECT *" + from)
                : FromReader(connection, "SELECT *" + from + NoRows(profile), profile);
            differing = AdoDiscovery.IsPostgres(profile)
                ? PostgresCollationsApart(connection, described, from.ToString(), profile)
                : [];
        }
        catch (Exception failure) when (failure is DbException or InvalidOperationException or NotSupportedException)
        {
            throw new CatalogValidationException(
                ChalkErrorCodes.InvalidNativeQuery,
                $"native query '{name}'",
                $"the database refused it: {failure.Message.TrimEnd().TrimEnd('.')}. ChalkQL sends it in brackets inside a "
                + "SELECT, so it must be one query and nothing else: SHOW, CALL, EXEC and a change to data can't be.",
                failure);
        }

        List<string> wrong = [];
        List<ColumnDescriptor> columns = [];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < described.Count; i++)
        {
            var column = described[i];
            if (column.Name.Length == 0 || column.Name == "?column?")
            {
                wrong.Add($"column {i + 1} has no name: give it one with AS.");
            }
            else if (!names.Add(column.Name))
            {
                wrong.Add($"two columns are called '{column.Name}': rename one with AS.");
            }
            else if (column.Uncertain is { } reason)
            {
                wrong.Add($"column '{column.Name}' {reason}");
            }
            else if (TypeOf(column, profile) is not { } type)
            {
                wrong.Add($"column '{column.Name}' is {column.Type}, which ChalkQL has no type for: cast it in the query.");
            }
            else
            {
                columns.Add(new ColumnDescriptor
                {
                    Name = column.Name,
                    Type = type,
                    StringsDifferInSource = type.Kind == TypeKind.String && differing.Contains(column.Name),
                });
            }
        }

        if (wrong.Count > 0)
        {
            throw Refuse(
                name,
                string.Join(" ", wrong) + " Or give AddNativeQuery the columns yourself.");
        }

        return columns;
    }

    /// <summary>
    /// The end of a request for no rows. <c>LIMIT 0</c> where the dialect has it, measured not to run
    /// the query on PostgreSQL and SQLite; a condition nothing meets elsewhere.
    /// </summary>
    private static string NoRows(DialectProfileDescriptor profile) =>
        AdoDiscovery.IsPostgres(profile) || Is(profile, "sqlite") || Is(profile, "mysql") ? " LIMIT 0" : " WHERE 1 = 0";

    private static bool Is(DialectProfileDescriptor profile, string dialect) =>
        profile.Dialect.Equals(dialect, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// DuckDB's own description, which runs nothing and is exact. Its .NET driver gives a DECIMAL no
    /// scale when there are no rows, and its ODBC driver calls one an <c>INT64</c>.
    /// </summary>
    private static List<Described> FromDuckDb(DbConnection connection, string sql)
    {
        List<Described> columns = [];
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var type = reader.GetString(1);
            var (_, precision, scale) = AdoTypeMapping.Parse(type);
            columns.Add(new Described(reader.GetString(0), type, precision, scale, Uncertain: null));
        }

        return columns;
    }

    private static List<Described> FromReader(DbConnection connection, string sql, DialectProfileDescriptor profile)
    {
        List<Described> columns = [];
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var schema = reader.GetSchemaTable();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var row = schema is not null && i < schema.Rows.Count ? schema.Rows[i] : null;
            var type = reader.GetDataTypeName(i);
            var (name, precision, scale) = AdoTypeMapping.Parse(type);
            if (precision == 0)
            {
                (precision, scale) = (Number(row, "NumericPrecision"), Number(row, "NumericScale"));
            }

            columns.Add(new Described(
                reader.GetName(i), type, precision, scale, Uncertain(connection, row, name, precision, profile)));
        }

        return columns;
    }

    /// <summary>Why a driver's word for a column's type can't be taken, or null where it can.</summary>
    private static string? Uncertain(
        DbConnection connection, DataRow? row, string type, int precision, DialectProfileDescriptor profile)
    {
        // SQLite types a value, not an expression, so with no row there is no type to report, and the
        // driver reports BLOB.
        if (Is(profile, "sqlite") && row is not null && row.Table.Columns.Contains("IsExpression") && row["IsExpression"] is true)
        {
            return "is computed, and SQLite gives a computed column no type.";
        }

        if (type is not ("DECIMAL" or "NUMERIC" or "DEC" or "MONEY"))
        {
            return null;
        }

        // PostgreSQL's ODBC driver calls a numeric of no stated size (28, 6), as if it had been declared.
        return connection.GetType().FullName == "System.Data.Odbc.OdbcConnection"
            ? "is a decimal, and an ODBC driver may make up its size."
            : precision switch
            {
                0 when Is(profile, "sqlite") => "is a decimal, and SQLite's driver leaves out its size.",
                0 => $"is {type.ToLowerInvariant()} with no size, and a guess could round it: cast it in the query, to DECIMAL(18, 2) say.",
                > 38 => $"is a decimal of {precision} digits, and ChalkQL holds 38: cast it in the query.",
                _ => null,
            };
    }

    private static int Number(DataRow? row, string column) =>
        row is not null && row.Table.Columns.Contains(column) && row[column] is not (null or DBNull)
            ? Convert.ToInt32(row[column], CultureInfo.InvariantCulture)
            : 0;

    /// <summary>Nullable always: what a driver says of a query's columns is not a promise.</summary>
    private static ChalkType? TypeOf(Described column, DialectProfileDescriptor profile)
    {
        var (name, _, _) = AdoTypeMapping.Parse(column.Type);
        return name is "DECIMAL" or "NUMERIC" or "DEC"
            ? ChalkType.Decimal(column.Precision, column.Scale, nullable: true)
            : AdoTypeMapping.FromSqlType(
                name, nullable: true, precision: 0, scale: 0,
                AdoDiscovery.TimePrecision(reported: null, profile), profile.FloatsAreDoubles);
    }

    /// <summary>
    /// The text columns PostgreSQL compares otherwise than ChalkQL: <c>character(n)</c>,
    /// <c>citext</c>, and one under a collation that calls different texts equal. Work on them stays
    /// in ChalkQL, as it does for a discovered table's.
    /// </summary>
    private static HashSet<string> PostgresCollationsApart(
        DbConnection connection, IReadOnlyList<Described> columns, string from, DialectProfileDescriptor profile)
    {
        HashSet<string> apart = new(StringComparer.OrdinalIgnoreCase);
        List<string> text = [];
        foreach (var column in columns)
        {
            var (type, _, _) = AdoTypeMapping.Parse(column.Type);
            if (type is "CHARACTER" or "CHAR" or "BPCHAR" or "CITEXT")
            {
                apart.Add(column.Name);
            }
            else if (type is "TEXT" or "CHARACTER VARYING" or "VARCHAR")
            {
                text.Add(column.Name);
            }
        }

        if (text.Count == 0 || columns.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != columns.Count)
        {
            return apart;
        }

        var loose = LooseCollations(connection);
        if (loose.Count == 0)
        {
            return apart;
        }

        // A join nothing meets gives one row of the query's columns, all NULL, without running it.
        var sql = new StringBuilder("SELECT ");
        for (var i = 0; i < text.Count; i++)
        {
            sql.Append(i == 0 ? string.Empty : ", ").Append("pg_catalog.pg_collation_for(chalk_query.");
            AdoQuoting.AppendIdentifier(sql, text[i], profile);
            sql.Append(')');
        }

        sql.Append(" FROM (SELECT 1) AS chalk_row LEFT JOIN (SELECT *").Append(from).Append(") AS chalk_query ON false");
        using var command = connection.CreateCommand();
        command.CommandText = sql.ToString();
        using var reader = command.ExecuteReader();
        if (reader.Read())
        {
            for (var i = 0; i < text.Count; i++)
            {
                if (reader.IsDBNull(i) || loose.Contains(reader.GetString(i)))
                {
                    apart.Add(text[i]);
                }
            }
        }

        return apart;
    }

    /// <summary>
    /// The collations that call different texts equal, spelled both ways PostgreSQL spells one. Few
    /// databases have any. A server before PostgreSQL 12 has none, and no column to ask.
    /// </summary>
    private static HashSet<string> LooseCollations(DbConnection connection)
    {
        HashSet<string> loose = new(StringComparer.Ordinal);
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT quote_ident(k.collname), quote_ident(n.nspname) || '.' || quote_ident(k.collname)"
                + " FROM pg_catalog.pg_collation k JOIN pg_catalog.pg_namespace n ON n.oid = k.collnamespace"
                + " WHERE NOT k.collisdeterministic";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                loose.Add(reader.GetString(0));
                loose.Add(reader.GetString(1));
            }
        }
        catch (DbException)
        {
            // Before PostgreSQL 12: every collation is deterministic.
        }

        return loose;
    }

    private static CatalogValidationException Refuse(string name, string detail) =>
        new(ChalkErrorCodes.InvalidNativeQuery, $"native query '{name}'", detail);
}
