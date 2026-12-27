using System.Data;
using System.Data.Common;
using Chalk.Catalog;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// Discovery asks a provider's schema collections for one schema the way the provider lists its own
/// restrictions, and a provider that throws is a collection that isn't there, never a crash. ODP.NET's
/// <c>Tables</c> takes two restrictions, owner then table, and refuses four (ORA-50019); discovery
/// then failed with a <see cref="NullReferenceException"/> out of the provider.
/// </summary>
public sealed class DiscoveryRestrictionTests
{
    /// <summary>ODP.NET's shape: the owner first, and no more restrictions than it lists.</summary>
    [Fact]
    public void A_provider_that_lists_its_restrictions_is_asked_for_the_schema_where_it_says()
    {
        var provider = Provider(
            restrictions:
            [
                ("Tables", "OWNER", 1), ("Tables", "TABLE_NAME", 2),
                ("Columns", "OWNER", 1), ("Columns", "TABLE_NAME", 2), ("Columns", "COLUMN_NAME", 3),
            ],
            refuseBeyond: new Dictionary<string, int> { ["Tables"] = 2, ["Columns"] = 3 });

        Discover(provider, "chalk");

        Assert.Contains(provider.SchemaAsked, a => a.Collection == "Tables" && Same(a.Restrictions, ["chalk", null]));
        Assert.Contains(provider.SchemaAsked, a => a.Collection == "Columns" && Same(a.Restrictions, ["chalk", null, null]));
        Assert.DoesNotContain(provider.SchemaAsked, a => a.Restrictions is { Length: > 3 });
    }

    /// <summary>ADO.NET's own convention, catalog then schema, as SqlClient and Npgsql list it, is unchanged.</summary>
    [Fact]
    public void A_provider_that_lists_catalog_then_schema_is_asked_as_before()
    {
        var provider = Provider(
            restrictions:
            [
                ("Tables", "TABLE_CATALOG", 1), ("Tables", "TABLE_SCHEMA", 2), ("Tables", "TABLE_NAME", 3), ("Tables", "TABLE_TYPE", 4),
            ],
            refuseBeyond: new Dictionary<string, int>());

        Discover(provider, "dbo");

        Assert.Contains(provider.SchemaAsked, a => a.Collection == "Tables" && Same(a.Restrictions, [null, "dbo", null, null]));
    }

    /// <summary>A provider that doesn't list a collection is asked catalog then schema, as before.</summary>
    [Fact]
    public void A_collection_the_provider_does_not_list_is_asked_as_before()
    {
        var provider = Provider(restrictions: [], refuseBeyond: new Dictionary<string, int>());

        Discover(provider, "main");

        Assert.Contains(provider.SchemaAsked, a => a.Collection == "Tables" && Same(a.Restrictions, [null, "main", null, null]));
    }

    /// <summary>
    /// Whatever a provider throws from <c>GetSchema</c>, a <see cref="NullReferenceException"/> as ODP.NET
    /// did included, is a collection that isn't there: discovery goes on to its other routes.
    /// </summary>
    [Fact]
    public void A_provider_that_throws_from_its_collections_is_not_a_crash()
    {
        var provider = new FakeProvider
        {
            Schema = (_, _) => throw new NullReferenceException("Object reference not set to an instance of an object."),
            FailOnExecute = new FakeDbException("no information_schema here"),
        };

        Assert.Empty(Discover(provider, "chalk"));
    }

    /// <summary>
    /// ODBC's listing, as PostgreSQL's driver answered it on 2026-12-27: a type is a number, 4 for an
    /// integer, with its name in <c>TYPE_NAME</c>, its size in <c>COLUMN_SIZE</c> and its scale in
    /// <c>DECIMAL_DIGITS</c>, and the schema's restriction is <c>TABLE_SCHEM</c>. The size of a time is
    /// its width in characters, not its precision.
    /// </summary>
    [Fact]
    public void A_listing_that_gives_a_type_as_a_number_is_read_by_its_name()
    {
        var provider = new FakeProvider
        {
            Schema = (collection, _) =>
            {
                var table = new DataTable();
                void Shape(params string[] columns) => table.Columns.AddRange([.. columns.Select(c => new DataColumn(c, typeof(object)))]);
                switch (collection)
                {
                    case "Restrictions":
                        Shape("CollectionName", "RestrictionName", "RestrictionNumber");
                        foreach (var name in new[] { "Tables", "Columns" })
                        {
                            table.Rows.Add(name, "TABLE_CAT", 1);
                            table.Rows.Add(name, "TABLE_SCHEM", 2);
                            table.Rows.Add(name, "TABLE_NAME", 3);
                        }

                        break;
                    case "Tables":
                        Shape("TABLE_SCHEM", "TABLE_NAME", "TABLE_TYPE");
                        table.Rows.Add("public", "kinds", "TABLE");
                        break;
                    default:
                        Shape("TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME", "DATA_TYPE", "TYPE_NAME", "COLUMN_SIZE", "DECIMAL_DIGITS", "ORDINAL_POSITION", "IS_NULLABLE");
                        table.Rows.Add("public", "kinds", "id", 4, "int4", 10, 0, 1, "NO");
                        table.Rows.Add("public", "kinds", "n", 2, "numeric", 28, 10, 2, "YES");
                        table.Rows.Add("public", "kinds", "t", -9, "varchar", 20, DBNull.Value, 3, "YES");
                        table.Rows.Add("public", "kinds", "tm", 92, "time", 8, 6, 4, "YES");
                        table.Rows.Add("public", "kinds", "tz", 93, "timestamptz", 26, 6, 5, "YES");
                        break;
                }

                return table;
            },
            FailOnExecute = new FakeDbException("no information_schema here"),
        };

        var found = Assert.Single(Discover(provider, "public"));

        Assert.Equal(
            ["id I32", "n DECIMAL(28,10)?", "t STRING?", "tm TIME(6)?", "tz TIMESTAMP_TZ(6)?"],
            found.Descriptor.Columns.Select(c => $"{c.Name} {c.Type}"));
        Assert.Contains(provider.SchemaAsked, a => a.Collection == "Columns" && Same(a.Restrictions, [null, "public", null]));
    }

    private static FakeProvider Provider(
        IReadOnlyList<(string Collection, string Name, int Number)> restrictions,
        IReadOnlyDictionary<string, int> refuseBeyond) => new()
    {
        Schema = (collection, asked) =>
        {
            if (collection == DbMetaDataCollectionNames.Restrictions)
            {
                var table = new DataTable();
                table.Columns.Add("CollectionName", typeof(string));
                table.Columns.Add("RestrictionName", typeof(string));
                table.Columns.Add("RestrictionNumber", typeof(int));
                foreach (var (name, restriction, number) in restrictions)
                {
                    table.Rows.Add(name, restriction, number);
                }

                return table;
            }

            if (asked is not null && refuseBeyond.TryGetValue(collection, out var most) && asked.Length > most)
            {
                throw new InvalidOperationException($"ORA-50019: The Schema '{collection}' does not support more than '{most}' restrictions");
            }

            return new DataTable();
        },
        FailOnExecute = new FakeDbException("no information_schema here"),
    };

    private static IReadOnlyList<TableRegistration> Discover(FakeProvider provider, string schema)
    {
        using var connection = provider.Connect();
        connection.Open();
        return AdoDiscovery.Tables(connection, schema, DialectProfiles.Ansi);
    }

    private static bool Same(string?[]? actual, string?[] expected) =>
        actual is not null && actual.SequenceEqual(expected);
}
