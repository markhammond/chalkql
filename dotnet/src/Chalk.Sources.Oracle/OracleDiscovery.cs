using System.Data.Common;
using Chalk.Catalog;
using Chalk.Sources.Ado;

namespace Chalk.Sources.Oracle;

/// <summary>
/// Oracle's tables from <c>ALL_TAB_COLUMNS</c> (design 93 §5): exact precision and scale, a
/// <c>DATE</c> as <c>TIMESTAMP(0)</c> since it holds a time of day (decision f), and a column with no
/// type ChalkQL can hold exactly refused by name. ODP.NET's own <c>GetSchema</c> collections name their
/// columns <c>OWNER</c>, <c>DATATYPE</c> and <c>NULLABLE</c>, which the stock discovery doesn't read.
/// </summary>
internal static class OracleDiscovery
{
    // Tables and views the owner has, without the recycle bin, nested tables, a domain index's
    // secondary tables, or an index-organized table's overflow segment.
    private const string Sql =
        "SELECT c.table_name, c.column_name, c.data_type, c.data_type_owner, c.data_precision, c.data_scale, "
        + "c.char_length, c.nullable "
        + "FROM all_tab_columns c "
        + "WHERE c.owner = :owner AND (c.table_name IN (SELECT t.table_name FROM all_tables t WHERE t.owner = :owner "
        + "AND t.dropped = 'NO' AND t.nested = 'NO' AND t.secondary = 'N' AND (t.iot_type IS NULL OR t.iot_type = 'IOT')) "
        + "OR c.table_name IN (SELECT v.view_name FROM all_views v WHERE v.owner = :owner)) "
        + "ORDER BY c.table_name, c.column_id";

    /// <summary>
    /// The tables of <paramref name="schema"/>, an owner as Oracle spells it (<c>SALES</c> for one
    /// created unquoted), or of the session's own schema when it is empty.
    /// </summary>
    public static IReadOnlyList<AdoDiscoveredTable> Tables(DbConnection connection, string schema)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Sql;
        if (command is global::Oracle.ManagedDataAccess.Client.OracleCommand oracle)
        {
            oracle.BindByName = true;
        }

        var owner = command.CreateParameter();
        owner.ParameterName = "owner";
        owner.Value = schema.Length > 0 ? schema : CurrentSchema(connection);
        command.Parameters.Add(owner);

        var tables = new List<AdoDiscoveredTable>();
        string? table = null;
        var columns = new List<ColumnDescriptor>();
        var refused = new List<string>();

        void Flush()
        {
            if (table is not null)
            {
                tables.Add(new AdoDiscoveredTable
                {
                    Name = table,
                    RemoteName = schema.Length > 0 ? schema + "." + table : table,
                    Columns = [.. columns],
                    Refused = [.. refused],
                });
            }

            columns.Clear();
            refused.Clear();
        }

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(0);
                if (name != table)
                {
                    Flush();
                    table = name;
                }

