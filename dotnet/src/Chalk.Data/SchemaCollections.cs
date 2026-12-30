using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;
using TypeKind = Chalk.Ir.TypeKind;
using Chalk.Client;

namespace Chalk.Data;

/// <summary>
/// <c>GetSchema</c>'s collections: what ChalkQL's SQL is, and the catalog's schemas, tables, columns and
/// unique keys.
/// </summary>
internal static class SchemaCollections
{
    private const string Tables = "Tables";
    private const string Columns = "Columns";
    private const string Indexes = "Indexes";

    private static readonly (string Name, int Restrictions, int IdentifierParts)[] Collections =
    [
        (DbMetaDataCollectionNames.MetaDataCollections, 0, 0),
        (DbMetaDataCollectionNames.DataSourceInformation, 0, 0),
        (DbMetaDataCollectionNames.DataTypes, 0, 0),
        (DbMetaDataCollectionNames.Restrictions, 0, 0),
        (DbMetaDataCollectionNames.ReservedWords, 0, 0),
        (Tables, 2, 2),
        (Columns, 3, 3),
        (Indexes, 2, 2),
    ];

    private static readonly (string Collection, string Restriction, int Number)[] RestrictionNames =
    [
        (Tables, "Schema", 1),
        (Tables, "Table", 2),
        (Columns, "Schema", 1),
        (Columns, "Table", 2),
        (Columns, "Column", 3),
        (Indexes, "Schema", 1),
        (Indexes, "Table", 2),
    ];

    private static readonly TypeKind[] Types =
    [
        TypeKind.Bool, TypeKind.I8, TypeKind.I16, TypeKind.I32, TypeKind.I64, TypeKind.Fp32, TypeKind.Fp64,
        TypeKind.Decimal, TypeKind.String, TypeKind.Binary, TypeKind.Date, TypeKind.Time, TypeKind.Timestamp,
        TypeKind.TimestampTz, TypeKind.Uuid, TypeKind.IntervalDay, TypeKind.IntervalYear,
    ];

    private static readonly Lazy<FrozenSet<string>> Reserved = new(LoadReservedWords);

    public static DataTable Get(ChalkDataSource source, string collection, string?[] restrictions)
    {
        var name = Collections.FirstOrDefault(c => string.Equals(c.Name, collection, StringComparison.OrdinalIgnoreCase)).Name
            ?? throw new ArgumentException(
                $"There is no metadata collection '{collection}'. GetSchema() lists the collections: "
                + string.Join(", ", Collections.Select(c => c.Name)) + ".",
                nameof(collection));
        var allowed = Collections.First(c => c.Name == name).Restrictions;
        if (restrictions.Length > allowed)
        {
            throw new ArgumentException(
                $"The {name} collection takes at most {allowed} restrictions, and {restrictions.Length} were given.",
                nameof(restrictions));
        }

        if (source.IsEntitled && name is Tables or Columns or Indexes)
        {
            throw new InvalidOperationException(
                $"The {name} collection is refused under an access policy: nothing yet says which tables "
                + "and columns a context may read across the whole catalog. A statement's shape says what "
                + "it may read: run it with CommandBehavior.SchemaOnly and read GetSchemaTable().");
        }

        return name switch
        {
            Tables => TablesOf(source.Engine.Catalog, restrictions),
            Columns => ColumnsOf(source.Engine.Catalog, restrictions),
            Indexes => IndexesOf(source.Engine.Catalog, restrictions),
            _ when name == DbMetaDataCollectionNames.MetaDataCollections => MetaDataCollections(),
            _ when name == DbMetaDataCollectionNames.DataSourceInformation => DataSourceInformation(source),
            _ when name == DbMetaDataCollectionNames.DataTypes => DataTypes(),
            _ when name == DbMetaDataCollectionNames.Restrictions => RestrictionTable(),
            _ => ReservedWords(),
        };
    }

    private static DataTable MetaDataCollections()
    {
        var table = Table(DbMetaDataCollectionNames.MetaDataCollections);
        table.Columns.Add(DbMetaDataColumnNames.CollectionName, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.NumberOfRestrictions, typeof(int));
        table.Columns.Add(DbMetaDataColumnNames.NumberOfIdentifierParts, typeof(int));
        foreach (var (name, restrictions, parts) in Collections)
        {
            table.Rows.Add(name, restrictions, parts);
        }

        return table;
    }

