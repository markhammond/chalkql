using System.Data;
using System.Data.Common;
using Chalk.Catalog;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// A vendor package's own discovery and its profile for the server: <see cref="AdoProviderTraits.Discover"/>
/// replaces the <c>GetSchema</c> discovery, refusing a table with a column ChalkQL has no exact type
/// for unless the host registered it by hand, and <see cref="AdoProviderTraits.ProfileForServer"/>
/// adjusts the profile once, at build, before discovery reads it.
/// </summary>
public sealed class ProviderDiscoveryTests
{
    /// <summary>The provider's tables are the source's, by its names and columns; GetSchema isn't asked.</summary>
    [Fact]
    public void A_provider_s_own_discovery_replaces_the_schema_collections()
    {
        var provider = new FakeProvider();
        var asked = new List<string>();
        var source = new AdoSourceBuilder("s", provider.Connect, "main")
            .Provider(new AdoProviderTraits
            {
                Discover = (connection, schema) =>
                {
                    Assert.Equal(ConnectionState.Open, connection.State);
                    asked.Add(schema);
                    return [Orders];
                },
            })
            .DiscoverTables("SALES")
            .Build();

        Assert.Equal(["SALES"], asked);
        Assert.Empty(provider.SchemaAsked);
        var table = Assert.Single(source.DescribeSchema().Tables);
        Assert.Equal("ORDERS", table.Name);
        Assert.Equal(["ID", "NOTE"], table.Columns.Select(c => c.Name));
    }

    /// <summary>A refused column refuses the table it is in, by name and with the provider's reason.</summary>
    [Fact]
    public void A_discovered_table_with_a_refused_column_is_refused_naming_it()
    {
        var provider = new FakeProvider();
        var builder = new AdoSourceBuilder("s", provider.Connect, "main")
            .Provider(new AdoProviderTraits { Discover = (_, _) => [Orders, Notes] })
            .DiscoverTables("SALES");

        var refusal = Assert.Throws<CatalogValidationException>(builder.Build);

        Assert.Equal(ChalkErrorCodes.UnsupportedType, refusal.Code);
        Assert.Contains("SALES.NOTES", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Column 'BODY' is declared CLOB", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>The host's own registration of that table is what discovery then skips, so it is not refused.</summary>
    [Fact]
    public void A_refused_table_the_host_registers_by_hand_is_not_refused()
    {
        var provider = new FakeProvider();
        var source = new AdoSourceBuilder("s", provider.Connect, "main")
            .Provider(new AdoProviderTraits { Discover = (_, _) => [Orders, Notes] })
            .AddTable("NOTES", [Column("ID", ChalkType.Int64(nullable: false))], "SALES.NOTES")
            .DiscoverTables("SALES")
            .Build();

        Assert.Equal(["NOTES", "ORDERS"], source.DescribeSchema().Tables.Select(t => t.Name).Order());
    }

    /// <summary>
    /// The profile for the server is asked once, on an open connection, with the host's profile, and is
    /// the one the source then has.
    /// </summary>
    [Fact]
    public void The_profile_for_the_server_is_worked_out_once_before_discovery()
    {
        var provider = new FakeProvider();
        var calls = 0;
        var adjusted = DialectProfiles.PostgreSql.With(hasBoolean: false);
        var source = new AdoSourceBuilder("s", provider.Connect, "main")
            .Dialect(DialectProfiles.PostgreSql)
            .Provider(new AdoProviderTraits
            {
                ProfileForServer = (connection, profile) =>
                {
                    calls++;
                    Assert.Equal(ConnectionState.Open, connection.State);
                    Assert.Same(DialectProfiles.PostgreSql, profile);
                    return adjusted;
                },
                Discover = (_, _) => [Orders],
            })
            .DiscoverTables("SALES")
            .Build();

        Assert.Equal(1, calls);
        Assert.Same(adjusted, source.Profile);
    }

    /// <summary>A server the package can't serve fails the build with the package's own refusal.</summary>
    [Fact]
    public void A_server_the_profile_refuses_fails_the_build()
    {
        var provider = new FakeProvider();
        var builder = new AdoSourceBuilder("s", provider.Connect, "main")
            .Provider(new AdoProviderTraits
            {
                ProfileForServer = (_, _) => throw new CatalogValidationException(
                    ChalkErrorCodes.InvalidCapabilities, "server", "version 11 is older than 18"),
            })
            .AddTable("t", [Column("ID", ChalkType.Int64(nullable: false))]);

        var refusal = Assert.Throws<CatalogValidationException>(builder.Build);

        Assert.Contains("version 11 is older than 18", refusal.Message, StringComparison.Ordinal);
    }

    private static readonly AdoDiscoveredTable Orders = new()
    {
        Name = "ORDERS",
        RemoteName = "SALES.ORDERS",
        Columns =
        [
            Column("ID", ChalkType.Int64(nullable: false)),
            Column("NOTE", ChalkType.String(nullable: true)),
        ],
    };

    private static readonly AdoDiscoveredTable Notes = new()
    {
        Name = "NOTES",
        RemoteName = "SALES.NOTES",
        Columns = [Column("ID", ChalkType.Int64(nullable: false))],
        Refused = ["Column 'BODY' is declared CLOB, which can't be compared."],
    };

    private static ColumnDescriptor Column(string name, ChalkType type) => new() { Name = name, Type = type };
}
