using System.Text;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using MySqlConnector;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Integration.Tests;

/// <summary>
/// One statement per thing MySQL might read differently from ChalkQL, each run with everything
/// pushed and again with nothing pushed, over a small table whose rows tell the two answers apart.
/// </summary>
/// <remarks>
/// The table is asked under three collations: the server's default, <c>utf8mb4_0900_ai_ci</c>,
/// under the <c>Locale</c> claim it supports; <c>utf8mb4_0900_bin</c>, the one MySQL collation that
/// compares code points; and <c>utf8mb4_bin</c>, which a host would take for binary and which pads
/// with spaces. The two binary ones under a <c>Binary</c> claim, so string predicates are sent.
/// The outcomes are written to <c>corpus/conformance/mysql/probes-&lt;line&gt;-&lt;collation&gt;.txt</c>.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class MySqlPushdownProbeTests(SharedSidecar sidecar, SharedMySql mysql)
{
    private const string Table = "probe";

    /// <summary>The statements. Each names the difference it looks for.</summary>
    private static readonly (string Name, string Sql)[] Probes =
    [
        ("a backslash in a literal", "SELECT id FROM my.probe WHERE s = 'C:\\temp'"),
        ("a literal ending in a backslash", "SELECT id FROM my.probe WHERE s = 'x\\' OR id = 1"),
        ("a backslash in a LIKE pattern", "SELECT id FROM my.probe WHERE s LIKE 'a\\%'"),
        ("LIKE with ESCAPE", "SELECT id FROM my.probe WHERE s LIKE 'a!%%' ESCAPE '!'"),
        ("|| in a predicate", "SELECT id FROM my.probe WHERE s || '-' || t = 'a-b'"),
        ("|| in the select list", "SELECT id, s || t AS st FROM my.probe"),
        ("CONCAT in a predicate", "SELECT id FROM my.probe WHERE CONCAT(s, t) = 'ab'"),
        ("trailing space in =", "SELECT id FROM my.probe WHERE s = 'pad'"),
        ("trailing space in GROUP BY", "SELECT s, COUNT(*) AS n FROM my.probe GROUP BY s"),
        ("trailing space in DISTINCT", "SELECT DISTINCT s FROM my.probe"),
        ("trailing space in a join", "SELECT a.id, b.id AS bid FROM my.probe a JOIN my.probe b ON a.s = b.s"),
        ("tab against the padding", "SELECT id FROM my.probe WHERE s < 'pad'"),
        ("ORDER BY a string with NULLs", "SELECT id, s FROM my.probe ORDER BY s, id"),
        ("ORDER BY DESC NULLS FIRST", "SELECT id, s FROM my.probe ORDER BY s DESC NULLS FIRST, id"),
        ("integer division in a predicate", "SELECT id FROM my.probe WHERE i / 3 = 2"),
        ("integer division projected", "SELECT id, i / 3 AS q FROM my.probe"),
        ("MOD of a negative", "SELECT id, MOD(i, 3) AS m FROM my.probe"),
        ("division by zero", "SELECT id, i / (i - i) AS z FROM my.probe WHERE id = 1"),
        ("SUM of an integer", "SELECT SUM(i) AS s FROM my.probe"),
        ("AVG of an integer", "SELECT AVG(i) AS a FROM my.probe"),
        ("SUM of a decimal", "SELECT SUM(n) AS s FROM my.probe"),
        ("decimal times an integer", "SELECT id, n * 2 AS n2 FROM my.probe"),
        ("a comparison projected", "SELECT id, i > 5 AS big FROM my.probe"),
        ("a boolean column", "SELECT id FROM my.probe WHERE flag"),
        ("a boolean column projected", "SELECT id, flag FROM my.probe"),
        ("CHAR_LENGTH of a multibyte string", "SELECT id FROM my.probe WHERE CHAR_LENGTH(s) = 4"),
        ("UPPER", "SELECT id, UPPER(s) AS u FROM my.probe"),
        ("SUBSTRING", "SELECT id, SUBSTRING(s FROM 2 FOR 2) AS sub FROM my.probe"),
        ("POSITION", "SELECT id, POSITION('a' IN s) AS p FROM my.probe"),
        ("TRIM", "SELECT id, TRIM(s) AS t FROM my.probe"),
        ("CAST to VARCHAR", "SELECT id, CAST(i AS VARCHAR) AS v FROM my.probe"),
        ("CAST to INTEGER", "SELECT id, CAST(n AS INTEGER) AS v FROM my.probe"),
        ("CAST to DOUBLE", "SELECT id, CAST(i AS DOUBLE) AS v FROM my.probe"),
        ("CAST a string to a date", "SELECT id FROM my.probe WHERE d = CAST('2026-03-01' AS DATE)"),
        ("IS NOT DISTINCT FROM", "SELECT id FROM my.probe WHERE s IS NOT DISTINCT FROM t"),
        ("EXTRACT", "SELECT id, EXTRACT(YEAR FROM d) AS y, EXTRACT(MONTH FROM ts) AS m FROM my.probe"),
        ("a date plus an interval", "SELECT id FROM my.probe WHERE d + INTERVAL '1' DAY = DATE '2026-03-02'"),
        ("a timestamp literal with micros", "SELECT id FROM my.probe WHERE ts > TIMESTAMP '2026-01-01 00:00:00.000001'"),
        ("FLOOR of a timestamp", "SELECT id, FLOOR(ts TO HOUR) AS h FROM my.probe"),
        ("LIMIT and OFFSET", "SELECT id FROM my.probe ORDER BY id LIMIT 3 OFFSET 2"),
        ("FULL JOIN", "SELECT a.id, b.id AS bid FROM my.probe a FULL JOIN my.probe b ON a.i = b.i + 100"),
        ("a window", "SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS r FROM my.probe"),
        ("COUNT DISTINCT", "SELECT COUNT(DISTINCT s) AS n FROM my.probe"),
        ("CASE", "SELECT id, CASE WHEN i > 0 THEN 'pos' WHEN i < 0 THEN 'neg' ELSE 'zero' END AS c FROM my.probe"),
        ("COALESCE", "SELECT id, COALESCE(s, 'none') AS c FROM my.probe"),
        ("an empty string", "SELECT id FROM my.probe WHERE s = ''"),
        ("IN over strings", "SELECT id FROM my.probe WHERE s IN ('a', 'café', 'pad')"),
    ];

    /// <summary>
    /// The rows. <c>s</c> holds a backslash four ways, a percent sign, the two pads, a tab, an
    /// accent, an empty string and a NULL; <c>i</c> holds negatives for division and modulus.
    /// </summary>
    private static readonly string[] Seed =
    [
        "(1, 'a', 'b', 7, TRUE, '2026-03-01', '2026-01-01 00:00:00.000001', 1.500000)",
        "(2, 'C:\\\\temp', 'x', -7, FALSE, '2026-03-02', '2026-01-01 01:30:00.000000', -2.250000)",
        "(3, 'x\\\\', NULL, 6, TRUE, '2027-01-01', '2026-02-01 00:00:00.500000', 0.000001)",
        "(4, 'a%b', 'b', -6, NULL, '2026-03-01', NULL, 100.000000)",
        "(5, 'a\\\\%b', '', 8, FALSE, NULL, '2026-01-01 00:00:00.000000', NULL)",
        "(6, 'pad', 'pad', 105, TRUE, '2026-03-01', '2026-06-01 12:00:00.000000', 3.333333)",
        "(7, 'pad ', 'pad', 0, FALSE, '2026-03-01', '2026-06-01 12:00:00.000000', 0.000000)",
        "(8, CONCAT('pad', CHAR(9 USING utf8mb4)), NULL, 1, TRUE, '2026-03-01', NULL, 1.000000)",
        "(9, 'café', 'cafe', -1, TRUE, '2026-03-01', NULL, 2.000000)",
        "(10, '', NULL, 3, FALSE, '2026-03-01', NULL, 5.000000)",
        "(11, NULL, NULL, NULL, NULL, NULL, NULL, NULL)",
        "(12, 'a', 'a', 5, TRUE, '2026-03-01', NULL, 7.000000)",
    ];

    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var line in MySqlFixture.Lines)
        {
            cases.Add(line, "utf8mb4_0900_ai_ci");
            cases.Add(line, "utf8mb4_0900_bin");
            cases.Add(line, "utf8mb4_bin");
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_probes_run_against_mysql(string line, string collation)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = mysql.Fixture(line);
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);

        var ct = TestContext.Current.CancellationToken;
        var database = "chalk_probe_" + collation;
        var connectionString = server.CreateDatabase(database, "utf8mb4", collation);
        await SeedAsync(connectionString, collation, ct);

        // The server's default collation is asked under the claim it supports, Locale, so its
        // string predicates stay in ChalkQL; the two binary ones under Binary, so they are sent.
        var claim = collation == "utf8mb4_0900_ai_ci" ? StringCollation.Locale : StringCollation.Binary;
        var profile = MySqlConformanceKitTests.Profile(claim, equality: false, like: false);

        // What discovery makes of the table, for the report: a BOOLEAN is TINYINT(1) to MySQL, and
        // MySqlConnector reads one back as a bool by default.
        var discovered = new AdoSourceBuilder("my", MySqlConnectorFactory.Instance, connectionString, "my")
            .Dialect(profile)
            .DiscoverTables(database)
            .Build()
            .DescribeSchema().Tables.Single().Columns;

        // Registered by hand, so the probes are about what is sent rather than about discovery; and
        // the text read as strings, declared, because the measured strategy is kept per type name
        // for the whole process, and MySQL lets GetBytes read a `_bin` column and no other — so a
        // `_bin` table read first would leave every other VARCHAR unreadable.
        var builder = new AdoSourceBuilder("my", MySqlConnectorFactory.Instance, connectionString, "my")
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))
            .Provider(new AdoProviderTraits { Text = TextStrategy.String });
        builder.AddTable(
            Table,
            [
                new() { Name = "id", Type = ChalkType.Int64() },
                new() { Name = "s", Type = ChalkType.String(nullable: true) },
                new() { Name = "t", Type = ChalkType.String(nullable: true) },
                new() { Name = "i", Type = ChalkType.Int64(nullable: true) },
                new() { Name = "flag", Type = ChalkType.Bool(nullable: true) },
                new() { Name = "d", Type = ChalkType.Date(nullable: true) },
                new() { Name = "ts", Type = ChalkType.Timestamp(6, nullable: true) },
                new() { Name = "n", Type = ChalkType.Decimal(18, 6, nullable: true) },
            ],
            configure: t => t.UniqueKey("id"));
        var source = builder.Build();

        await using var pushing = await EngineAsync(ExecutionEngine.Vectorised, source);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, source);
        var catalog = new CatalogContext { ContextId = "mysql-probe", Schemas = [source.DescribeSchema()] };

        var text = new StringBuilder()
            .Append("server: ").Append(server.ServerVersion).Append('\n')
            .Append("table: CHARACTER SET utf8mb4 COLLATE ").Append(collation).Append('\n')
            .Append("claim: StringCollation.").Append(claim)
            .Append(claim == StringCollation.Binary
                ? " (string predicates, sorts and grouping are sent)\n"
                : " (string predicates, sorts and grouping stay in ChalkQL)\n")
            .Append("discovered: ")
            .Append(string.Join(", ", discovered.Select(c => $"{c.Name} {c.Type}")))
            .Append("\n\n");

        foreach (var (name, sql) in Probes)
        {
            text.Append(await ProbeAsync(name, sql, pushing, reference, catalog)).Append('\n');
        }

        var directory = new DirectoryInfo(Path.Combine(RepoLayout.Corpus.FullName, "conformance", "mysql"));
        directory.Create();
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, $"probes-{line}-{collation}.txt"), text.ToString(), ct);
    }

    private static async Task<string> ProbeAsync(
        string name, string sql, ChalkEngine pushing, ChalkEngine reference, CatalogContext catalog)
    {
        var line = new StringBuilder();
        PreparedQuery pushed;
        PreparedQuery kept;
        try
        {
            pushed = await pushing.PrepareAsync(sql, new PrepareOptions { Pushdown = PushdownLevel.Full });
            kept = await reference.PrepareAsync(sql, new PrepareOptions { Pushdown = PushdownLevel.None });
        }
        catch (Exception refused)
        {
            return $"NOT PLANNED  {name}: {Message(refused)}\n  {sql}\n";
        }

        var sent = PlanWalker.Rels(pushed.Plan.Root)
            .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
            .Select(r => r.RemoteQuery.QueryText)
            .ToList();

        IReadOnlyList<RecordBatch>? expected = null;
        IReadOnlyList<RecordBatch>? actual = null;
        try
        {
            expected = await RunAsync(reference, kept);
            string outcome;
            try
            {
                actual = await RunAsync(pushing, pushed);
                ResultComparer.AssertEquivalent(expected, actual, DifferentialRunner.ComparisonFor(pushed.Plan, catalog));
                outcome = "agree";
            }
            catch (Xunit.Sdk.XunitException differ)
            {
                outcome = "DIFFER: " + Message(differ) + "\n  ChalkQL: " + Rows(expected) + "\n  MySQL:   " + Rows(actual);
            }
            catch (Exception failed)
            {
                outcome = "FAILED: " + Message(failed);
            }

            line.Append(outcome.StartsWith("agree", StringComparison.Ordinal) ? "agree        " : string.Empty)
                .Append(name)
                .Append(outcome.StartsWith("agree", StringComparison.Ordinal) ? string.Empty : " — " + outcome)
                .Append('\n');
        }
        catch (Exception failed)
        {
            line.Append("REFERENCE FAILED  ").Append(name).Append(": ").Append(Message(failed)).Append('\n');
        }
        finally
        {
            if (expected is not null)
            {
                DifferentialRunner.Dispose(expected);
            }

            if (actual is not null)
            {
                DifferentialRunner.Dispose(actual);
            }
        }

        line.Append("  ").Append(sql).Append('\n');
        foreach (var query in sent)
        {
            line.Append("  sent: ").Append(query.ReplaceLineEndings(" ")).Append('\n');
        }

        if (sent.Count == 0)
        {
            line.Append("  (nothing sent but a scan)\n");
        }

        return line.ToString();
    }

    private static async Task<IReadOnlyList<RecordBatch>> RunAsync(ChalkEngine engine, PreparedQuery prepared)
    {
        await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>?)null);
        var batches = new List<RecordBatch>();
        await foreach (var batch in execution.Batches)
        {
            batches.Add(batch);
        }

        return batches;
    }

    private static string Rows(IReadOnlyList<RecordBatch>? batches)
    {
        if (batches is null)
        {
            return "(none)";
        }

        var rows = batches.SelectMany(BatchReader.ToRows)
            .Select(r => "(" + string.Join(", ", r.Select(v => v switch
            {
                null => "NULL",
                string s => "'" + s.Replace("\t", "\\t", StringComparison.Ordinal) + "'",
                _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
            })) + ")")
            .ToList();
        var text = string.Join(" ", rows.Take(16));
        return rows.Count > 16 ? text + $" … {rows.Count} rows" : text;
    }

    private static string Message(Exception failure)
    {
        var text = new StringBuilder();
        for (var e = failure; e is not null; e = e.InnerException)
        {
            text.Append(text.Length > 0 ? " ← " : string.Empty).Append(e.GetType().Name).Append(": ")
                .Append(e.Message.ReplaceLineEndings(" "));
        }

        return text.Length > 900 ? text.ToString(0, 900) + "…" : text.ToString();
    }

    private static async Task SeedAsync(string connectionString, string collation, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        foreach (var sql in new[]
        {
            $"DROP TABLE IF EXISTS `{Table}`",
            $"CREATE TABLE `{Table}` (`id` BIGINT NOT NULL PRIMARY KEY, `s` VARCHAR(64) NULL, `t` VARCHAR(64) NULL, "
                + "`i` BIGINT NULL, `flag` BOOLEAN NULL, `d` DATE NULL, `ts` DATETIME(6) NULL, `n` DECIMAL(18,6) NULL) "
                + $"CHARACTER SET utf8mb4 COLLATE {collation}",
            $"INSERT INTO `{Table}` VALUES " + string.Join(", ", Seed),
        })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task<ChalkEngine> EngineAsync(ExecutionEngine engine, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "mysql-probe",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = engine, BatchSize = 4096 },
        });
}
