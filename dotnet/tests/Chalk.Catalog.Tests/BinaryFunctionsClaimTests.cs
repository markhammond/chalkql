using Chalk.Ir;

namespace Chalk.Catalog.Tests;

/// <summary>
/// D416: a host may say that a database ChalkQL has not measured counts and joins the bytes of a binary
/// value as ChalkQL does. Unsaid by default, kept by every copy, sent to the planner, and refused of a
/// dialect that was measured, where it would change nothing.
/// </summary>
public sealed class BinaryFunctionsClaimTests
{
    private static CatalogContext Catalog(DialectProfileDescriptor profile) => new()
    {
        ContextId = "demo",
        Epoch = 1,
        Schemas =
        [
            new SchemaDescriptor
            {
                SourceId = "crm",
                Name = "public",
                Kind = SourceKind.Remote,
                Dialect = profile.Dialect,
                Capabilities = new SourceCapabilities { QueryLanguage = QueryLanguage.Sql },
                DialectProfile = profile,
                Tables =
                [
                    new TableDescriptor
                    {
                        Name = "files",
                        RowCount = 10,
                        Columns = [new ColumnDescriptor { Name = "digest", Type = ChalkType.Binary() }],
                    },
                ],
            },
        ],
    };

    [Fact]
    public void No_preset_claims_it()
    {
        foreach (var preset in new[] { DialectProfiles.Ansi, DialectProfiles.Sqlite, DialectProfiles.DuckDb, DialectProfiles.PostgreSql, DialectProfiles.Oracle })
        {
            Assert.False(preset.BinaryFunctionsCountBytes);
        }
    }

    [Fact]
    public void The_claim_is_kept_by_every_copy_and_crosses_the_wire()
    {
        var claimed = DialectProfiles.Ansi.WithBinaryFunctionsCountBytes(true);

        Assert.True(claimed.BinaryFunctionsCountBytes);
        Assert.Equal(DialectProfiles.Ansi.StringCollation, claimed.StringCollation);
        Assert.True(claimed.With(timeZone: "UTC").BinaryFunctionsCountBytes);
        Assert.True(claimed.WithEqualityMatchesCodePoints(true).BinaryFunctionsCountBytes);
        Assert.False(claimed.WithBinaryFunctionsCountBytes(false).BinaryFunctionsCountBytes);

        CatalogValidator.Validate(Catalog(claimed));
        Assert.True(CatalogProtoMapping.FromProto(Catalog(claimed).ToProto()).Schemas[0].DialectProfile.BinaryFunctionsCountBytes);
        Assert.False(CatalogProtoMapping.FromProto(Catalog(DialectProfiles.Ansi).ToProto()).Schemas[0].DialectProfile.BinaryFunctionsCountBytes);
    }

    [Fact]
    public void The_claim_of_a_measured_dialect_is_refused()
    {
        foreach (var preset in new[] { DialectProfiles.Sqlite, DialectProfiles.DuckDb, DialectProfiles.PostgreSql, DialectProfiles.Oracle })
        {
            var error = Assert.Throws<CatalogValidationException>(
                () => CatalogValidator.Validate(Catalog(preset.WithBinaryFunctionsCountBytes(true))));

            Assert.Equal(ChalkErrorCodes.InvalidCapabilities, error.Code);
            Assert.Contains("BinaryFunctionsCountBytes", error.Message, StringComparison.Ordinal);
            Assert.Contains(preset.Dialect, error.Message, StringComparison.Ordinal);
        }
    }
}
