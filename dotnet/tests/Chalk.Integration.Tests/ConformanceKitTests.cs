using System.Data.Common;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Conformance;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// The conformance kit against the in-box source, on all three dialects, and against a descriptor
/// that lies (D88, rev 3's M4 exit criterion).
/// </summary>
/// <remarks>
/// The reports are checked in under <c>corpus/conformance/</c>, one per dialect. They are the
/// evidence for the exit criterion, and they are a diff a reviewer can read: a probe that starts
/// observing something different shows up as a changed line rather than as a passing test — which is
/// why the report names the server version it ran against (D133).
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class ConformanceKitTests : IDisposable
{
    private readonly SharedPostgres _postgres;
    private readonly List<DuckDbFile> _files = [];

    public ConformanceKitTests(SharedPostgres postgres) => _postgres = postgres;

    private static DirectoryInfo Reports =>
        new(Path.Combine(RepoLayout.Corpus.FullName, "conformance"));

    /// <summary>
    /// The in-box ADO.NET source passes the kit on SQLite, on DuckDB and on PostgreSQL. The third is
    /// an ephemeral server this run starts itself (D133): no container, no service, no network. When
    /// no PostgreSQL binaries can be found the case skips with a reason that names what to install,
    /// and <c>CHALK_TEST_POSTGRES_REQUIRED=1</c> — which CI sets — makes that skip a failure.
    /// </summary>
    [Theory]
    [MemberData(nameof(Dialects))]
    public async Task The_in_box_source_passes_the_kit(string dialect)
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        SkipWithoutPostgres(dialect);

        var (source, _) = Build(dialect, honest: true);
        var report = await SourceConformance.RunAsync(
            source, SeedingOptions(dialect), TestContext.Current.CancellationToken);

        await RecordAsync(dialect, report, TestContext.Current.CancellationToken);
        Assert.True(report.Passed, report.ToString());

        // A run that skipped everything would also "pass"; the point is that the checks ran.
        Assert.True(
            report.Findings.Count(f => f.Outcome == ConformanceOutcome.Pass) >= 15,
            $"only {report.Findings.Count} checks ran:\n{report}");
    }

    /// <summary>
    /// Rev 3's deliberately-lying adapter, exactly as the design describes it: the SQLite preset —
    /// which claims <c>StringCollation.Binary</c> — over a table whose text column is declared
    /// <c>COLLATE NOCASE</c>. The descriptor is honest about the engine and wrong about this
    /// database, which is the failure mode a manual cannot catch.
    /// </summary>
    [Fact]
    public async Task The_kit_catches_a_descriptor_that_claims_a_binary_collation_it_does_not_have()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);

        var (source, _) = Build("sqlite", honest: false);
        var failure = await Assert.ThrowsAsync<ConformanceException>(
            () => SourceConformance.VerifyAsync(
                source, SeedingOptions("sqlite", noCase: true), TestContext.Current.CancellationToken));

        Assert.False(failure.Report.Passed);
        var collation = failure.Report.Findings.Single(f => f.Subject == "string collation");
        Assert.Equal(ConformanceOutcome.Fail, collation.Outcome);
        Assert.Contains("StringCollation.Binary", collation.Declared, StringComparison.Ordinal);
        Assert.Contains("ignores case", collation.Observed, StringComparison.Ordinal);
    }

    /// <summary>
    /// F341: a collation that ignores trailing spaces is not binary, though it tells case and accents apart,
    /// and one called binary often does: MySQL's <c>utf8mb4_bin</c>. SQLite's <c>RTRIM</c> stands for it
    /// here. The check that asks used to be skipped under a binary claim.
    /// </summary>
    [Fact]
    public async Task The_kit_catches_a_binary_collation_that_ignores_trailing_spaces()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);

        var (source, _) = Build("sqlite", honest: true);
        var report = await SourceConformance.RunAsync(
            source,
            SeedingOptions("sqlite", checks: ConformanceChecks.Dialect, collate: "RTRIM"),
            TestContext.Current.CancellationToken);

        Assert.False(report.Passed, report.ToString());
        Assert.Equal(ConformanceOutcome.Pass, report.Findings.Single(f => f.Subject == "string collation").Outcome);
        var equality = report.Findings.Single(f => f.Subject == "string equality");
        Assert.Equal(ConformanceOutcome.Fail, equality.Outcome);
        Assert.Contains("text_value = 'alpha ' matched 1 rows where Chalk matches 0", equality.Observed, StringComparison.Ordinal);
        Assert.Contains("utf8mb4_0900_bin", equality.Advice, StringComparison.Ordinal);
    }

    /// <summary>A binary collation that is one is asked, and passes.</summary>
    [Fact]
    public async Task The_kit_asks_a_binary_collation_about_equality()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);

        var (source, _) = Build("sqlite", honest: true);
        var report = await SourceConformance.RunAsync(
            source, SeedingOptions("sqlite", checks: ConformanceChecks.Dialect), TestContext.Current.CancellationToken);

        var equality = report.Findings.Single(f => f.Subject == "string equality");
        Assert.Equal(ConformanceOutcome.Pass, equality.Outcome);
        Assert.Contains("StringCollation.Binary", equality.Declared, StringComparison.Ordinal);
    }

    /// <summary>
    /// F27: a source whose division of two integers is real division is caught, and it is caught by
    /// the type as well as the value.
    /// </summary>
    /// <remarks>
    /// The database is DuckDB and the profile is DuckDB's in every respect but its <em>name</em>,
    /// which is what makes the probe write <c>/</c> rather than the <c>//</c> Chalk's DuckDB
    /// dialect generates (ADR 0027) — the position every source outside the three presets is in.
    /// This is the exact run that used to pass: the old probe cast the result to DOUBLE PRECISION
    /// and accepted any text beginning <c>-2</c>, so <c>-2.3333333333333335</c> read as
    /// "truncates towards zero".
    /// </remarks>
    [Fact]
    public async Task The_kit_catches_a_source_whose_division_of_two_integers_is_real_division()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);

        var (source, _) = Build("duckdb", honest: true, profileOverride: NotNamedDuckDb);
        var report = await SourceConformance.RunAsync(
            source,
            SeedingOptions("duckdb", checks: ConformanceChecks.Dialect),
            TestContext.Current.CancellationToken);

        Assert.False(report.Passed, report.ToString());
        var finding = report.Findings.Single(f => f.Subject == "integer division of a negative");
        Assert.Equal(ConformanceOutcome.Fail, finding.Outcome);
        Assert.Contains("-7 / 3 = -2.3333333333333335", finding.Observed, StringComparison.Ordinal);
        Assert.Contains("not in an integer type", finding.Observed, StringComparison.Ordinal);

        // The provider's own field type, which is what the old probe cast away.
        Assert.Contains("Double", finding.Observed, StringComparison.Ordinal);
        Assert.Contains("real division", finding.Advice, StringComparison.Ordinal);
    }

    /// <summary>
    /// DuckDB's profile under another name. Everything the kit reads from a profile is DuckDB's —
    /// quoting, casing, collation, NULL placement, precisions — except the preset name, which is
    /// what selects the dialect the planner generates with and therefore the operator the kit
    /// probes.
    /// </summary>
    private static DialectProfileDescriptor NotNamedDuckDb { get; } = new()
    {
        Dialect = "ansi",
        Quoting = DialectProfiles.DuckDb.Quoting,
        QuotedCasing = DialectProfiles.DuckDb.QuotedCasing,
        UnquotedCasing = DialectProfiles.DuckDb.UnquotedCasing,
        CaseSensitiveIdentifiers = DialectProfiles.DuckDb.CaseSensitiveIdentifiers,
        Conformance = DialectProfiles.DuckDb.Conformance,
        MaxNumericPrecision = DialectProfiles.DuckDb.MaxNumericPrecision,
        MaxTimestampPrecision = DialectProfiles.DuckDb.MaxTimestampPrecision,
        HasBoolean = DialectProfiles.DuckDb.HasBoolean,
        DefaultNullCollation = DialectProfiles.DuckDb.DefaultNullCollation,
        SupportsNullOrderingClause = DialectProfiles.DuckDb.SupportsNullOrderingClause,
        StringCollation = DialectProfiles.DuckDb.StringCollation,
        ParameterPlaceholder = DialectProfiles.DuckDb.ParameterPlaceholder,
    };

    /// <summary>
    /// F16(e): a unique key that is not unique is caught. Declared by hand, because no discovery
    /// would invent one — which is the point: this is the claim a host makes.
    /// </summary>
    [Fact]
    public async Task The_kit_catches_a_unique_key_that_is_not_unique()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);

        // `text_other` holds four distinct values over sixteen rows, so declaring it unique is a lie.
        var (source, _) = Build("sqlite", honest: true, falseUniqueKey: "text_other");
        var report = await SourceConformance.RunAsync(
            source,
            SeedingOptions("sqlite", checks: ConformanceChecks.Uniqueness),
            TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        var finding = report.Findings.Single(f => f.Outcome == ConformanceOutcome.Fail);
        Assert.Contains("text_other", finding.Subject, StringComparison.Ordinal);
        Assert.Contains("share the key", finding.Observed, StringComparison.Ordinal);
    }

    /// <summary>
    /// All three dialects, always. PostgreSQL is a real case now rather than one that appears only
    /// when an environment variable is set: the fixture starts a server from binaries on the machine,
    /// and says what to install when it cannot.
    /// </summary>
    public static TheoryData<string> Dialects() => ["sqlite", "duckdb", "postgresql"];

    private void SkipWithoutPostgres(string dialect)
    {
        if (dialect != "postgresql")
        {
            return;
        }

        Assert.SkipWhen(
            _postgres.Fixture.SkipReason is not null, _postgres.Fixture.SkipReason ?? string.Empty);
    }

    /// <summary>What the report records for this run: a server version, or the engine's own build.</summary>
    private string ServerOf(string dialect) => dialect switch
    {
        "postgresql" => _postgres.Fixture.ServerVersion.Length > 0
            ? _postgres.Fixture.ServerVersion
            : "an existing server named by CHALK_TEST_POSTGRES",
        "sqlite" => "SQLite through Microsoft.Data.Sqlite, in-process",
        _ => "DuckDB through DuckDB.NET, in-process",
    };

    private static DialectProfileDescriptor Profile(string dialect) => dialect switch
    {
        "sqlite" => DialectProfiles.Sqlite,
        "duckdb" => DialectProfiles.DuckDb,
        "postgresql" => DialectProfiles.PostgreSql,
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "no preset"),
    };

    /// <summary>
    /// F323: a function a preset leaves out because the database answers it differently is caught
    /// when a host claims it anyway. SQLite answers NULL for <c>POWER(-7, 0.5)</c>, where Chalk
    /// gives NaN.
    /// </summary>
    [Fact]
    public async Task The_kit_catches_a_function_sqlite_answers_differently()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);

        var (source, _) = Build("sqlite", honest: true, extraFunctions: [FunctionId.Power]);
        var report = await SourceConformance.RunAsync(
            source,
            SeedingOptions("sqlite", checks: ConformanceChecks.Dialect),
            TestContext.Current.CancellationToken);

        Assert.False(report.Passed, report.ToString());
        var power = report.Findings.Single(f => f.Subject == "POWER at its edges");
        Assert.Equal(ConformanceOutcome.Fail, power.Outcome);
        Assert.Contains("= NULL where Chalk gives NaN", power.Observed, StringComparison.Ordinal);
        Assert.Contains("Remove FunctionId.Power", power.Advice, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same for PostgreSQL, which raises an error where Chalk answers: for
    /// <c>POWER(-7, 0.5)</c>, and for an <c>EXP</c> too large for a double.
    /// </summary>
    [Fact]
    public async Task The_kit_catches_functions_postgresql_raises_an_error_for()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        SkipWithoutPostgres("postgresql");

        var (source, _) = Build("postgresql", honest: true, extraFunctions: [FunctionId.Power, FunctionId.Exp]);
        var report = await SourceConformance.RunAsync(
            source,
            SeedingOptions("postgresql", checks: ConformanceChecks.Dialect),
            TestContext.Current.CancellationToken);

        Assert.False(report.Passed, report.ToString());
        foreach (var subject in new[] { "POWER at its edges", "EXP on overflow" })
        {
            var finding = report.Findings.Single(f => f.Subject == subject);
            Assert.Equal(ConformanceOutcome.Fail, finding.Outcome);
            Assert.Contains("raised an error where Chalk answers", finding.Observed, StringComparison.Ordinal);
        }

        // What the preset does claim there passes.
        Assert.All(
            report.Findings.Where(f => f.Subject is "POSITION by code point" or "REPLACE"
                or "STARTS_WITH and ENDS_WITH" or "LTRIM and RTRIM"),
            f => Assert.Equal(ConformanceOutcome.Pass, f.Outcome));
    }

    /// <summary>
    /// D416: a host that says its database's functions over binary values count bytes has the kit ask them.
    /// SQLite, under a profile that does not name it, counts them, and joins two blobs into a text. Of the
    /// preset, whose dialect ChalkQL has measured, the claim is refused.
    /// </summary>
    [Fact]
    public async Task The_kit_asks_what_a_host_claims_of_binary_functions()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        var unnamed = DialectProfiles.Ansi
            .With(parameterPlaceholder: DialectProfiles.Sqlite.ParameterPlaceholder)
            .WithBinaryFunctionsCountBytes(true);
        async Task<ConformanceFinding> AskedAsync(IEnumerable<FunctionId> removed)
        {
            var all = AdoCapabilities.For(unnamed);
            var (_, keepAlive) = Build("sqlite", honest: true);
            var source = new AdoSourceBuilder("kit", () => new SqliteConnection(keepAlive!.ConnectionString), "kit")
                .Dialect(unnamed)
                .Capabilities(new Chalk.Catalog.SourceCapabilities
                {
                    QueryLanguage = all.QueryLanguage,
                    PushablePredicates = all.PushablePredicates,
                    PushableFunctions = [.. all.PushableFunctions.Except(removed)],
                    SupportsProject = true,
                })
                .AddTable(ConformanceDataset.DefaultTable, ConformanceDataset.Columns, configure: t => t.UniqueKey("id"))
                .Build();
            var report = await SourceConformance.RunAsync(
                source,
                new ConformanceOptions
                {
                    Checks = ConformanceChecks.Dialect,
                    Seed = async (seed, ct) =>
                    {
                        // The profile is ANSI's and so are its literals, which SQLite takes without their types.
                        foreach (var sql in seed.Inserts.Prepend(seed.CreateTable))
                        {
                            await ExecuteAsync(
                                (AdoSource)seed.Source,
                                sql.Replace("TIMESTAMP '", "'", StringComparison.Ordinal).Replace("DATE '", "'", StringComparison.Ordinal),
                                ct);
                        }
                    },
                },
                TestContext.Current.CancellationToken);
            return report.Findings.Single(f => f.Subject == "functions over binary values");
        }

        FunctionId[] spelledOtherwise = [FunctionId.Position, FunctionId.Substring];
        var joined = await AskedAsync(spelledOtherwise);
        Assert.Equal(ConformanceOutcome.Fail, joined.Outcome);
        Assert.Contains("X'AB' || X'CD' = X'ABCD'", joined.Observed, StringComparison.Ordinal);
        Assert.DoesNotContain("OCTET_LENGTH", joined.Observed, StringComparison.Ordinal);
        Assert.Contains("WithBinaryFunctionsCountBytes(false)", joined.Advice, StringComparison.Ordinal);

        var counted = await AskedAsync([.. spelledOtherwise, FunctionId.Concat]);
        Assert.Equal((ConformanceOutcome.Pass, "all 4 answers are Chalk's"), (counted.Outcome, counted.Observed));
    }

    private static Chalk.Catalog.SourceCapabilities Claiming(
        Chalk.Catalog.SourceCapabilities capabilities, IReadOnlyList<FunctionId>? extra)
    {
        if (extra is null)
        {
            return capabilities;
        }

        return new Chalk.Catalog.SourceCapabilities
        {
            QueryLanguage = capabilities.QueryLanguage,
            PushablePredicates = capabilities.PushablePredicates,
            PushableFunctions = [.. capabilities.PushableFunctions, .. extra],
            PushableAggregates = capabilities.PushableAggregates,
            NativeFunctions = capabilities.NativeFunctions,
            UnsupportedFunctions = capabilities.UnsupportedFunctions,
            SupportsProject = capabilities.SupportsProject,
            SupportsSort = capabilities.SupportsSort,
            SupportsLimit = capabilities.SupportsLimit,
            SupportsOffset = capabilities.SupportsOffset,
            SupportsDistinct = capabilities.SupportsDistinct,
            SupportsGroupBy = capabilities.SupportsGroupBy,
            SupportsHaving = capabilities.SupportsHaving,
            SupportsInnerJoin = capabilities.SupportsInnerJoin,
            SupportsOuterJoin = capabilities.SupportsOuterJoin,
            SupportsSemiAntiJoin = capabilities.SupportsSemiAntiJoin,
            MaxPushdownRows = capabilities.MaxPushdownRows,
            MaxInList = capabilities.MaxInList,
            SupportsParameters = capabilities.SupportsParameters,
            SupportsValuesJoin = capabilities.SupportsValuesJoin,
            SupportsMaskPushdown = capabilities.SupportsMaskPushdown,
            SupportsCase = capabilities.SupportsCase,
            SupportsRowValueInList = capabilities.SupportsRowValueInList,
        };
    }

    /// <summary>
    /// Design 88: the PostgreSQL preset says its string equality is Chalk's, which holds under any
    /// deterministic collation. A table under a nondeterministic one compares 'alpha' and 'ALPHA' as
    /// equal and groups them together, and the kit says so, naming the way out.
    /// </summary>
    [Fact]
    public async Task The_kit_catches_a_database_whose_equality_is_its_collations()
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        SkipWithoutPostgres("postgresql");

        var (source, _) = Build("postgresql", honest: true);
        var report = await SourceConformance.RunAsync(
            source,
            SeedingOptions("postgresql", checks: ConformanceChecks.Dialect, nondeterministic: "chalk_kit_ci"),
            TestContext.Current.CancellationToken);

        Assert.False(report.Passed, report.ToString());
        var equality = report.Findings.Single(f => f.Subject == "string equality");
        Assert.Equal(ConformanceOutcome.Fail, equality.Outcome);
        Assert.Contains("text_value = 'alpha' matched 3 rows where Chalk matches 1", equality.Observed, StringComparison.Ordinal);
        Assert.Contains("WithEqualityMatchesCodePoints(false)", equality.Advice, StringComparison.Ordinal);
    }

    /// <summary>
    /// A source over a private in-memory database, with the kit's table created but not filled —
    /// the kit's own seed callback does that, which is the path an adapter author takes.
    /// </summary>
    private (AdoSource Source, DbConnection? KeepAlive) Build(
        string dialect,
        bool honest,
        string? falseUniqueKey = null,
        DialectProfileDescriptor? profileOverride = null,
        IReadOnlyList<FunctionId>? extraFunctions = null)
    {
        var profile = profileOverride ?? Profile(dialect);
        var connectionString = dialect switch
        {
            "sqlite" => $"Data Source=chalk-kit-{Guid.NewGuid():N};Mode=Memory;Cache=Shared",

            // A file under the test temp root, not the working tree: ":memory:name" is a path to
            // DuckDB.NET 1.5.5, and it was writing a real database wherever the test process stood
            // (D133 §0c).
            "duckdb" => NewDuckDbFile().ConnectionString,
            _ => _postgres.Fixture.ConnectionString!,
        };
        DbConnection Connect() => dialect switch
        {
            "sqlite" => new SqliteConnection(connectionString),
            "duckdb" => new DuckDBConnection(connectionString),
            _ => new NpgsqlConnection(connectionString),
        };

        // The two in-memory engines drop the database when the last connection closes, so one is
        // held open for the life of the process. A real PostgreSQL needs no such thing.
        DbConnection? keepAlive = null;
        if (dialect is "sqlite" or "duckdb")
        {
            keepAlive = Connect();
            keepAlive.Open();
            Alive.Add(keepAlive);
        }

        var builder = new AdoSourceBuilder("kit", Connect, dialect)
            .Dialect(honest
                ? profile
                : profile.With(stringCollation: StringCollation.Binary))
            .Capabilities(Claiming(AdoCapabilities.For(profile), extraFunctions));

        // Registered by hand rather than discovered: the table does not exist yet — the kit's seed
        // callback creates it — and a false unique key is a claim no discovery would make.
        builder.AddTable(
            ConformanceDataset.DefaultTable,
            ConformanceDataset.Columns,
            configure: t =>
            {
                t.UniqueKey("id");
                if (falseUniqueKey is not null)
                {
                    t.UniqueKey(falseUniqueKey);
                }
            });

        return (builder.Build(), keepAlive);
    }

    /// <summary>
    /// The seed: create the table and insert the kit's rows, through the source's own connection.
    /// The <c>NOCASE</c> variant is the lying adapter's database — the same preset over a table
    /// whose text column compares case-insensitively.
    /// </summary>
    private ConformanceOptions SeedingOptions(
        string dialect,
        bool noCase = false,
        ConformanceChecks checks = ConformanceChecks.All,
        string? nondeterministic = null,
        string? collate = null) => new()
    {
        Checks = checks,
        Server = ServerOf(dialect),
        Seed = async (seed, ct) =>
        {
            var source = (AdoSource)seed.Source;

            // The in-memory engines start empty; a real PostgreSQL holds last run's table.
            await ExecuteAsync(source, $"DROP TABLE IF EXISTS \"{seed.Table}\"", ct)
                .ConfigureAwait(false);

            var collation = noCase ? "NOCASE" : collate;
            var create = collation is null
                ? seed.CreateTable
                : seed.CreateTable.Replace(
                    "\"text_value\" VARCHAR", $"\"text_value\" VARCHAR COLLATE {collation}", StringComparison.Ordinal);
            if (nondeterministic is not null)
            {
                // PostgreSQL's ICU collation that ignores case, declared nondeterministic, as a
                // host's database might declare its text.
                await ExecuteAsync(
                    source,
                    $"CREATE COLLATION IF NOT EXISTS {nondeterministic} "
                    + "(provider = icu, locale = 'und-u-ks-level2', deterministic = false)",
                    ct).ConfigureAwait(false);
                create = seed.CreateTable.Replace(
                    "\"text_value\" VARCHAR", $"\"text_value\" VARCHAR COLLATE {nondeterministic}", StringComparison.Ordinal);
            }

            await ExecuteAsync(source, create, ct).ConfigureAwait(false);
            foreach (var insert in seed.Inserts)
            {
                await ExecuteAsync(source, insert, ct).ConfigureAwait(false);
            }
        },
    };

    /// <summary>
    /// One statement through the source itself. The kit hands an adapter the SQL and lets it decide
    /// how to run it; the in-box source's own query path is the obvious way, and it proves that path
    /// works for DDL too.
    /// </summary>
    private static async Task ExecuteAsync(AdoSource source, string sql, CancellationToken ct)
    {
        using var arena = new ExecutionArena();
        var request = new RemoteQueryRequest
        {
            QueryText = sql,
            PushedPlan = new Rel(),
            Parameters = [],
            ParameterTypes = [],
            OutputSchema = new Apache.Arrow.Schema([], null),
            BatchSize = 1,
        };

        await foreach (var batch in source.ExecuteQueryAsync(
            request, new ScanContext { Stats = new ExecutionStats(), Arena = arena }, ct))
        {
            batch.Dispose();
        }
    }

    private static async Task RecordAsync(string dialect, ConformanceReport report, CancellationToken ct)
    {
        Reports.Create();
        await File.WriteAllTextAsync(
            Path.Combine(Reports.FullName, dialect + ".txt"), report.ToString(), ct);
    }

    /// <summary>
    /// The connections that keep each private database alive for the life of the process. A test
    /// class cannot dispose them without closing the database the assertions still read.
    /// </summary>
    private static readonly List<DbConnection> Alive = [];

    private DuckDbFile NewDuckDbFile()
    {
        var file = DuckDbFile.Create("kit");
        _files.Add(file);
        return file;
    }

    /// <summary>
    /// Deletes this test's DuckDB files. The keep-alive connections outlive the class on purpose, so
    /// the file is unlinked while it is still open — which is what an operating system is for, and
    /// what keeps the working tree clean whichever order things shut down in.
    /// </summary>
    public void Dispose()
    {
        foreach (var file in _files)
        {
            file.Dispose();
        }

        _files.Clear();
    }
}