                var column = Column(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4), System.Globalization.CultureInfo.InvariantCulture),
                    reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), System.Globalization.CultureInfo.InvariantCulture),
                    reader.IsDBNull(6) ? 0 : Convert.ToInt32(reader.GetValue(6), System.Globalization.CultureInfo.InvariantCulture),
                    reader.GetString(7) == "Y");
                if (column.Descriptor is { } descriptor)
                {
                    columns.Add(descriptor);
                }
                else
                {
                    refused.Add(column.Refusal!);
                }
            }
        }

        Flush();
        return tables;
    }

    /// <summary>
    /// One column as ChalkQL holds it, or the sentence that refuses it.
    /// </summary>
    /// <param name="name">The column's name.</param>
    /// <param name="dataType"><c>DATA_TYPE</c>: <c>NUMBER</c>, <c>TIMESTAMP(6)</c> and so on.</param>
    /// <param name="typeOwner"><c>DATA_TYPE_OWNER</c>, set for an object type, <c>XMLTYPE</c> included.</param>
    /// <param name="precision"><c>DATA_PRECISION</c>, null for a NUMBER declared without one.</param>
    /// <param name="scale"><c>DATA_SCALE</c>; for a <c>TIMESTAMP</c> its fractional digits.</param>
    /// <param name="length"><c>CHAR_LENGTH</c>, in characters.</param>
    /// <param name="nullable">Whether <c>NULLABLE</c> is <c>Y</c>.</param>
    internal static (ColumnDescriptor? Descriptor, string? Refusal) Column(
        string name, string dataType, string? typeOwner, int? precision, int? scale, int length, bool nullable)
    {
        string Refuse(string why) => $"Column '{name}' is declared {dataType}, {why}.";

        if (typeOwner is not null)
        {
            return (null, Refuse($"an object type of {typeOwner}'s, which ChalkQL has no type for"));
        }

        ColumnDescriptor Plain(ChalkType type) => new() { Name = name, Type = type };

        switch (dataType)
        {
            case "NUMBER":
                return Number(precision, scale, nullable) is { } number
                    ? (Plain(number), null)
                    : (null, Refuse(precision is null
                        ? "a decimal floating point with no precision, which ChalkQL has no exact type for"
                        : $"with precision {precision} and scale {scale}, beyond ChalkQL's 38 digits"));
            case "FLOAT":
                return (null, Refuse("a decimal floating point counted in bits, which ChalkQL has no exact type for"));
            case "BINARY_DOUBLE":
                return (Plain(ChalkType.Float64(nullable)), null);
            case "BINARY_FLOAT":
                return (Plain(ChalkType.Float32(nullable)), null);
            case "VARCHAR2":
                return (Plain(ChalkType.String(nullable)), null);
            case "CHAR":
            case "NCHAR":
                // Stored padded to its length, as PostgreSQL's char(n): compared within that length
                // Oracle and ChalkQL agree, and the rest stays in ChalkQL (design 88 §3.3).
                return (new ColumnDescriptor
                {
                    Name = name,
                    Type = ChalkType.String(nullable),
                    StringsDifferInSource = true,
                    PaddedLength = length,
                }, null);
            case "NVARCHAR2":
                // The national character set is UTF-16, whose binary order puts a character beyond
                // U+FFFF before U+E000 to U+FFFF; ChalkQL orders by code point. Its equality agrees, so
                // it is sent as stored, an index included, and the rest through TO_CHAR, which orders
                // by code point (measured). TO_CHAR fails a value over 4,000 bytes of UTF-8
                // (ORA-01401), which a column of more than 1,333 characters can hold: such a column's
                // strings are compared and sorted in ChalkQL.
                return (new ColumnDescriptor
                {
                    Name = name,
                    Type = ChalkType.String(nullable),
                    Utf16InSource = length <= MaxConvertedLength,
                    StringsDifferInSource = length > MaxConvertedLength,
                }, null);
            case "DATE":
                // Oracle's DATE holds a time of day to the second (decision f).
                return (Plain(ChalkType.Timestamp(0, nullable)), null);
            case "RAW":
                return (Plain(ChalkType.Binary(nullable)), null);
            case "BOOLEAN":
                return (Plain(ChalkType.Bool(nullable)), null);
        }

        if (dataType.StartsWith("TIMESTAMP(", StringComparison.Ordinal) && dataType.EndsWith(')'))
        {
            return (Plain(ChalkType.Timestamp(scale ?? 6, nullable)), null);
        }

        return (null, Refuse("which ChalkQL has no type for"));
    }

    /// <summary>
    /// The longest <c>NVARCHAR2</c>, in characters, whose every value <c>TO_CHAR</c> converts within a
    /// <c>VARCHAR2</c>'s 4,000 bytes: three bytes of UTF-8 for each UTF-16 unit at most.
    /// </summary>
    internal const int MaxConvertedLength = 4000 / 3;

    /// <summary>
    /// A NUMBER as ODP.NET reads it, exactly: a whole <c>NUMBER(p)</c> under 19 digits as the integer
    /// ODP.NET hands over (<c>Int16</c> to 4 digits, <c>Int32</c> to 9, <c>Int64</c> to 18), anything
    /// wider or with a fraction as a DECIMAL of its own precision and scale, and an integer declared
    /// <c>INTEGER</c> (no precision, scale 0) as <c>DECIMAL(38, 0)</c>. Null for a floating NUMBER.
    /// </summary>
    internal static ChalkType? Number(int? precision, int? scale, bool nullable)
    {
        var s = scale ?? 0;
        if (precision is not { } p)
        {
            return scale == 0 ? ChalkType.Decimal(38, 0, nullable) : null;
        }

        if (s < 0)
        {
            // NUMBER(p, -k) rounds to 10^k: whole numbers of up to p + k digits.
            var digits = p - s;
            return digits <= 38 ? ChalkType.Decimal(digits, 0, nullable) : null;
        }

        if (s == 0)
        {
            return p switch
            {
                <= 4 => ChalkType.Int16(nullable),
                <= 9 => ChalkType.Int32(nullable),
                <= 18 => ChalkType.Int64(nullable),
                _ => ChalkType.Decimal(p, 0, nullable),
            };
        }

        // NUMBER(2, 5) holds 0.00099 at most: five digits, all after the point.
        return ChalkType.Decimal(Math.Max(p, s), s, nullable);
    }

    private static string CurrentSchema(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') FROM dual";
        return (string)command.ExecuteScalar()!;
    }
}