    private static DataTable DataSourceInformation(ChalkDataSource source)
    {
        var table = Table(DbMetaDataCollectionNames.DataSourceInformation);
        table.Columns.Add(DbMetaDataColumnNames.CompositeIdentifierSeparatorPattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.DataSourceProductName, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.DataSourceProductVersion, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.DataSourceProductVersionNormalized, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.GroupByBehavior, typeof(int));
        table.Columns.Add(DbMetaDataColumnNames.IdentifierPattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.IdentifierCase, typeof(int));
        table.Columns.Add(DbMetaDataColumnNames.OrderByColumnsInSelect, typeof(bool));
        table.Columns.Add(DbMetaDataColumnNames.ParameterMarkerFormat, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.ParameterMarkerPattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.ParameterNameMaxLength, typeof(int));
        table.Columns.Add(DbMetaDataColumnNames.ParameterNamePattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.QuotedIdentifierPattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.QuotedIdentifierCase, typeof(int));
        table.Columns.Add(DbMetaDataColumnNames.StatementSeparatorPattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.StringLiteralPattern, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.SupportedJoinOperators, typeof(int));

        using var connection = new ChalkConnection(source);
        var version = connection.ServerVersion;
        table.Rows.Add(
            @"\.",
            "ChalkQL",
            version,
            version,
            (int)GroupByBehavior.Unrelated,
            "^[A-Za-z_][A-Za-z0-9_]*$",
            (int)IdentifierCase.Insensitive,
            false,
            "@{0}",
            "@[A-Za-z_][A-Za-z0-9_]*",
            128,
            "^[A-Za-z_][A-Za-z0-9_]*$",
            "\"(([^\"]|\"\")*)\"",
            (int)IdentifierCase.Sensitive,
            string.Empty,
            "'(([^']|'')*)'",
            (int)(SupportedJoinOperators.Inner | SupportedJoinOperators.LeftOuter
                | SupportedJoinOperators.RightOuter | SupportedJoinOperators.FullOuter));
        return table;
    }

    private static DataTable DataTypes()
    {
        var table = Table(DbMetaDataCollectionNames.DataTypes);
        table.Columns.Add(DbMetaDataColumnNames.TypeName, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.ProviderDbType, typeof(int));
        table.Columns.Add(DbMetaDataColumnNames.DataType, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.CreateFormat, typeof(string));
        table.Columns.Add(DbMetaDataColumnNames.IsNullable, typeof(bool));
        table.Columns.Add(DbMetaDataColumnNames.IsSearchable, typeof(bool));
        table.Columns.Add(DbMetaDataColumnNames.IsSearchableWithLike, typeof(bool));
        table.Columns.Add(DbMetaDataColumnNames.IsUnsigned, typeof(bool));
        table.Columns.Add(DbMetaDataColumnNames.IsFixedPrecisionScale, typeof(bool));
        table.Columns.Add(DbMetaDataColumnNames.IsBestMatch, typeof(bool));
        foreach (var kind in Types)
        {
            var type = kind == TypeKind.Decimal ? ChalkType.Decimal() : new ChalkType(kind, Nullable: true);
            var name = kind == TypeKind.Decimal ? "DECIMAL" : SqlTypeNames.Of(type);
            table.Rows.Add(
                name,
                (int)kind,
                SchemaTableExtensions.ClrType(type).FullName,
                kind == TypeKind.Decimal ? "DECIMAL({0}, {1})" : name,
                true,
                true,
                kind == TypeKind.String,
                false,
                false,
                true);
        }

        return table;
    }

    private static DataTable RestrictionTable()
    {
        var table = Table(DbMetaDataCollectionNames.Restrictions);
        table.Columns.Add(DbMetaDataColumnNames.CollectionName, typeof(string));
        table.Columns.Add("RestrictionName", typeof(string));
        table.Columns.Add("RestrictionDefault", typeof(string));
        table.Columns.Add("RestrictionNumber", typeof(int));
        foreach (var (collection, restriction, number) in RestrictionNames)
        {
            table.Rows.Add(collection, restriction, null, number);
        }

        return table;
    }

    private static DataTable ReservedWords()
    {
        var table = Table(DbMetaDataCollectionNames.ReservedWords);
        table.Columns.Add(DbMetaDataColumnNames.ReservedWord, typeof(string));
        foreach (var word in Reserved.Value.Order(StringComparer.Ordinal))
        {
            table.Rows.Add(word);
        }

        return table;
    }

    private static DataTable TablesOf(CatalogContext catalog, string?[] restrictions)
    {
        var table = Table(Tables);
        table.Columns.Add("TABLE_CATALOG", typeof(string));
        table.Columns.Add("TABLE_SCHEMA", typeof(string));
        table.Columns.Add("TABLE_NAME", typeof(string));
        table.Columns.Add("TABLE_TYPE", typeof(string));
        table.Columns.Add("SOURCE_ID", typeof(string));
        foreach (var (schema, each) in TablesIn(catalog, restrictions))
        {
            table.Rows.Add(CatalogOf(schema), schema.Name, each.Name, "TABLE", schema.SourceId);
        }

        return table;
    }

