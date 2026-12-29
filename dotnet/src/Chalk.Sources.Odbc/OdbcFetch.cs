using System.Globalization;
using System.Text;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources.Ado;

namespace Chalk.Sources.Odbc;

/// <summary>
/// The default reader, given each parameter as ODBC can carry it: its type written into the SQL, and
/// its value as text where ODBC's own type would drop some of it.
/// </summary>
internal sealed class OdbcFetch : IRemoteFetch
{
    public static OdbcFetch Instance { get; } = new();

    private OdbcFetch()
    {
    }

    public string Name => "Odbc";

    public IAsyncEnumerable<RecordBatch> FetchAsync(RemoteFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (sql, values, types) = Typed(request.Sql, request.Parameters, request.ParameterTypes, request.Profile.Dialect);
        return DbDataReaderFetch.Instance.FetchAsync(
            new RemoteFetchRequest
            {
                SourceId = request.SourceId,
                Subject = request.Subject,
                Connection = request.Connection,
                Sql = sql,
                ParameterNames = request.ParameterNames,
                Parameters = values,
                ParameterTypes = types,
                OutputSchema = request.OutputSchema,
                ColumnTypes = request.ColumnTypes,
                Arena = request.Arena,
                Stats = request.Stats,
                BatchSize = request.BatchSize,

                // The provider sends 30 seconds of its own with every command that names no limit, and
                // PostgreSQL's driver sets the session's statement_timeout from it. None at all leaves the
                // limit the connection or the database already has.
                Timeout = request.Timeout ?? System.Threading.Timeout.InfiniteTimeSpan,
                Profile = request.Profile,
                Traits = request.Traits,
            },
            ct);
    }

    /// <summary>The statement with each <c>?</c> cast to its parameter's type, and the values to bind to them.</summary>
    internal static (string Sql, object?[] Values, ChalkType[] Types) Typed(
        string sql, IReadOnlyList<object?> values, IReadOnlyList<ChalkType> types, string dialect)
    {
        var bound = new object?[values.Count];
        var boundTypes = new ChalkType[types.Count];
        for (var i = 0; i < types.Count; i++)
        {
            (bound[i], boundTypes[i]) = Carried(values[i], types[i]);
        }

        var text = new StringBuilder(sql.Length + (types.Count * 24));
        var quote = '\0';
        var next = 0;
        foreach (var c in sql)
        {
            if (quote != '\0')
            {
                // A doubled quote closes and opens again, so it needs no case of its own.
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '\'' or '"' or '`')
            {
                quote = c;
            }
            else if (c == '?' && next < types.Count)
            {
                var name = TypeName(types[next], values[next], dialect);
                text.Append(name is null ? "?" : $"CAST(? AS {name})");
                next++;
                continue;
            }

            text.Append(c);
        }

        return (text.ToString(), bound, boundTypes);
    }

    /// <summary>
    /// A value as ODBC carries it whole. Text is exact for all of these, and the cast beside it says what
    /// it is; a decimal and a UUID are here because DuckDB's driver takes neither, nor a BOOLEAN.
    /// </summary>
    private static (object? Value, ChalkType Type) Carried(object? value, ChalkType type)
    {
        if (type.Kind == TypeKind.I8)
        {
            return (value is sbyte small ? (short)small : value, ChalkType.Int16(type.Nullable));
        }

        if (type.Kind is not (TypeKind.Bool or TypeKind.Decimal or TypeKind.Date or TypeKind.Time
            or TypeKind.Timestamp or TypeKind.TimestampTz or TypeKind.Uuid))
        {
            return (value, type);
        }

        string? text = value switch
        {
            null => null,
            bool truth => truth ? "true" : "false",
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime at when type.Kind == TypeKind.Date => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime at => Stamp(at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at, type),
            DateTimeOffset at => Stamp(at.UtcDateTime, type),
            TimeOnly at => at.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
            TimeSpan at => at.ToString(@"hh\:mm\:ss\.ffffff", CultureInfo.InvariantCulture),
            IFormattable other => other.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };
        return value is not null && text is null ? (value, type) : (text, ChalkType.String(type.Nullable));
    }

    private static string Stamp(DateTime at, ChalkType type) =>
        at.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)
        + (type.Kind == TypeKind.TimestampTz ? "+00:00" : string.Empty);

    /// <summary>
    /// The type to cast a parameter to, or null to leave it bare. PostgreSQL's and DuckDB's are measured;
    /// the rest are standard SQL's, where text and bytes have no name that needs no length.
    /// </summary>
    private static string? TypeName(ChalkType type, object? value, string dialect)
    {
        var postgres = dialect.StartsWith("postgres", StringComparison.OrdinalIgnoreCase);
        var duckdb = dialect.Equals("duckdb", StringComparison.OrdinalIgnoreCase);
        return type.Kind switch
        {
            TypeKind.Bool => "BOOLEAN",
            TypeKind.I8 or TypeKind.I16 => "SMALLINT",
            TypeKind.I32 => "INTEGER",
            TypeKind.I64 => "BIGINT",
            TypeKind.Fp32 => "REAL",
            TypeKind.Fp64 => duckdb ? "DOUBLE" : "DOUBLE PRECISION",
            TypeKind.Decimal => postgres ? "NUMERIC" : Decimal(type, value),
            TypeKind.String => postgres ? "TEXT" : duckdb ? "VARCHAR" : null,
            TypeKind.Binary => postgres ? "BYTEA" : duckdb ? "BLOB" : null,
            TypeKind.Date => "DATE",
            TypeKind.Time => "TIME",
            TypeKind.Timestamp => "TIMESTAMP",
            TypeKind.TimestampTz => "TIMESTAMP WITH TIME ZONE",
            TypeKind.Uuid => "UUID",
            _ => null,
        };
    }

    /// <summary>
    /// The value's own digits, not its declared type's: arithmetic then has the room it has when the
    /// database's own driver sends the value.
    /// </summary>
    private static string Decimal(ChalkType type, object? value)
    {
        if (value is not decimal number)
        {
            return string.Create(CultureInfo.InvariantCulture, $"DECIMAL({type.Precision},{type.Scale})");
        }

        var digits = decimal.Truncate(Math.Abs(number)).ToString(CultureInfo.InvariantCulture);
        var whole = digits == "0" ? 0 : digits.Length;
        return string.Create(CultureInfo.InvariantCulture, $"DECIMAL({Math.Max(1, whole + number.Scale)},{number.Scale})");
    }
}
