using Apache.Arrow;
using Apache.Arrow.Types;
using Arrow.Flight.Protocol.Sql;
using ArrowSchema = Apache.Arrow.Schema;

namespace Chalk.FlightSql;

/// <summary>
/// What the endpoint says about ChalkQL's SQL in <c>GetSqlInfo</c> (design 92 §4.5): facts, and claims
/// only where a test proves them.
/// </summary>
/// <remarks>
/// <para>
/// Each claim licenses Power Query to send a family of SQL, and until the Windows job has recorded what
/// Power Query sends, no test proves any of them. So every capability is answered "no", explicitly: Apache's
/// ODBC driver fills an id a server leaves out with a generous default of its own (every aggregate, every
/// string and date function, correlated subqueries, outer joins), so silence would claim them. Claims grow
/// with the recorded corpus, one id at a time, each beside the replay that proves it.
/// </para>
/// <para>
/// The value of each id is the type the driver reads it as, which for the case-sensitivity and null-ordering
/// ordinals and the default isolation level is <c>int64</c>, as Arrow's own reference server sends them,
/// although the protocol's comments say <c>int32</c>. The driver reads the union without checking which
/// member it holds, so a wrong type is a wrong value or worse.
/// </para>
/// <para>
/// A few ODBC answers have no Flight SQL id, and the driver answers them itself whatever a server says:
/// aggregates, SQL-92 predicates and value expressions, and the intervals of <c>TIMESTAMPADD</c>. Those
/// cannot be withdrawn here; the corpus shows what Power Query then sends.
/// </para>
/// </remarks>
internal static class SqlInfoClaims
{
    private const sbyte StringValue = 0;
    private const sbyte BoolValue = 1;
    private const sbyte BigintValue = 2;
    private const sbyte Int32Bitmask = 3;
    private const sbyte StringList = 4;
    private const sbyte Int32ToInt32ListMap = 5;

    private static readonly UnionType ValueType = new(
        [
            new Field("string_value", StringType.Default, true),
            new Field("bool_value", BooleanType.Default, true),
            new Field("bigint_value", Int64Type.Default, true),
            new Field("int32_bitmask", Int32Type.Default, true),
            new Field("string_list", new ListType(new Field("item", StringType.Default, true)), true),
            new Field("int32_to_int32_list_map", MapOfInt32Lists(), true),
        ],
        [StringValue, BoolValue, BigintValue, Int32Bitmask, StringList, Int32ToInt32ListMap],
        UnionMode.Dense);

    /// <summary>The schema of <c>GetSqlInfo</c>'s result, as the protocol defines it.</summary>
    public static readonly ArrowSchema Schema = new(
        [
            new Field("info_name", UInt32Type.Default, false),
            new Field("value", ValueType, false),
        ],
        metadata: null);

    /// <summary>The answer for every id the endpoint knows, or for the ids asked for.</summary>
    public static RecordBatch Batch(IReadOnlyCollection<uint> asked, string serverVersion, string arrowVersion, IReadOnlyList<string> keywords)
    {
        var all = Claims(serverVersion, arrowVersion, keywords);
        var rows = asked.Count == 0 ? all : [.. all.Where(c => asked.Contains(c.Id))];

        var names = new UInt32Array.Builder();
        var typeIds = new ArrowBuffer.Builder<sbyte>();
        var offsets = new ArrowBuffer.Builder<int>();
        var strings = new StringArray.Builder();
        var bools = new BooleanArray.Builder();
        var bigints = new Int64Array.Builder();
        var bitmasks = new Int32Array.Builder();
        var lists = new ListArray.Builder(StringType.Default);
        var listValues = (StringArray.Builder)lists.ValueBuilder;
        var maps = 0;

        foreach (var (id, value) in rows)
        {
            names.Append(id);
            switch (value)
            {
                case string text:
                    typeIds.Append(StringValue);
                    offsets.Append(strings.Length);
                    strings.Append(text);
                    break;
                case bool flag:
                    typeIds.Append(BoolValue);
                    offsets.Append(bools.Length);
                    bools.Append(flag);
                    break;
                case long number:
                    typeIds.Append(BigintValue);
                    offsets.Append(bigints.Length);
                    bigints.Append(number);
                    break;
                case int bitmask:
                    typeIds.Append(Int32Bitmask);
                    offsets.Append(bitmasks.Length);
                    bitmasks.Append(bitmask);
                    break;
                case string[] list:
                    typeIds.Append(StringList);
                    offsets.Append(lists.Length);
                    lists.Append();
                    foreach (var item in list)
                    {
                        listValues.Append(item);
                    }

                    break;
                case EmptyMap:
                    typeIds.Append(Int32ToInt32ListMap);
                    offsets.Append(maps++);
                    break;
                default:
                    throw new InvalidOperationException($"SqlInfo {id} has a value of no union member: {value?.GetType().Name}.");
            }
        }

        var union = new DenseUnionArray(
            ValueType,
            rows.Count,
            [strings.Build(), bools.Build(), bigints.Build(), bitmasks.Build(), lists.Build(), EmptyMaps(maps)],
            typeIds.Build(),
            offsets.Build());
        return new RecordBatch(Schema, [names.Build(), union], rows.Count);
    }

