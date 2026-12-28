using Apache.Arrow;
using Apache.Arrow.Flight.Sql;
using Apache.Arrow.Types;
using Arrow.Flight.Protocol.Sql;

namespace Chalk.FlightSql;

/// <summary>One type <c>GetXdbcTypeInfo</c> lists.</summary>
internal sealed record XdbcType(
    string Name,
    XdbcDataType DataType,
    int? ColumnSize,
    string? LiteralPrefix,
    string? LiteralSuffix,
    string[]? CreateParams,
    bool? Unsigned,
    int? MinimumScale,
    int? MaximumScale,
    int? DateTimeSubcode,
    int? Radix);

/// <summary>
/// The types <c>GetXdbcTypeInfo</c> lists (design 92 §4.3, §4.5): ChalkQL's scalar types, each under the
/// name ChalkQL's <c>CAST</c> accepts, because Power Query writes casts with the names it is given here.
/// </summary>
/// <remarks>
/// <para>
/// Only what a test proves is listed: every name is cast to, and every literal prefix written, by
/// <c>XdbcTypeTests</c> against the planner. A UUID, an interval, a list and a composite are not listed:
/// they cross the wire as text (<see cref="Wire"/>). <c>TIMESTAMP WITH TIME ZONE</c> is not listed either:
/// ODBC has one timestamp type, and a second row for it would leave which name Power Query casts to to the
/// order of the rows.
/// </para>
/// <para>
/// Every type is searchable only by comparison (<c>SQL_PRED_BASIC</c>), and none claims <c>LIKE</c>, until a
/// recording proves more.
/// </para>
/// </remarks>
internal static class XdbcTypes
{
    private const int Nullable = 1;           // SQL_NULLABLE
    private const int SearchableBasic = 2;    // SQL_PRED_BASIC
    private const int SqlDatetime = 9;        // SQL_DATETIME, a date-time type's non-concise data type

    public static readonly IReadOnlyList<XdbcType> All =
    [
        new("BOOLEAN", XdbcDataType.XdbcBit, 1, null, null, null, null, null, null, null, null),
        new("TINYINT", XdbcDataType.XdbcTinyint, 3, null, null, null, false, 0, 0, null, 10),
        new("SMALLINT", XdbcDataType.XdbcSmallint, 5, null, null, null, false, 0, 0, null, 10),
        new("INTEGER", XdbcDataType.XdbcInteger, 10, null, null, null, false, 0, 0, null, 10),
        new("BIGINT", XdbcDataType.XdbcBigint, 19, null, null, null, false, 0, 0, null, 10),
        new("REAL", XdbcDataType.XdbcReal, 24, null, null, null, false, null, null, null, 2),
        new("DOUBLE", XdbcDataType.XdbcDouble, 53, null, null, null, false, null, null, null, 2),
        new("DECIMAL", XdbcDataType.XdbcDecimal, 38, null, null, ["precision", "scale"], false, 0, 38, null, 10),
        new("VARCHAR", XdbcDataType.XdbcVarchar, null, "'", "'", null, null, null, null, null, null),
        new("VARBINARY", XdbcDataType.XdbcVarbinary, null, "X'", "'", null, null, null, null, null, null),
        new("DATE", XdbcDataType.XdbcDate, 10, "DATE '", "'", null, null, null, null, 1, null),
        new("TIME", XdbcDataType.XdbcTime, 15, "TIME '", "'", null, null, 0, 6, 2, null),
        new("TIMESTAMP", XdbcDataType.XdbcTimestamp, 26, "TIMESTAMP '", "'", null, null, 0, 6, 3, null),
    ];

    /// <summary>The rows for <paramref name="dataType"/>, or every row when it is null.</summary>
    public static RecordBatch Batch(int? dataType)
    {
        var rows = dataType is { } only ? [.. All.Where(t => (int)t.DataType == only)] : All;
        var typeName = new StringArray.Builder();
        var dataTypes = new Int32Array.Builder();
        var columnSize = new Int32Array.Builder();
        var prefix = new StringArray.Builder();
        var suffix = new StringArray.Builder();
        var createParams = new ListArray.Builder(StringType.Default);
        var createParamValues = (StringArray.Builder)createParams.ValueBuilder;
        var nullable = new Int32Array.Builder();
        var caseSensitive = new BooleanArray.Builder();
        var searchable = new Int32Array.Builder();
        var unsigned = new BooleanArray.Builder();
        var fixedPrecScale = new BooleanArray.Builder();
        var autoIncrement = new BooleanArray.Builder();
        var localTypeName = new StringArray.Builder();
        var minimumScale = new Int32Array.Builder();
        var maximumScale = new Int32Array.Builder();
        var sqlDataType = new Int32Array.Builder();
        var subcode = new Int32Array.Builder();
        var radix = new Int32Array.Builder();
        var intervalPrecision = new Int32Array.Builder();

        foreach (var t in rows)
        {
            typeName.Append(t.Name);
            dataTypes.Append((int)t.DataType);
            Append(columnSize, t.ColumnSize);
            Append(prefix, t.LiteralPrefix);
            Append(suffix, t.LiteralSuffix);
            if (t.CreateParams is { } parameters)
            {
                createParams.Append();
                foreach (var p in parameters)
                {
                    createParamValues.Append(p);
                }
            }
            else
            {
                createParams.AppendNull();
            }

            nullable.Append(Nullable);
            caseSensitive.Append(t.DataType == XdbcDataType.XdbcVarchar);
            searchable.Append(SearchableBasic);
            if (t.Unsigned is { } u)
            {
                unsigned.Append(u);
            }
            else
            {
                unsigned.AppendNull();
            }

            fixedPrecScale.Append(false);
            autoIncrement.Append(false);
            localTypeName.Append(t.Name);
            Append(minimumScale, t.MinimumScale);
            Append(maximumScale, t.MaximumScale);
            sqlDataType.Append(t.DateTimeSubcode is null ? (int)t.DataType : SqlDatetime);
            Append(subcode, t.DateTimeSubcode);
            Append(radix, t.Radix);
            intervalPrecision.AppendNull();
        }

        return new RecordBatch(
            FlightSqlServer.TypeInfoSchema,
            [
                typeName.Build(), dataTypes.Build(), columnSize.Build(), prefix.Build(), suffix.Build(),
                createParams.Build(), nullable.Build(), caseSensitive.Build(), searchable.Build(),
                unsigned.Build(), fixedPrecScale.Build(), autoIncrement.Build(), localTypeName.Build(),
                minimumScale.Build(), maximumScale.Build(), sqlDataType.Build(), subcode.Build(),
                radix.Build(), intervalPrecision.Build(),
            ],
            rows.Count);
    }

    private static void Append(Int32Array.Builder builder, int? value)
    {
        if (value is { } v)
        {
            builder.Append(v);
        }
        else
        {
            builder.AppendNull();
        }
    }

    private static void Append(StringArray.Builder builder, string? value)
    {
        if (value is null)
        {
            builder.AppendNull();
        }
        else
        {
            builder.Append(value);
        }
    }
}
