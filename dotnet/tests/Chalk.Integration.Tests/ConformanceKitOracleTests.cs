using Chalk.Catalog;
using Chalk.Sources.Ado;
using Chalk.Sources.Conformance;
using Microsoft.Data.Sqlite;

namespace Chalk.Integration.Tests;

/// <summary>
/// The kit against a source it can't fully run on. Its own probes are SQL of its own, so it spells the
/// two that differ for Oracle (a row limit, a string cast), and a run that couldn't read its dataset is
/// <c>INCOMPLETE</c> rather than <c>PASSED</c>: against Oracle with <c>NUMBER(19)</c> keys the kit
/// read nothing and reported "PASSED — 1 checks, 0 failed, 1 skipped".
/// </summary>
public sealed class ConformanceKitOracleTests
{
    /// <summary>A run with no dataset to read has not passed, says so, and VerifyAsync throws for it.</summary>
    [Fact]
    public async Task A_run_that_cannot_read_its_dataset_is_incomplete_and_has_not_passed()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = $"Data Source=kit-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(ct);
        var builder = new AdoSourceBuilder("kit", SqliteFactory.Instance, connectionString, "main")
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite));
        builder.AddTable(ConformanceDataset.DefaultTable, ConformanceDataset.Columns, configure: t => t.UniqueKey("id"));
        var source = builder.Build();

        var report = await SourceConformance.RunAsync(source, new ConformanceOptions(), ct);

        Assert.True(report.Incomplete);
        Assert.False(report.Passed);
        Assert.Contains("INCOMPLETE", report.ToString(), StringComparison.Ordinal);
        await Assert.ThrowsAsync<ConformanceException>(() => SourceConformance.VerifyAsync(source, new ConformanceOptions(), ct));
    }

    /// <summary>
    /// Oracle refuses <c>LIMIT</c> (ORA-03047) and a <c>VARCHAR</c> with no length (ORA-00906), divides
    /// integers exactly, and stores <c>''</c> as NULL; the kit writes and judges what the planner does
    /// there, and what it always did everywhere else.
    /// </summary>
    [Fact]
    public void The_kit_spells_a_row_limit_and_a_string_cast_as_each_database_takes_them()
    {
        var oracle = new DialectProfileDescriptor { Dialect = "oracle" };

        Assert.Equal("FETCH FIRST 3 ROWS ONLY", KitSql.RowLimit(oracle, 3));
        Assert.Equal("VARCHAR2(4000)", KitSql.StringType(oracle));
        Assert.Equal("TRUNC(\"n\" / 3)", KitSql.IntegerQuotient(oracle, "\"n\"", "3", "/"));
        Assert.True(KitSql.StoresEmptyStringAsNull(oracle));
        foreach (var other in new[] { DialectProfiles.Sqlite, DialectProfiles.DuckDb, DialectProfiles.PostgreSql })
        {
            Assert.Equal("LIMIT 3", KitSql.RowLimit(other, 3));
            Assert.Equal("VARCHAR", KitSql.StringType(other));
            Assert.Equal("\"n\" / 3", KitSql.IntegerQuotient(other, "\"n\"", "3", "/"));
            Assert.False(KitSql.StoresEmptyStringAsNull(other));
        }
    }
}