    /// <summary>Every id the endpoint answers, in id order, with its value's type the union member it is sent as.</summary>
    private static List<(uint Id, object Value)> Claims(string serverVersion, string arrowVersion, IReadOnlyList<string> keywords) =>
    [
        // Facts about the server.
        (Id(SqlInfo.FlightSqlServerName), "ChalkQL"),
        (Id(SqlInfo.FlightSqlServerVersion), serverVersion),
        (Id(SqlInfo.FlightSqlServerArrowVersion), arrowVersion),
        (Id(SqlInfo.FlightSqlServerReadOnly), true),
        (Id(SqlInfo.FlightSqlServerSql), true),
        (Id(SqlInfo.FlightSqlServerSubstrait), false),
        (Id(SqlInfo.FlightSqlServerTransaction), (int)SqlSupportedTransaction.None),
        (Id(SqlInfo.FlightSqlServerCancel), false),
        (Id(SqlInfo.FlightSqlServerBulkIngestion), false),
        (Id(SqlInfo.FlightSqlServerIngestTransactionsSupported), false),
        (Id(SqlInfo.FlightSqlServerStatementTimeout), 0),
        (Id(SqlInfo.FlightSqlServerTransactionTimeout), 0),

        // Facts about names: no statements that change data, no catalogs, two-part names quoted with ".
        (Id(SqlInfo.SqlDdlCatalog), false),
        (Id(SqlInfo.SqlDdlSchema), false),
        (Id(SqlInfo.SqlDdlTable), false),
        (Id(SqlInfo.SqlIdentifierCase), (long)SqlSupportedCaseSensitivity.SqlCaseSensitivityCaseInsensitive),
        (Id(SqlInfo.SqlIdentifierQuoteChar), "\""),
        // Quoted names are case-sensitive. The protocol has no ordinal for that; the driver reads
        // "unknown" as SQL_IC_SENSITIVE, which is what ChalkQL does.
        (Id(SqlInfo.SqlQuotedIdentifierCase), (long)SqlSupportedCaseSensitivity.SqlCaseSensitivityUnknown),
        // A listed table is one a statement can be prepared for (design 92 §4.2), which the listing's
        // property test holds it to.
        (Id(SqlInfo.SqlAllTablesAreSelectable), true),
        (Id(SqlInfo.SqlKeywords), keywords.ToArray()),
        (Id(SqlInfo.SqlSearchStringEscape), SqlPattern.Escape),
        (Id(SqlInfo.SqlExtraNameCharacters), string.Empty),
        (Id(SqlInfo.SqlSchemaTerm), "schema"),
        (Id(SqlInfo.SqlProcedureTerm), string.Empty),
        (Id(SqlInfo.SqlCatalogTerm), string.Empty),
        (Id(SqlInfo.SqlCatalogAtStart), false),
        (Id(SqlInfo.SqlSchemasSupportedActions), 0),
        (Id(SqlInfo.SqlCatalogsSupportedActions), 0),
        (Id(SqlInfo.SqlSupportedPositionedCommands), 0),
        (Id(SqlInfo.SqlSelectForUpdateSupported), false),
        (Id(SqlInfo.SqlStoredProceduresSupported), false),
        (Id(SqlInfo.SqlTransactionsSupported), false),
        (Id(SqlInfo.SqlDefaultTransactionIsolation), (long)SqlTransactionIsolationLevel.SqlTransactionNone),
        (Id(SqlInfo.SqlSupportedTransactionsIsolationLevels), 0),
        (Id(SqlInfo.SqlDataDefinitionCausesTransactionCommit), false),
        (Id(SqlInfo.SqlDataDefinitionsInTransactionsIgnored), false),
        (Id(SqlInfo.SqlSupportedResultSetTypes), 1 << (int)SqlSupportedResultSetType.SqlResultSetTypeForwardOnly),
        (Id(SqlInfo.SqlBatchUpdatesSupported), false),
        (Id(SqlInfo.SqlSavepointsSupported), false),
        (Id(SqlInfo.SqlNamedParametersSupported), false),
        (Id(SqlInfo.SqlLocatorsUpdateCopy), false),
        (Id(SqlInfo.SqlStoredFunctionsUsingCallSyntaxSupported), false),

        // Capabilities: none claimed until the recorded corpus proves one (design 92 §4.5, §9 p).
        (Id(SqlInfo.SqlNumericFunctions), System.Array.Empty<string>()),
        (Id(SqlInfo.SqlStringFunctions), System.Array.Empty<string>()),
        (Id(SqlInfo.SqlSystemFunctions), System.Array.Empty<string>()),
        (Id(SqlInfo.SqlDatetimeFunctions), System.Array.Empty<string>()),
        (Id(SqlInfo.SqlSupportsColumnAliasing), false),
        (Id(SqlInfo.SqlSupportsConvert), EmptyMap.Instance),
        (Id(SqlInfo.SqlSupportsTableCorrelationNames), false),
        (Id(SqlInfo.SqlSupportsDifferentTableCorrelationNames), false),
        (Id(SqlInfo.SqlSupportsExpressionsInOrderBy), false),
        (Id(SqlInfo.SqlSupportsOrderByUnrelated), false),
        (Id(SqlInfo.SqlSupportedGroupBy), 0),
        (Id(SqlInfo.SqlSupportsLikeEscapeClause), false),
        (Id(SqlInfo.SqlSupportsIntegrityEnhancementFacility), false),
        (Id(SqlInfo.SqlAnsi92SupportedLevel), 1 << (int)SupportedAnsi92SqlGrammarLevel.Ansi92EntrySql),
        (Id(SqlInfo.SqlOuterJoinsSupportLevel), 1 << (int)SqlOuterJoinsSupportLevel.SqlJoinsUnsupported),
        (Id(SqlInfo.SqlSupportedSubqueries), 0),
        (Id(SqlInfo.SqlCorrelatedSubqueriesSupported), false),
        (Id(SqlInfo.SqlSupportedUnions), 0),
    ];

    private static uint Id(SqlInfo info) => (uint)info;

    private static MapType MapOfInt32Lists() =>
        new(new Field("key", Int32Type.Default, false), new Field("value", new ListType(new Field("item", Int32Type.Default, true)), true));

    /// <summary><paramref name="count"/> empty maps: <c>SQL_SUPPORTS_CONVERT</c> claims no conversion.</summary>
    private static MapArray EmptyMaps(int count)
    {
        var type = MapOfInt32Lists();
        var offsets = new ArrowBuffer.Builder<int>();
        for (var i = 0; i <= count; i++)
        {
            offsets.Append(0);
        }

        var entries = new StructArray(
            new StructType([type.KeyField, type.ValueField]),
            0,
            [new Int32Array.Builder().Build(), new ListArray.Builder(Int32Type.Default).Build()],
            ArrowBuffer.Empty);
        return new MapArray(type, count, offsets.Build(), entries, ArrowBuffer.Empty);
    }

    /// <summary>The value of an id that is sent as an empty map.</summary>
    private sealed class EmptyMap
    {
        public static readonly EmptyMap Instance = new();
    }
}
