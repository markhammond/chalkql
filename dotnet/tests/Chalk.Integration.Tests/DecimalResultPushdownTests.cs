using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// DECIMAL arithmetic answers alike wherever it runs (F340, F377, F378, F379). ChalkQL rounds a product, a
/// sum or a quotient into its declared scale, half away from zero: <c>a * 2</c> over a <c>DECIMAL(28, 10)</c>
/// is a <c>DECIMAL(38, 9)</c>. A database keeps the tenth place, or divides as it likes, so it is sent the
/// rounding, or ChalkQL computes it. Before, PostgreSQL, DuckDB and SQLite answered the product with ten places,
/// which was refused where it was read and changed which rows a filter kept, with nothing said.
/// </summary>
/// <remarks>
/// The rows are chosen to round: five in the place dropped, on both sides of zero, and just under it. None
/// has more than the fifteen digits a double holds, as SQLite keeps a DECIMAL as one.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class DecimalResultPushdownTests(SharedSidecar sidecar, SharedPostgres postgres) : IAsyncDisposable
{
    private sealed record Amount(
        int Id,
        [property: ChalkColumn(Precision = 28, Scale = 10)] decimal? A,
        [property: ChalkColumn(Precision = 28, Scale = 8)] decimal? B,
        [property: ChalkColumn(Precision = 10, Scale = 3)] decimal? E,
        int? I);

    private static readonly Amount[] Amounts =
    [
        new(1, 9.9981726686m, 3.00000001m, 1.125m, 2),
        new(2, 0.0000000001m, 5.00000000m, 0.001m, 5),
        new(3, -0.0000000001m, 5.00000000m, -0.001m, 5),
        new(4, 0.0000000002m, 0.00000001m, 0.002m, 2),
        new(5, 12345.6789012345m, -7.12345678m, -1.125m, -5),
        new(6, -2.5m, 0.5m, 2.5m, 0),
        new(7, null, 1m, null, null),
    ];

    public static TheoryData<string> Places => ["vectorised", "reference", "sqlite", "duckdb", "duckdb-arrow", "postgresql"];

    private readonly List<string> _files = [];

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _files)
        {
            File.Delete(file);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Each statement answers what ChalkQL's reference executor answers over the same rows, to the digit,
    /// where the host is strict.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_rounded_decimal_result_answers_as_chalkql_answers_it(string place)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place, DecimalArithmetic.Strict);
        await using var here = await EngineAsync("reference");

        var failures = new List<string>();
        foreach (var sql in Statements)
        {
            var expected = await AnswerAsync(here, sql);
            var got = await AnswerAsync(engine, sql);
            if (got != expected)
            {
                failures.Add($"{sql}\n   answered {got}\n   not      {expected}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static readonly string[] Statements =
    [
        // A product, a sum and a difference whose scale gives way, in a select list.
        "SELECT id, a * 2 FROM amounts",
        "SELECT id, a * i FROM amounts",
        "SELECT id, a * b FROM amounts",
        "SELECT id, a * 2 * b FROM amounts",
        "SELECT id, CAST(a AS DECIMAL(38, 10)) + e FROM amounts",
        "SELECT id, CAST(a AS DECIMAL(38, 10)) - CAST(b AS DECIMAL(38, 8)) FROM amounts",

        // Where nothing would say the answer is wrong: a filter, a grouping, a sum, a sort, a join.
        "SELECT id FROM amounts WHERE a * 5 = 0.000000001",
        "SELECT id FROM amounts WHERE a * 5 < 0",
        "SELECT id FROM amounts WHERE a * 2 > 0.0000000001",
        "SELECT a * 2, COUNT(*) FROM amounts GROUP BY a * 2",
        "SELECT SUM(a * 5), MIN(a * 5), MAX(a * 5) FROM amounts",
        "SELECT x.id, y.id FROM amounts x JOIN amounts y ON x.a * 5 = y.a * 5 AND x.id < y.id",

        // The cast a host writes to be sure of the type it already has.
        "SELECT id, CAST(a * 2 AS DECIMAL(38, 9)) FROM amounts",
        "SELECT id FROM amounts WHERE CAST(a * 5 AS DECIMAL(38, 9)) = 0.000000001",

        // A division by a constant: one whose reciprocal ends, and one whose does not.
        "SELECT id, a / 4, a / 10, a / 0.8, a / -8 FROM amounts",
        "SELECT id, e / 4, e / 3, i / 2.5, i / 0.3 FROM amounts",
        "SELECT id FROM amounts WHERE e / 4 = 0.00025",
        "SELECT SUM(e / 8), SUM(e / 7) FROM amounts",
        "SELECT i, AVG(a), AVG(e) FROM amounts GROUP BY i",

        // Arithmetic that drops nothing, as wide as SQLite's doubles hold and wider.
        "SELECT id, a + 1.5, e + 1.5, e * 2 FROM amounts",
        "SELECT id FROM amounts WHERE a + 12345.6789012345 = 24691.357802469",
    ];

    /// <summary>
    /// By default a database's own arithmetic may answer an aggregate, whose last digits can then differ, and
    /// nothing else: every other statement still answers to the digit, on every path a host reads by.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task By_default_only_the_last_digits_of_an_aggregate_can_differ(string place)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place);
        await using var here = await EngineAsync("reference");

        var failures = new List<string>();
        foreach (var sql in Statements.Concat(Boundaries).Concat(Aggregates))
        {
            var expected = await AnswerAsync(here, sql);
            var got = await AnswerAsync(engine, sql);
            if (Aggregates.Contains(sql) ? !Near(got, expected) : got != expected)
            {
                failures.Add($"{sql}\n   answered {got}\n   not      {expected}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// A host that accepts the source's arithmetic anywhere is still answered, near what ChalkQL answers: no
    /// value is refused where it is read, and none is SQLite's quotient of two integers, 7 / 2 = 3.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task The_sources_arithmetic_accepted_anywhere_differs_in_its_last_digits(string place)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place, DecimalArithmetic.Source);
        await using var here = await EngineAsync("reference");

        var failures = new List<string>();
        foreach (var sql in Aggregates.Append("SELECT id, a / 3, e / 7, e / 4, a * 2, a * b, a / NULLIF(i, 0) FROM amounts"))
        {
            var expected = await AnswerAsync(here, sql);
            var got = await AnswerAsync(engine, sql);
            if (!Near(got, expected))
            {
                failures.Add($"{sql}\n   answered {got}\n   not      {expected}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// What the setting is for: by default DuckDB groups and answers one row for each group, and only to a
    /// strict host does it send every row. PostgreSQL divides as ChalkQL does, so it groups for both. SQLite's
    /// doubles hold fewer digits than a quotient is declared with, so it groups only where its arithmetic is
    /// accepted anywhere.
    /// </summary>
    [Theory]
    [InlineData("postgresql", DecimalArithmetic.Strict, true)]
    [InlineData("postgresql", DecimalArithmetic.SourceInAggregates, true)]
    [InlineData("duckdb", DecimalArithmetic.Strict, false)]
    [InlineData("duckdb", DecimalArithmetic.SourceInAggregates, true)]
    [InlineData("duckdb-arrow", DecimalArithmetic.SourceInAggregates, true)]
    [InlineData("duckdb", DecimalArithmetic.Source, true)]
    [InlineData("sqlite", DecimalArithmetic.Strict, false)]
    [InlineData("sqlite", DecimalArithmetic.SourceInAggregates, false)]
    [InlineData("sqlite", DecimalArithmetic.Source, true)]
    public async Task A_sum_of_quotients_is_grouped_where_the_host_accepts_the_arithmetic(
        string place, DecimalArithmetic accepted, bool grouped)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place, accepted);

        var sent = await SentAsync(engine, "SELECT i, SUM(a / 3) AS s FROM amounts GROUP BY i");

        Assert.Equal(grouped, sent.Contains("GROUP BY", StringComparison.Ordinal));
        Assert.Equal(grouped, sent.Contains("SUM(", StringComparison.Ordinal));
    }

    /// <summary>
    /// Why a filter stays ChalkQL's by default. DuckDB divides as doubles, so a third of 12345.6789012345 is
    /// not 4115.2263004115 there, and the row a host asked for would not be answered.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_filter_over_a_quotient_answers_the_same_rows_everywhere_by_default(string place)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place);

        Assert.Equal("5", await AnswerAsync(engine, Boundaries[0]));
    }

    /// <summary>Filters, groupings and joins a digit decides, in a database's own arithmetic.</summary>
    private static readonly string[] Boundaries =
    [
        "SELECT id FROM amounts WHERE a / 3 = 4115.2263004115",
        "SELECT id FROM amounts WHERE a / 3 >= 4115.2263004115",
        "SELECT id, a / 3, a / 7, e / 7, a / NULLIF(i, 0) FROM amounts",
        "SELECT a / 3, COUNT(*) FROM amounts GROUP BY a / 3",
        "SELECT COUNT(DISTINCT a / 3) FROM amounts",
        "SELECT i, SUM(CASE WHEN a / 3 = 4115.2263004115 THEN e END) FROM amounts GROUP BY i",
        "SELECT i, SUM(e) FILTER (WHERE a / 3 = 4115.2263004115) FROM amounts GROUP BY i",
        "SELECT x.id, y.id FROM amounts x JOIN amounts y ON x.a / 3 = y.a / 3",
    ];

    /// <summary>Aggregates over what a database may compute its own way.</summary>
    private static readonly string[] Aggregates =
    [
        "SELECT i, SUM(a / 3), AVG(a / 3), MIN(a / 3), MAX(a / 3), COUNT(a / 3) FROM amounts GROUP BY i",
        "SELECT SUM(a / 7), SUM(e / 7), AVG(e / 3) FROM amounts",
        "SELECT SUM(a / NULLIF(i, 0)) FROM amounts",
        "SELECT i, SUM(e / 3) FROM amounts WHERE a * 2 > 0.0000000001 GROUP BY i HAVING SUM(e / 3) > 0",
        "SELECT STDDEV_POP(e), VAR_POP(e), STDDEV_SAMP(a) FROM amounts",
    ];

    /// <summary>Whether two answers have the same rows and columns, with numbers alike to nine places.</summary>
    private static bool Near(string got, string expected)
    {
        string[][] left = Split(got), right = Split(expected);
        return left.Length == right.Length && left.Zip(right).All(rows =>
            rows.First.Length == rows.Second.Length && rows.First.Zip(rows.Second).All(values =>
                values.First == values.Second
                || (decimal.TryParse(values.First, NumberStyles.Float, CultureInfo.InvariantCulture, out var one)
                    && decimal.TryParse(values.Second, NumberStyles.Float, CultureInfo.InvariantCulture, out var other)
                    && Math.Abs(one - other) < 0.000000001m)));

        static string[][] Split(string answer) => [.. answer.Split(' ').Select(row => row.Split(':'))];
    }

    /// <summary>
    /// Written down once, so a change that moved every place at once is seen: five in the tenth place rounds
    /// away from zero, on each side of it, and a two does not.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task Half_a_unit_rounds_away_from_zero_everywhere(string place)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place);

        Assert.Equal(
            "1:49.990863343 2:0.000000001 3:-0.000000001 4:0.000000001 5:61728.394506173 6:-12.500000000 7:NULL",
            await AnswerAsync(engine, "SELECT id, a * 5 FROM amounts"));
        Assert.Equal("2 4", await AnswerAsync(engine, "SELECT id FROM amounts WHERE a * 5 = 0.000000001"));
        Assert.Equal(
            "1:0.28125000000000 2:0.00025000000000 3:-0.00025000000000 4:0.00050000000000"
            + " 5:-0.28125000000000 6:0.62500000000000 7:NULL",
            await AnswerAsync(engine, "SELECT id, e / 4 FROM amounts"));
    }

    /// <summary>
    /// What each database is sent. PostgreSQL and DuckDB are sent the rounding and the reciprocal; SQLite,
    /// which computes a DECIMAL as a double, is sent the columns.
    /// </summary>
    [Theory]
    [InlineData("postgresql")]
    [InlineData("duckdb")]
    [InlineData("sqlite")]
    public async Task A_database_is_sent_the_rounding_where_it_rounds_as_chalkql_does(string place)
    {
        SkipUnless(place);
        await using var engine = await EngineAsync(place);

        var product = await SentAsync(engine, "SELECT id FROM amounts WHERE a * 5 = 0.000000001");
        var quarter = await SentAsync(engine, "SELECT id, a / 4 AS q FROM amounts");
        if (place == "sqlite")
        {
            Assert.DoesNotContain("* 5", product, StringComparison.Ordinal);
            Assert.DoesNotContain("0.25", quarter, StringComparison.Ordinal);
            return;
        }

        Assert.Contains("CAST(\"a\" * 5 AS DECIMAL(38, 9)) = 0.000000001", product, StringComparison.Ordinal);
        Assert.Contains("CAST(\"a\" * 0.25 AS DECIMAL(38, 20)) AS \"q\"", quarter, StringComparison.Ordinal);
    }

    /// <summary>
    /// MySQL's cast answers the largest DECIMAL for a value past it, so the product is sent a term that
    /// raises there. Planned only: what it answers was measured on 8.4.13 and 9.7.4.
    /// </summary>
    [Fact]
    public async Task MySql_is_sent_a_product_that_fails_where_it_does_not_fit()
    {
        SkipUnless("vectorised");
        await using var engine = await CreateAsync(
            "mysql",
            new AdoSourceBuilder("db", () => throw new InvalidOperationException("planning only"), "db")
                .Dialect(MySql)
                .Capabilities(AdoCapabilities.For(MySql))
                .AddTable(
                    "amounts",
                    [
                        new() { Name = "id", Type = ChalkType.Int32() },
                        new() { Name = "a", Type = ChalkType.Decimal(28, 10, nullable: true) },
                        new() { Name = "b", Type = ChalkType.Decimal(28, 8, nullable: true) },
                    ])
                .Build());

        var sent = await SentAsync(engine, "SELECT id, a * b AS p, a * 2 AS q, a / 4 AS r FROM amounts");

        Assert.Contains(
            "CAST(`a` * `b` AS DECIMAL(38, 6)) + CASE WHEN ABS(`a` * `b`) >= 99999999999999999999999999999999.9999995"
            + " THEN CAST(`a` * `b` AS SIGNED) * 2 ELSE 0 END",
            sent,
            StringComparison.Ordinal);
        Assert.Contains("CAST(`a` * 2 AS DECIMAL(38, 9))", sent, StringComparison.Ordinal);
        Assert.Contains("CAST(`a` * 0.25 AS DECIMAL(38, 20))", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("/ 3", await SentAsync(engine, "SELECT id, a / 3 AS r FROM amounts"), StringComparison.Ordinal);
    }

    /// <summary>
    /// MySQL, and a database ChalkQL has not measured, group a sum of quotients by default and not for a
    /// strict host. Neither is ever sent a division by a column that may be zero. Planned only: MySQL's
    /// answers were measured on 8.4.13 and 9.7.4.
    /// </summary>
    [Theory]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task A_planned_dialect_groups_a_sum_of_quotients_unless_the_host_is_strict(string dialect)
    {
        SkipUnless("vectorised");
        foreach (var accepted in new[] { DecimalArithmetic.Strict, DecimalArithmetic.SourceInAggregates, DecimalArithmetic.Source })
        {
            var profile = new DialectProfileDescriptor
            {
                Dialect = dialect,
                Quoting = IdentifierQuoting.DoubleQuote,
                QuotedCasing = IdentifierCasing.Unchanged,
                UnquotedCasing = IdentifierCasing.Unchanged,
                MaxNumericPrecision = dialect == "mysql" ? 65u : 38u,
                MaxTimestampPrecision = 6,
                DefaultNullCollation = NullCollation.Low,
                ParameterPlaceholder = ParameterPlaceholder.NamedAt,
                DecimalArithmetic = accepted,
            };
            await using var engine = await CreateAsync(
                dialect + accepted,
                new AdoSourceBuilder("db", () => throw new InvalidOperationException("planning only"), "db")
                    .Dialect(profile)
                    .Capabilities(AdoCapabilities.For(profile))
                    .AddTable(
                        "amounts",
                        [
                            new() { Name = "i", Type = ChalkType.Int32(nullable: true) },
                            new() { Name = "a", Type = ChalkType.Decimal(15, 4, nullable: true) },
                        ])
                    .Build());

            var sent = await SentAsync(engine, "SELECT i, SUM(a / 3) AS s FROM amounts GROUP BY i");
            var filtered = await SentAsync(engine, "SELECT i FROM amounts WHERE a / 3 > 1");
            var unguarded = await SentAsync(engine, "SELECT i, SUM(a / i) AS s FROM amounts GROUP BY i");

            Assert.Equal(accepted != DecimalArithmetic.Strict, sent.Contains("GROUP BY", StringComparison.Ordinal));
            Assert.Equal(accepted != DecimalArithmetic.Strict, sent.Contains(" / 3 AS DECIMAL(26, 15)))", StringComparison.Ordinal));
            Assert.Equal(accepted == DecimalArithmetic.Source, filtered.Contains(" / 3", StringComparison.Ordinal));
            Assert.DoesNotContain(" / ", unguarded, StringComparison.Ordinal);

            // MySQL holds the square of a DECIMAL(15, 4) exactly, so a strict host has it grouped there too.
            var deviation = await SentAsync(engine, "SELECT i, STDDEV_POP(a) AS s FROM amounts GROUP BY i");
            Assert.Equal(
                dialect == "mysql" || accepted != DecimalArithmetic.Strict,
                deviation.Contains("GROUP BY", StringComparison.Ordinal));
        }
    }

    private static DialectProfileDescriptor MySql { get; } = new()
    {
        Dialect = "mysql",
        Quoting = IdentifierQuoting.BackTick,
        QuotedCasing = IdentifierCasing.Unchanged,
        UnquotedCasing = IdentifierCasing.Unchanged,
        CaseSensitiveIdentifiers = false,
        MaxNumericPrecision = 65,
        MaxTimestampPrecision = 6,
        HasBoolean = false,
        DefaultNullCollation = NullCollation.Low,
        SupportsNullOrderingClause = false,
        ParameterPlaceholder = ParameterPlaceholder.NamedAt,
    };

    private void SkipUnless(string place)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(
            place == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
    }

    private static async Task<string> SentAsync(ChalkEngine engine, string sql)
    {
        var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
        return PlanWalker.Rels(prepared.Plan.Root).Single(r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;
    }

    /// <summary>The rows, sorted, columns joined with <c>:</c>; or the error, so one place's is told from an answer.</summary>
    private static async Task<string> AnswerAsync(ChalkEngine engine, string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var prepared = await engine.PrepareAsync(sql, ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[], ct: ct);
            var rows = new List<string>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(
                        ":",
                        row.Select(v => v is null ? "NULL" : Convert.ToString(v, CultureInfo.InvariantCulture)))));
                }
            }

            rows.Sort(StringComparer.Ordinal);
            return string.Join(" ", rows);
        }
        catch (ChalkException failure)
        {
            return "ERROR " + failure.Message;
        }
    }

    /// <summary>An engine over one place; what it <paramref name="accepts"/> is left unsaid where null.</summary>
    private async Task<ChalkEngine> EngineAsync(string place, DecimalArithmetic? accepts = null) => await CreateAsync(place + accepts, place switch
    {
        "sqlite" => await SqliteAsync(DialectProfiles.Sqlite.With(decimalArithmetic: accepts)),
        "duckdb" => await DuckAsync(arrow: false, DialectProfiles.DuckDb.With(decimalArithmetic: accepts)),
        "duckdb-arrow" => await DuckAsync(arrow: true, DialectProfiles.DuckDb.With(decimalArithmetic: accepts)),
        "postgresql" => await PostgresAsync(DialectProfiles.PostgreSql.With(decimalArithmetic: accepts)),
        _ => new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase).AddTable("amounts", Amounts).Build(),
    });

    private async Task<ChalkEngine> CreateAsync(string place, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "decimal-results-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions
                {
                    Engine = place == "reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                },
            },
            TestContext.Current.CancellationToken);

    private static readonly string Table =
        "CREATE TABLE amounts(id INTEGER NOT NULL, a DECIMAL(28,10), b DECIMAL(28,8), e DECIMAL(10,3), i INTEGER);"
        + " INSERT INTO amounts VALUES "
        + string.Join(", ", Amounts.Select(r => $"({r.Id}, {Text(r.A)}, {Text(r.B)}, {Text(r.E)}, {Text(r.I)})"));

    private static string Text(IFormattable? value) => value?.ToString(null, CultureInfo.InvariantCulture) ?? "NULL";

    private static int _databases;

    private async Task<ISourceRuntime> PostgresAsync(DialectProfileDescriptor profile)
    {
        var connection = postgres.Fixture.CreateDatabase(
            "amounts_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _databases)) + ";Pooling=false";
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var create = new NpgsqlCommand(Table, db);
        await create.ExecuteNonQueryAsync();
        return new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .DiscoverTables("public")
            .Build();
    }

    private async Task<ISourceRuntime> DuckAsync(bool arrow, DialectProfileDescriptor profile)
    {
        var path = NewFile("duckdb");
        await using (var connection = new DuckDBConnection("DataSource=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync();
        }

        var builder = DuckDbSources.AddDuckDbSource("db", "DataSource=" + path)
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .DiscoverTables();
        return (arrow ? builder.UseArrowReader() : builder).Build();
    }

    private async Task<ISourceRuntime> SqliteAsync(DialectProfileDescriptor profile)
    {
        var path = NewFile("sqlite");
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync();
        }

        return new AdoSourceBuilder("db", SqliteFactory.Instance, "Data Source=" + path, "main")
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .DiscoverTables()
            .Build();
    }

    private string NewFile(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-amounts-{Environment.ProcessId}-{Guid.NewGuid():N}.{extension}");
        _files.Add(path);
        return path;
    }
}