    private static DataTable ColumnsOf(CatalogContext catalog, string?[] restrictions)
    {
        var table = Table(Columns);
        table.Columns.Add("TABLE_CATALOG", typeof(string));
        table.Columns.Add("TABLE_SCHEMA", typeof(string));
        table.Columns.Add("TABLE_NAME", typeof(string));
        table.Columns.Add("COLUMN_NAME", typeof(string));
        table.Columns.Add("ORDINAL_POSITION", typeof(int));
        table.Columns.Add("DATA_TYPE", typeof(string));
        table.Columns.Add("IS_NULLABLE", typeof(string));
        table.Columns.Add("NUMERIC_PRECISION", typeof(int));
        table.Columns.Add("NUMERIC_SCALE", typeof(int));
        table.Columns.Add("CLR_TYPE", typeof(string));
        var column = Restriction(restrictions, 2);
        foreach (var (schema, each) in TablesIn(catalog, restrictions))
        {
            for (var i = 0; i < each.Columns.Count; i++)
            {
                var c = each.Columns[i];
                if (column is not null && !string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isDecimal = c.Type.Kind == TypeKind.Decimal;
                table.Rows.Add(
                    CatalogOf(schema),
                    schema.Name,
                    each.Name,
                    c.Name,
                    i + 1,
                    SqlTypeNames.Of(c.Type),
                    c.Type.Nullable ? "YES" : "NO",
                    isDecimal ? c.Type.Precision : DBNull.Value,
                    isDecimal ? c.Type.Scale : DBNull.Value,
                    SchemaTableExtensions.ClrType(c.Type).FullName);
            }
        }

        return table;
    }

    private static DataTable IndexesOf(CatalogContext catalog, string?[] restrictions)
    {
        var table = Table(Indexes);
        table.Columns.Add("TABLE_CATALOG", typeof(string));
        table.Columns.Add("TABLE_SCHEMA", typeof(string));
        table.Columns.Add("TABLE_NAME", typeof(string));
        table.Columns.Add("INDEX_NAME", typeof(string));
        table.Columns.Add("COLUMN_NAME", typeof(string));
        table.Columns.Add("ORDINAL_POSITION", typeof(int));
        table.Columns.Add("IS_UNIQUE", typeof(bool));
        foreach (var (schema, each) in TablesIn(catalog, restrictions))
        {
            for (var k = 0; k < each.UniqueKeys.Count; k++)
            {
                var key = each.UniqueKeys[k];
                var name = string.Create(CultureInfo.InvariantCulture, $"{each.Name}_unique_key_{k + 1}");
                for (var i = 0; i < key.Columns.Count; i++)
                {
                    table.Rows.Add(CatalogOf(schema), schema.Name, each.Name, name, each.Columns[key.Columns[i]].Name, i + 1, true);
                }
            }
        }

        return table;
    }

    /// <summary>
    /// The tables a statement can read by name. A native query that takes arguments is not one: it is only
    /// ever called, and a tool that found it here would offer a table that cannot be opened.
    /// </summary>
    private static IEnumerable<(SchemaDescriptor Schema, TableDescriptor Table)> TablesIn(
        CatalogContext catalog, string?[] restrictions)
    {
        var schemaName = Restriction(restrictions, 0);
        var tableName = Restriction(restrictions, 1);
        foreach (var schema in catalog.Schemas)
        {
            if (schemaName is not null && !string.Equals(schema.Name, schemaName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var table in schema.Tables)
            {
                if (table.NativeQuery is not { Parameters.Count: > 0 }
                    && (tableName is null || string.Equals(table.Name, tableName, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return (schema, table);
                }
            }
        }
    }

    /// <summary>The catalog a statement may write before the schema, or null for an engine whose one catalog has no name.</summary>
    private static string? CatalogOf(SchemaDescriptor schema) => schema.Catalog.Length == 0 ? null : schema.Catalog;

    private static string? Restriction(string?[] restrictions, int index) =>
        index < restrictions.Length ? restrictions[index] : null;

    private static DataTable Table(string name) => new(name) { Locale = CultureInfo.InvariantCulture };

    private static FrozenSet<string> LoadReservedWords()
    {
        using var stream = typeof(SchemaCollections).Assembly.GetManifestResourceStream("Chalk.Data.ReservedWords.txt")
            ?? throw new InvalidOperationException("the reserved-word list is not embedded in Chalk.Data");
        using var reader = new StreamReader(stream);
        var words = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#')
            {
                words.Add(line.Trim());
            }
        }

        return words.ToFrozenSet(StringComparer.Ordinal);
    }
}
