using Apache.Arrow;
using Apache.Arrow.Flight.Sql;
using Apache.Arrow.Types;
using Arrow.Flight.Protocol.Sql;
using Google.Protobuf;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// The metadata calls for an engine without a policy (design 92 §4.1, §4.3, §4.5): no catalogs, schemas
/// and tables as the ADO.NET provider lists them, keys from the catalog's unique keys, and the type and
/// capability answers the ODBC driver turns into <c>SQLGetTypeInfo</c> and <c>SQLGetInfo</c>.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class MetadataTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task There_are_no_catalogs()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (schema, batches) = await ReadAsync(host.Flight(), await host.Sql().GetCatalogsAsync(cancellationToken: Ct));

        Assert.Equal(FlightSqlServer.CatalogSchema.FieldsList.Select(f => f.Name), schema.FieldsList.Select(f => f.Name));
        Assert.Equal(0, Rows(batches));
    }

    [Fact]
    public async Task Schemas_are_listed_and_filtered_by_pattern()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var sql = host.Sql();

        Assert.Equal(["main"], await SchemasAsync(host, await sql.GetDbSchemasAsync(cancellationToken: Ct)));
        Assert.Equal(["main"], await SchemasAsync(host, await sql.GetDbSchemasAsync(dbSchemaFilterPattern: "m_i%", cancellationToken: Ct)));
        Assert.Empty(await SchemasAsync(host, await sql.GetDbSchemasAsync(dbSchemaFilterPattern: "x%", cancellationToken: Ct)));
        Assert.Empty(await SchemasAsync(host, await sql.GetDbSchemasAsync(catalog: "some_catalog", cancellationToken: Ct)));
        Assert.Equal(["main"], await SchemasAsync(host, await sql.GetDbSchemasAsync(catalog: "", cancellationToken: Ct)));
    }

    [Fact]
    public async Task Tables_are_listed_with_their_wire_schemas()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var tables = await TablesAsync(host, new CommandGetTables { IncludeSchema = true });

        var (schema, table, type, columns) = Assert.Single(tables);
        Assert.Equal(("main", "trades", "TABLE"), (schema, table, type));
        Assert.Equal(
            ["Id", "Symbol", "Qty", "Price", "Score", "Live", "Day", "At", "Stamped", "Ref", "Note", "Span", "Tags", "Desk"],
            columns!.FieldsList.Select(f => f.Name));
        // The table's columns as a statement would send them, every one with its type name, without which
        // the driver's SQLColumns reads a field's metadata that is not there.
        Assert.All(columns.FieldsList, f => Assert.True(f.HasMetadata && f.Metadata.ContainsKey("ARROW:FLIGHT:SQL:TYPE_NAME"), f.Name));
        Assert.IsType<StringType>(columns.GetFieldByName("Ref").DataType);
        Assert.IsType<StringType>(columns.GetFieldByName("Tags").DataType);
        Assert.IsType<Decimal128Type>(columns.GetFieldByName("Price").DataType);
        Assert.False(columns.GetFieldByName("Id").IsNullable);
        Assert.True(columns.GetFieldByName("Note").IsNullable);
    }

    [Theory]
    [InlineData("trades", 1)]
    [InlineData("TRADES", 1)]
    [InlineData("tr%", 1)]
    [InlineData("t_ades", 1)]
    [InlineData("tr\\%", 0)]
    [InlineData("fills", 0)]
    public async Task Tables_are_filtered_by_pattern(string pattern, int expected)
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var tables = await TablesAsync(host, new CommandGetTables { TableNameFilterPattern = pattern });

        Assert.Equal(expected, tables.Count);
    }

    [Fact]
    public async Task Tables_of_another_type_or_catalog_are_none()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        Assert.Empty(await TablesAsync(host, new CommandGetTables { TableTypes = { "VIEW" } }));
        Assert.Empty(await TablesAsync(host, new CommandGetTables { Catalog = "some_catalog" }));
        Assert.Single(await TablesAsync(host, new CommandGetTables { TableTypes = { "table" }, Catalog = "" }));
    }

    [Fact]
    public async Task The_table_types_are_one()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (_, batches) = await ReadAsync(host.Flight(), await host.Sql().GetTableTypesAsync(cancellationToken: Ct));

        Assert.Equal(["TABLE"], Column(batches, "table_type"));
    }

    [Fact]
    public async Task The_primary_key_is_the_first_unique_key()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (_, keys) = await ReadAsync(host.Flight(), await host.Sql().GetPrimaryKeysAsync(new TableRef("main", "trades"), cancellationToken: Ct));
        var (_, none) = await ReadAsync(host.Flight(), await host.Sql().GetPrimaryKeysAsync(new TableRef("main", "fills"), cancellationToken: Ct));

        Assert.Equal(["Id"], Column(keys, "column_name"));
        Assert.Equal([1], Column(keys, "key_sequence"));
        Assert.Equal(["trades_unique_key_1"], Column(keys, "key_name"));
        Assert.Equal(0, Rows(none));
    }

    [Fact]
    public async Task Foreign_keys_are_empty_results_of_the_right_shape()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var sql = host.Sql();
        var table = new TableRef("main", "trades");

        foreach (var info in new[]
        {
            await sql.GetImportedKeysAsync(table, cancellationToken: Ct),
            await sql.GetExportedKeysAsync(table, cancellationToken: Ct),
            await sql.GetCrossReferenceAsync(table, table, cancellationToken: Ct),
        })
        {
            var (schema, batches) = await ReadAsync(host.Flight(), info);
            Assert.Equal(FlightSqlServer.KeyImportExportSchema.FieldsList.Select(f => f.Name), schema.FieldsList.Select(f => f.Name));
            Assert.Equal(0, Rows(batches));
        }
    }

    /// <summary>
    /// Each id's value is the union member the ODBC driver reads it as (<c>get_info_cache.cc</c>, Arrow
    /// 27.0.0), since the driver reads it without checking which member it holds.
    /// </summary>
    [Fact]
    public async Task Every_SqlInfo_value_is_the_member_the_driver_reads()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var answers = await SqlInfoAsync(host);

        foreach (var (id, member) in DriverReads)
        {
            if (answers.TryGetValue(id, out var answer))
            {
                Assert.True(member == answer.Member, $"SqlInfo {id}: sent as member {answer.Member}, the driver reads member {member}");
            }
        }

        Assert.Equal("ChalkQL", answers[(uint)SqlInfo.FlightSqlServerName].Value);
        Assert.Equal(true, answers[(uint)SqlInfo.FlightSqlServerReadOnly].Value);
        Assert.Equal(string.Empty, answers[(uint)SqlInfo.SqlCatalogTerm].Value);
        Assert.Equal("\"", answers[(uint)SqlInfo.SqlIdentifierQuoteChar].Value);
        Assert.Contains("SELECT", (string[])answers[(uint)SqlInfo.SqlKeywords].Value!);
    }

    /// <summary>
    /// No capability is claimed before the recorded corpus proves it, and each is answered "no" rather than
    /// left out, because the driver fills an id a server leaves out with a generous default of its own.
    /// </summary>
    [Fact]
    public async Task No_capability_is_claimed_and_none_is_left_to_the_drivers_default()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var answers = await SqlInfoAsync(host);

        foreach (var id in new[] { SqlInfo.SqlNumericFunctions, SqlInfo.SqlStringFunctions, SqlInfo.SqlSystemFunctions, SqlInfo.SqlDatetimeFunctions })
        {
            Assert.Empty((string[])answers[(uint)id].Value!);
        }

        foreach (var id in new[]
        {
            SqlInfo.SqlSupportsColumnAliasing, SqlInfo.SqlSupportsTableCorrelationNames, SqlInfo.SqlSupportsDifferentTableCorrelationNames,
            SqlInfo.SqlSupportsExpressionsInOrderBy, SqlInfo.SqlSupportsOrderByUnrelated, SqlInfo.SqlSupportsLikeEscapeClause,
            SqlInfo.SqlCorrelatedSubqueriesSupported, SqlInfo.SqlTransactionsSupported,
        })
        {
            Assert.Equal(false, answers[(uint)id].Value);
        }

        foreach (var id in new[] { SqlInfo.SqlSupportedGroupBy, SqlInfo.SqlSupportedSubqueries, SqlInfo.SqlSupportedUnions })
        {
            Assert.Equal(0, answers[(uint)id].Value);
        }

        Assert.Equal(1 << (int)SqlOuterJoinsSupportLevel.SqlJoinsUnsupported, answers[(uint)SqlInfo.SqlOuterJoinsSupportLevel].Value);
        Assert.Equal("map(0)", answers[(uint)SqlInfo.SqlSupportsConvert].Value);
    }

    [Fact]
    public async Task SqlInfo_answers_only_the_ids_asked_for()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var answers = await SqlInfoAsync(host, [SqlInfo.FlightSqlServerName, SqlInfo.SqlKeywords]);

        Assert.Equal([(uint)SqlInfo.FlightSqlServerName, (uint)SqlInfo.SqlKeywords], answers.Keys.Order());
    }

    [Fact]
    public async Task The_type_table_lists_each_scalar_type_once()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);

        var (schema, all) = await ReadAsync(host.Flight(), await host.Sql().GetXdbcTypeInfoAsync(cancellationToken: Ct));
        var (_, varchar) = await ReadAsync(host.Flight(), await host.Sql().GetXdbcTypeInfoAsync((int)XdbcDataType.XdbcVarchar, cancellationToken: Ct));

        Assert.Equal(FlightSqlServer.TypeInfoSchema.FieldsList.Select(f => f.Name), schema.FieldsList.Select(f => f.Name));
        Assert.Equal(
            ["BOOLEAN", "TINYINT", "SMALLINT", "INTEGER", "BIGINT", "REAL", "DOUBLE", "DECIMAL", "VARCHAR", "VARBINARY", "DATE", "TIME", "TIMESTAMP"],
            Column(all, "type_name"));
        Assert.Equal(["VARCHAR"], Column(varchar, "type_name"));
    }

    /// <summary>
    /// What the type table claims is proved here: Power Query casts with each name it is given, and writes
    /// literals with each prefix, so the planner must take both.
    /// </summary>
    [Fact]
    public async Task Every_listed_name_casts_and_every_literal_prefix_parses()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var host = await EndpointHost.StartAsync(engine);
        var sql = host.Sql();
        var literals = new Dictionary<string, string>
        {
            ["VARCHAR"] = "x",
            ["VARBINARY"] = "0A",
            ["DATE"] = "2026-12-22",
            ["TIME"] = "01:02:03",
            ["TIMESTAMP"] = "2026-12-22 01:02:03",
        };

        foreach (var type in XdbcTypes.All)
        {
            var target = type.CreateParams is null ? type.Name : $"{type.Name}(10, 2)";
            await sql.ExecuteAsync($"SELECT CAST(NULL AS {target}) AS v FROM trades", cancellationToken: Ct);
            if (type.LiteralPrefix is { } prefix)
            {
                await sql.ExecuteAsync($"SELECT {prefix}{literals[type.Name]}{type.LiteralSuffix} AS v FROM trades", cancellationToken: Ct);
            }
        }
    }

    // ------------------------------------------------------------------

    /// <summary>The union member the driver reads each id as: 0 string, 1 bool, 2 int64, 3 int32, 4 string list, 5 map.</summary>
    private static readonly (uint Id, int Member)[] DriverReads =
    [
        (0, 0), (1, 0), (3, 1), (501, 1), (502, 1), (503, 2), (504, 0), (505, 2), (506, 1), (507, 2),
        (508, 4), (509, 4), (510, 4), (511, 4), (512, 4), (513, 0), (514, 0), (515, 1), (516, 1), (517, 5),
        (518, 1), (519, 1), (520, 1), (521, 1), (522, 3), (523, 1), (524, 1), (525, 3), (526, 3), (527, 1),
        (528, 3), (529, 0), (530, 0), (531, 0), (532, 1), (533, 3), (534, 3), (536, 1), (537, 1), (538, 3),
        (540, 3), (541, 2), (542, 2), (543, 2), (544, 2), (545, 2), (546, 2), (547, 2), (548, 2), (549, 2),
        (550, 2), (551, 2), (552, 2), (553, 2), (554, 2), (555, 2), (556, 1), (557, 2), (558, 2), (559, 2),
        (560, 2), (561, 2), (562, 2), (563, 1), (564, 3), (565, 1), (566, 1), (572, 1),
    ];

    private static async Task<Dictionary<uint, (int Member, object? Value)>> SqlInfoAsync(EndpointHost host, IReadOnlyList<SqlInfo>? ids = null)
    {
        var (_, batches) = await ReadAsync(host.Flight(), await host.Sql().GetSqlInfoAsync(ids?.Select(i => (int)i).ToList() ?? [], cancellationToken: Ct));
        var answers = new Dictionary<uint, (int, object?)>();
        foreach (var batch in batches)
        {
            var names = (UInt32Array)batch.Column(0);
            var union = (DenseUnionArray)batch.Column(1);
            for (var i = 0; i < batch.Length; i++)
            {
                var member = union.TypeIds[i];
                var offset = union.ValueOffsets[i];
                object? value = union.Fields[member] switch
                {
                    StringArray s => s.GetString(offset),
                    BooleanArray b => b.GetValue(offset),
                    Int64Array l => l.GetValue(offset),
                    Int32Array n => n.GetValue(offset),
                    MapArray m => $"map({m.ValueOffsets[offset + 1] - m.ValueOffsets[offset]})",
                    ListArray l => Strings((StringArray)l.Values, l.ValueOffsets[offset], l.ValueOffsets[offset + 1]),
                    _ => null,
                };
                answers[names.GetValue(i)!.Value] = (member, value);
            }
        }

        return answers;
    }

    private static string[] Strings(StringArray values, int start, int end) =>
        [.. Enumerable.Range(start, end - start).Select(i => values.GetString(i))];

    private static async Task<List<string>> SchemasAsync(EndpointHost host, Apache.Arrow.Flight.FlightInfo info)
    {
        var (_, batches) = await ReadAsync(host.Flight(), info);
        return [.. Column(batches, "db_schema_name").Cast<string>()];
    }

    private static async Task<List<(string Schema, string Table, string Type, Schema? Columns)>> TablesAsync(EndpointHost host, CommandGetTables command)
    {
        var descriptor = Apache.Arrow.Flight.FlightDescriptor.CreateCommandDescriptor(Google.Protobuf.WellKnownTypes.Any.Pack(command).ToByteArray());
        var info = await host.Flight().GetInfo(descriptor).ResponseAsync;
        var (_, batches) = await ReadAsync(host.Flight(), info);
        var tables = new List<(string, string, string, Schema?)>();
        foreach (var batch in batches)
        {
            for (var i = 0; i < batch.Length; i++)
            {
                Assert.True(batch.Column(0).IsNull(i));
                tables.Add((
                    ((StringArray)batch.Column(1)).GetString(i),
                    ((StringArray)batch.Column(2)).GetString(i),
                    ((StringArray)batch.Column(3)).GetString(i),
                    command.IncludeSchema ? SchemaExtensions.DeserializeSchema(((BinaryArray)batch.Column(4)).GetBytes(i).ToArray()) : null));
            }
        }

        return tables;
    }
}
