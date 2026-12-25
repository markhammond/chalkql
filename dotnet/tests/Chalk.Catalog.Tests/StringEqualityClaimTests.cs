using Chalk.Ir;

namespace Chalk.Catalog.Tests;

/// <summary>
/// Design 88: a profile may say its string equality is Chalk's whatever its order, and a column may
/// say its source treats its strings otherwise. What the presets claim, what the validator refuses,
/// and that both cross the wire.
/// </summary>
public sealed class StringEqualityClaimTests
{
    private static CatalogContext Catalog(DialectProfileDescriptor profile, ColumnDescriptor column) => new()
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
                Tables = [new TableDescriptor { Name = "people", RowCount = 10, Columns = [column] }],
            },
        ],
    };

    private static ColumnDescriptor Name(bool differs = false) =>
        new() { Name = "name", Type = ChalkType.String(), StringsDifferInSource = differs };

    [Fact]
    public void The_postgresql_preset_claims_byte_wise_equality_under_its_locale()
    {
        Assert.True(DialectProfiles.PostgreSql.EqualityMatchesCodePoints);
        Assert.Equal(StringCollation.Locale, DialectProfiles.PostgreSql.StringCollation);

        // Under a binary collation equality is Chalk's by definition; the flag adds nothing there.
        Assert.False(DialectProfiles.Sqlite.EqualityMatchesCodePoints);
        Assert.False(DialectProfiles.DuckDb.EqualityMatchesCodePoints);

        CatalogValidator.Validate(Catalog(DialectProfiles.PostgreSql, Name()));
    }

    [Fact]
    public void The_claim_beside_a_case_insensitive_collation_is_refused()
    {
        var profile = DialectProfiles.Sqlite
            .With(stringCollation: StringCollation.CaseInsensitive)
            .WithEqualityMatchesCodePoints(true);

        var error = Assert.Throws<CatalogValidationException>(
            () => CatalogValidator.Validate(Catalog(profile, Name())));
        Assert.Equal(ChalkErrorCodes.InvalidCapabilities, error.Code);
        Assert.Contains("EqualityMatchesCodePoints", error.Message, StringComparison.Ordinal);
        Assert.Contains("contradict", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_claim_has_a_method_of_its_own_and_every_copy_keeps_what_it_did_not_set()
    {
        var cleared = DialectProfiles.PostgreSql.WithEqualityMatchesCodePoints(false);
        Assert.False(cleared.EqualityMatchesCodePoints);
        Assert.True(cleared.LikeMatchesCodePoints);
        Assert.Equal(DialectProfiles.PostgreSql.StringCollation, cleared.StringCollation);
        Assert.Equal(DialectProfiles.PostgreSql.ParameterPlaceholder, cleared.ParameterPlaceholder);

        Assert.True(DialectProfiles.PostgreSql.With(likeMatchesCodePoints: false).EqualityMatchesCodePoints);
        Assert.True(DialectProfiles.PostgreSql.With(timeZone: "UTC").EqualityMatchesCodePoints);
        Assert.False(cleared.With(likeMatchesCodePoints: true).EqualityMatchesCodePoints);
    }

    [Fact]
    public void A_marker_on_a_column_that_is_not_a_string_is_refused()
    {
        var error = Assert.Throws<CatalogValidationException>(
            () => CatalogValidator.Validate(Catalog(
                DialectProfiles.PostgreSql,
                new ColumnDescriptor { Name = "id", Type = ChalkType.Int64(), StringsDifferInSource = true })));
        Assert.Equal(ChalkErrorCodes.UnsupportedType, error.Code);
        Assert.Contains("StringsDifferInSource", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_marker_on_a_string_column_is_accepted()
    {
        CatalogValidator.Validate(Catalog(DialectProfiles.PostgreSql, Name(differs: true)));
    }

    /// <summary>
    /// Design 93: UTF-16 storage describes a STRING column, and contradicts the marker that keeps every
    /// operation on the column in Chalk; either way it is refused at registration.
    /// </summary>
    [Fact]
    public void Utf16_storage_on_a_non_string_or_beside_the_marker_is_refused()
    {
        foreach (var column in new[]
        {
            new ColumnDescriptor { Name = "id", Type = ChalkType.Int64(), Utf16InSource = true },
            new ColumnDescriptor { Name = "name", Type = ChalkType.String(), Utf16InSource = true, StringsDifferInSource = true },
        })
        {
            var error = Assert.Throws<CatalogValidationException>(
                () => CatalogValidator.Validate(Catalog(DialectProfiles.Oracle, column)));
            Assert.Equal(ChalkErrorCodes.UnsupportedType, error.Code);
            Assert.Contains("Utf16InSource", error.Message, StringComparison.Ordinal);
        }

        var accepted = new ColumnDescriptor { Name = "name", Type = ChalkType.String(), Utf16InSource = true };
        var catalog = Catalog(DialectProfiles.Oracle, accepted);
        CatalogValidator.Validate(catalog);
        var round = CatalogProtoMapping.FromProto(CatalogProtoMapping.ToProto(catalog));
        Assert.True(round.Schemas.Single().Tables.Single().Columns.Single(c => c.Name == "name").Utf16InSource);
    }

    [Fact]
    public void A_padded_length_without_the_marker_or_below_zero_is_refused()
    {
        foreach (var column in new[]
        {
            new ColumnDescriptor { Name = "code", Type = ChalkType.String(), PaddedLength = 2 },
            new ColumnDescriptor { Name = "code", Type = ChalkType.String(), StringsDifferInSource = true, PaddedLength = -1 },
        })
        {
            var error = Assert.Throws<CatalogValidationException>(
                () => CatalogValidator.Validate(Catalog(DialectProfiles.PostgreSql, column)));
            Assert.Equal(ChalkErrorCodes.ValueOutOfRange, error.Code);
            Assert.Contains("PaddedLength", error.Message, StringComparison.Ordinal);
        }

        CatalogValidator.Validate(Catalog(
            DialectProfiles.PostgreSql,
            new ColumnDescriptor { Name = "code", Type = ChalkType.String(), StringsDifferInSource = true, PaddedLength = 2 }));
    }

    [Fact]
    public void The_claim_and_the_marker_cross_the_wire()
    {
        var catalog = Catalog(DialectProfiles.PostgreSql, Name(differs: true));

        var back = CatalogProtoMapping.FromProto(catalog.ToProto());

        Assert.True(back.Schemas[0].DialectProfile.EqualityMatchesCodePoints);
        Assert.True(back.Schemas[0].Tables[0].Columns[0].StringsDifferInSource);
        var padded = CatalogProtoMapping.FromProto(Catalog(
            DialectProfiles.PostgreSql,
            new ColumnDescriptor { Name = "code", Type = ChalkType.String(), StringsDifferInSource = true, PaddedLength = 2 })
            .ToProto());
        Assert.Equal(2, padded.Schemas[0].Tables[0].Columns[0].PaddedLength);
        Assert.False(CatalogProtoMapping.FromProto(Catalog(DialectProfiles.Sqlite, Name()).ToProto())
            .Schemas[0].Tables[0].Columns[0].StringsDifferInSource);
    }
}
