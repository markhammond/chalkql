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
using Field = Apache.Arrow.Field;
using Schema = Apache.Arrow.Schema;

namespace Chalk.Integration.Tests;

/// <summary>
/// The corpus with MySQL as the database: every table of the corpus fixture loaded into a MySQL
/// database, and that source put first in the catalog, where an unqualified name resolves. The
/// families that read the fixture by unqualified name therefore read MySQL, and the pushdown family
/// has its <c>duck.</c> and <c>sqlite.</c> rewritten to <c>my.</c>.
/// </summary>
/// <remarks>
/// <para>
/// Two comparisons per query. <b>Pushdown:</b> the vectorised engine at <c>FULL</c> against the
/// reference executor at <c>NONE</c>, both over MySQL, so the only difference is what was sent to
/// MySQL to evaluate. <b>Data:</b> the reference executor over MySQL against the same over the
/// in-process fixture, so a value read back differently from the copy is seen too.
/// </para>
/// <para>
/// A measurement, not yet a gate: every outcome is written to
/// <c>corpus/conformance/mysql/corpus-&lt;line&gt;-&lt;collation&gt;.txt</c>, with the SQL MySQL was
/// sent for every query that did not agree.
/// </para>
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class MySqlCorpusTests(SharedSidecar sidecar, SharedMySql mysql)
{
    /// <summary>The source id, and the schema the pushdown family's queries are rewritten to.</summary>
    private const string SourceId = "my";

    private static RemoteFixture Fixture => RemoteFixture.Shared;

    /// <summary>
    /// The two tables a host is likeliest to have: the server's default collation under the
    /// claim it honestly supports, and the one binary collation under the claim that pushes the
    /// most.
    /// </summary>
    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var line in MySqlFixture.Lines)
        {
            cases.Add(line, "utf8mb4_0900_ai_ci");
            cases.Add(line, "utf8mb4_0900_bin");
        }

        return cases;
    }

    private static DialectProfileDescriptor ProfileFor(string collation) => collation == "utf8mb4_0900_bin"
        ? MySqlConformanceKitTests.Profile(StringCollation.Binary, equality: false, like: false)
        : MySqlConformanceKitTests.Profile(StringCollation.Locale, equality: false, like: false);

    /// <summary>The families, each read the way its own differential class reads it.</summary>
    private static IEnumerable<(string Family, CorpusQuery Query)> Corpus()
    {
        foreach (var (family, queries) in new (string, IReadOnlyList<CorpusQuery>)[]
        {
            ("m1", CorpusQueries.Load()),
            ("m2", CorpusQueries.LoadM2()),
            ("m3", CorpusQueries.LoadM3()),
            ("m4", CorpusQueries.LoadM4()),
            ("m5", CorpusQueries.LoadM5()),
            ("m6", CorpusQueries.LoadM6()),
            ("edge", CorpusQueries.LoadEdge()),
            ("m7", CorpusQueries.LoadM7()),
        })
        {
            foreach (var query in queries)
            {
                yield return (family, family == "m7" ? Rewrite(query) : query);
            }
        }
    }

    /// <summary>
    /// Explicit: the four cases take about sixteen minutes, which the kit and the probes do not.
    /// Run it with <c>dotnet test --filter MySqlCorpusTests -- xUnit.Explicit=on</c>.
    /// </summary>
    [Theory(Explicit = true)]
    [MemberData(nameof(Cases))]
    public async Task The_corpus_runs_against_mysql(string line, string collation)
    {
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = mysql.Fixture(line);
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);

        var profile = ProfileFor(collation);
        var database = "chalk_corpus_" + collation;
        var connectionString = server.CreateDatabase(database, "utf8mb4", collation);
        var source = Fixture.AttachMySql(
            SourceId, $"{line}/{collation}", profile, connectionString, s => new MySqlConnection(s));

        ISourceRuntime[] sources = [source, Fixture.Poco.Source];
        var catalog = new CatalogContext
        {
            ContextId = CorpusFixture.ContextId,
            Epoch = CorpusFixture.Epoch,
            Schemas = [source.DescribeSchema(), Fixture.Poco.Source.DescribeSchema()],
        };

        await using var vectorised = await CreateEngineAsync(ExecutionEngine.Vectorised, sources);
        await using var reference = await CreateEngineAsync(ExecutionEngine.Reference, sources);
        await using var inProcess = await CreateEngineAsync(ExecutionEngine.Reference, Fixture.Poco.Sources);

        // CHALK_MYSQL_CORPUS_ONLY narrows a run to the queries whose names contain it, for a
        // reproduction; the report then carries each failure's stack.
        var only = Environment.GetEnvironmentVariable("CHALK_MYSQL_CORPUS_ONLY");
        var outcomes = new List<Outcome>();
        foreach (var (family, query) in Corpus())
        {
            if (only is { Length: > 0 } && !query.Name.Contains(only, StringComparison.Ordinal))
            {
                continue;
            }

            outcomes.Add(await RunAsync(family, query, vectorised, reference, inProcess, catalog));
        }

        await WriteReportAsync(line, collation, server, profile, outcomes);
    }

    private sealed record Outcome(
        string Family, string Name, string Pushdown, string Data, string? Detail, IReadOnlyList<string> Sent);

    private static async Task<Outcome> RunAsync(
        string family,
        CorpusQuery query,
        ChalkEngine vectorised,
        ChalkEngine reference,
        ChalkEngine inProcess,
        CatalogContext catalog)
    {
        PreparedQuery actualPrepared;
        PreparedQuery expectedPrepared;
        try
        {
            actualPrepared = await vectorised.PrepareAsync(query.Sql, query.PrepareOptions(PushdownLevel.Full));
            expectedPrepared = await reference.PrepareAsync(query.Sql, query.PrepareOptions(PushdownLevel.None));
        }
        catch (Exception refused)
        {
            return new Outcome(family, query.Name, "not planned", "-", First(refused), []);
        }

        var sent = Sent(actualPrepared.Plan);
        IReadOnlyList<RecordBatch> expected;
        try
        {
            (expected, _) = await DifferentialRunner.RunAsync(reference, expectedPrepared, query);
        }
        catch (Exception failed)
        {
            return new Outcome(family, query.Name, "-", "failed reading", First(failed), sent);
        }

        try
        {
            var pushdown = "agree";
            string? detail = null;
            try
            {
                var (actual, _, plan) = await DifferentialRunner.RunWithPlanAsync(vectorised, actualPrepared, query);
                try
                {
                    if (query.Comparison == ResultComparisonMode.TopKUnderTies)
                    {
                        pushdown = "not compared (a LIMIT inside a tie)";
                    }
                    else
                    {
                        ResultComparer.AssertEquivalent(expected, actual, DifferentialRunner.ComparisonFor(plan, catalog));
                    }
                }
                catch (Xunit.Sdk.XunitException differ)
                {
                    pushdown = "DIFFER";
                    detail = First(differ);
                }
                finally
                {
                    DifferentialRunner.Dispose(actual);
                }
            }
            catch (Exception failed)
            {
                pushdown = "FAILED";
                detail = First(failed);
                if (Environment.GetEnvironmentVariable("CHALK_MYSQL_CORPUS_ONLY") is { Length: > 0 })
                {
                    detail += "\n" + failed;
                }
            }

            var data = family == "m7" || query.Comparison == ResultComparisonMode.TopKUnderTies
                ? "-"
                : await CompareWithInProcessAsync(query, expected, expectedPrepared, inProcess, catalog);
            if (data.StartsWith("DIFFER", StringComparison.Ordinal) && detail is null)
            {
                detail = data["DIFFER".Length..].Trim();
                data = "DIFFER";
            }

            return new Outcome(family, query.Name, pushdown, data, detail, sent);
        }
        finally
        {
            DifferentialRunner.Dispose(expected);
        }
    }

    /// <summary>The reference executor's answer over MySQL against the same over the fixture itself.</summary>
    private static async Task<string> CompareWithInProcessAsync(
        CorpusQuery query,
        IReadOnlyList<RecordBatch> overMySql,
        PreparedQuery overMySqlPrepared,
        ChalkEngine inProcess,
        CatalogContext catalog)
    {
        try
        {
            var prepared = await inProcess.PrepareAsync(query.Sql, query.PrepareOptions(PushdownLevel.None));
            var (copy, _, _) = await DifferentialRunner.RunWithPlanAsync(inProcess, prepared, query);
            var rows = AlignTimestamps(copy, overMySql);
            try
            {
                // The rows over MySQL are the ones whose order is checked, so the order is the one
                // their own plan promises. The fixture's tables declare orders the MySQL copies do
                // not: its plan can promise ties broken by a declared order, which MySQL's need not.
                ResultComparer.AssertEquivalent(rows, overMySql, DifferentialRunner.ComparisonFor(overMySqlPrepared.Plan, catalog));
                return "agree";
            }
            catch (Xunit.Sdk.XunitException differ)
            {
                return "DIFFER " + First(differ);
            }
            finally
            {
                DifferentialRunner.Dispose(rows);
            }
        }
        catch (Exception failed)
        {
            return "in-process failed: " + First(failed);
        }
    }

    /// <summary>
    /// The fixture's answer with each nanosecond timestamp column in microseconds where MySQL's has
    /// microseconds and every value is whole microseconds — <c>DATETIME(6)</c> holds six digits, so
    /// that difference is the column type's and not a disagreement. A value with a nanosecond part
    /// is left as it is, and the comparison then says so.
    /// </summary>
    private static IReadOnlyList<RecordBatch> AlignTimestamps(
        IReadOnlyList<RecordBatch> batches, IReadOnlyList<RecordBatch> target)
    {
        var schema = target.FirstOrDefault()?.Schema;
        if (schema is null || batches.Count == 0)
        {
            return batches;
        }

        var aligned = new List<RecordBatch>(batches.Count);
        foreach (var batch in batches)
        {
            var changed = false;
            var fields = new List<Field>(batch.ColumnCount);
            var columns = new List<IArrowArray>(batch.ColumnCount);
            for (var c = 0; c < batch.ColumnCount; c++)
            {
                var field = batch.Schema.GetFieldByIndex(c);
                var column = batch.Column(c);
                if (c < schema.FieldsList.Count
                    && column is TimestampArray stamps
                    && field.DataType is Apache.Arrow.Types.TimestampType { Unit: Apache.Arrow.Types.TimeUnit.Nanosecond } nanos
                    && schema.GetFieldByIndex(c).DataType is Apache.Arrow.Types.TimestampType { Unit: Apache.Arrow.Types.TimeUnit.Microsecond }
                    && Microseconds(stamps, nanos.Timezone) is { } micros)
                {
                    fields.Add(new Field(field.Name, micros.Data.DataType, field.IsNullable, field.Metadata));
                    columns.Add(micros);
                    changed = true;
                    continue;
                }

                fields.Add(field);
                columns.Add(column);
            }

            aligned.Add(changed ? new RecordBatch(new Schema(fields, batch.Schema.Metadata), columns, batch.Length) : batch);
        }

        return aligned;
    }

    private static TimestampArray? Microseconds(TimestampArray nanos, string? timezone)
    {
        var builder = new TimestampArray.Builder(
            new Apache.Arrow.Types.TimestampType(Apache.Arrow.Types.TimeUnit.Microsecond, timezone));
        for (var i = 0; i < nanos.Length; i++)
        {
            if (nanos.GetValue(i) is not { } value)
            {
                builder.AppendNull();
                continue;
            }

            if (value % 1000 != 0)
            {
                return null;
            }

            builder.Append(DateTimeOffset.UnixEpoch.AddTicks(value / 100));
        }

        return builder.Build();
    }

    private static IReadOnlyList<string> Sent(Plan plan)
    {
        var sent = new List<string>();
        foreach (var rel in PlanWalker.Rels(plan.Root))
        {
            if (rel.KindCase == Rel.KindOneofCase.RemoteQuery && rel.RemoteQuery.SourceId == SourceId)
            {
                sent.Add(rel.RemoteQuery.QueryText);
            }
        }

        return sent;
    }

    private static string First(Exception failure)
    {
        var text = new StringBuilder();
        for (var e = failure; e is not null; e = e.InnerException)
        {
            text.Append(text.Length > 0 ? " ← " : string.Empty).Append(e.GetType().Name).Append(": ")
                .Append(e.Message.ReplaceLineEndings(" "));
        }

        return text.Length > 1500 ? text.ToString(0, 1500) + "…" : text.ToString();
    }

    private static async Task WriteReportAsync(
        string line, string collation, MySqlFixture server, DialectProfileDescriptor profile, List<Outcome> outcomes)
    {
        var text = new StringBuilder()
            .Append("Chalk corpus over MySQL\n")
            .Append("server: ").Append(server.ServerVersion).Append('\n')
            .Append("tables: CHARACTER SET utf8mb4 COLLATE ").Append(collation).Append('\n')
            .Append("profile: dialect mysql, StringCollation.").Append(profile.StringCollation)
            .Append(", NULLs ").Append(profile.DefaultNullCollation).Append(", no NULLS FIRST/LAST\n")
            .Append("not loaded (no MySQL type for a column): ").Append(string.Join(", ", Fixture.MySqlLeftOut)).Append("\n\n");

        foreach (var group in outcomes.GroupBy(o => o.Family))
        {
            text.Append(group.Key).Append(": ").Append(group.Count()).Append(" queries; pushdown ")
                .Append(Tally(group.Select(o => o.Pushdown))).Append("; data ")
                .Append(Tally(group.Select(o => o.Data))).Append('\n');
        }

        text.Append('\n');
        foreach (var outcome in outcomes.Where(o => o.Pushdown != "agree" || o.Data is not ("agree" or "-")))
        {
            text.Append("== ").Append(outcome.Family).Append('/').Append(outcome.Name)
                .Append(": pushdown ").Append(outcome.Pushdown).Append(", data ").Append(outcome.Data).Append('\n');
            if (outcome.Detail is not null)
            {
                text.Append("   ").Append(outcome.Detail).Append('\n');
            }

            foreach (var sql in outcome.Sent)
            {
                text.Append("   sent: ").Append(sql.ReplaceLineEndings(" ")).Append('\n');
            }
        }

        var directory = new DirectoryInfo(Path.Combine(RepoLayout.Corpus.FullName, "conformance", "mysql"));
        directory.Create();
        var suffix = Environment.GetEnvironmentVariable("CHALK_MYSQL_CORPUS_ONLY") is { Length: > 0 } ? ".only" : string.Empty;
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, $"corpus-{line}-{collation}{suffix}.txt"), text.ToString());
    }

    private static string Tally(IEnumerable<string> values) =>
        string.Join(", ", values.GroupBy(v => v).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"));

    private static CorpusQuery Rewrite(CorpusQuery query) => new()
    {
        Name = query.Name,
        Milestone = query.Milestone,
        Sql = Rewrite(query.Sql),
        PlannerSql = Rewrite(query.PlannerSql),
        Expectations = query.Expectations,
        Comparison = query.Comparison,
        Conformance = query.Conformance,
        Libraries = query.Libraries,
        JoinPolicy = query.JoinPolicy,
    };

    private static string Rewrite(string sql) => sql
        .Replace("duck.", SourceId + ".", StringComparison.Ordinal)
        .Replace("sqlite.", SourceId + ".", StringComparison.Ordinal);

    private async Task<ChalkEngine> CreateEngineAsync(ExecutionEngine engine, IReadOnlyList<ISourceRuntime> sources) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = CorpusFixture.ContextId,
            Functions = CorpusFunctions.Register,
            Sources = sources,
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = engine, BatchSize = 4096 },
        });
}
