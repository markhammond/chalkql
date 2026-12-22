using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Flight.Sql.Client;
using Apache.Arrow.Types;
using Chalk.Tests.Shared;
using Microsoft.AspNetCore.Builder;

namespace Chalk.Sample.FlightSql.Tests;

/// <summary>
/// Replays the Excel corpus (design 92 §7.2): each statement Power Query was recorded sending, on Windows,
/// through Apache's ODBC driver, is run here through the endpoint, over the sample host's catalog as its
/// first person sees it, and its rows are compared with the rows the driver read. Any OS, every run.
/// </summary>
/// <remarks>
/// Until the Windows job has recorded a corpus there is nothing to replay, and the test says so and is
/// skipped. No statement is written by hand and called a recording: the replayer's own test below builds a
/// corpus of its own at run time, in a temporary folder, from what the endpoint itself returns.
/// </remarks>
public sealed class ExcelCorpusReplayTests(SampleFixture fixture) : IClassFixture<SampleFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_recorded_statement_returns_the_rows_the_ODBC_driver_read()
    {
        var corpus = Path.Combine(Repository(), "corpus", "excel");
        var statements = Directory.Exists(corpus) ? Directory.GetFiles(corpus, "*.sql", SearchOption.AllDirectories) : [];
        Assert.SkipWhen(
            statements.Length == 0,
            "No Excel corpus is recorded yet: the flight-sql-windows job records one on its first run, and a maintainer "
            + "commits it (corpus/excel/README.md). Until then there is nothing to replay.");

        await using var app = await fixture.StartAsync();
        var differences = await ReplayAsync(app, corpus);

        Assert.True(differences.Count == 0, string.Join("\n\n", differences));
    }

    /// <summary>
    /// The replayer itself: a corpus it makes from the endpoint's own answers replays clean, and one row changed
    /// is a difference it names. Built in a temporary folder, at run time, and never kept.
    /// </summary>
    [Fact]
    public async Task The_replayer_finds_a_changed_row()
    {
        await using var app = await fixture.StartAsync();
        var folder = Directory.CreateTempSubdirectory("chalk-replay-").FullName;
        try
        {
            var statement = Path.Combine(folder, "self", "01.sql");
            Directory.CreateDirectory(Path.GetDirectoryName(statement)!);
            await File.WriteAllTextAsync(statement, "SELECT Id, Symbol, Price, Day FROM trades WHERE Id <= 6", Ct);
            var bearer = await SampleHarness.ConnectAsync(app, "u-alice", "alice@example.com");
            var (columns, rows) = await RunAsync(app, bearer, await File.ReadAllTextAsync(statement, Ct));
            await File.WriteAllTextAsync(Path.ChangeExtension(statement, ".rows.json"), JsonSerializer.Serialize(new Recording { Columns = columns, Rows = rows }), Ct);

            Assert.Empty(await ReplayAsync(app, folder));

            rows[0][1] = "XXX";
            await File.WriteAllTextAsync(Path.ChangeExtension(statement, ".rows.json"), JsonSerializer.Serialize(new Recording { Columns = columns, Rows = rows }), Ct);
            var difference = Assert.Single(await ReplayAsync(app, folder));
            Assert.Contains("XXX", difference, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A statement recorded as refused replays clean while the endpoint refuses it, and is a difference the
    /// replayer names once the endpoint runs it.
    /// </summary>
    [Fact]
    public async Task The_replayer_holds_a_refused_statement_to_its_refusal()
    {
        await using var app = await fixture.StartAsync();
        var folder = Directory.CreateTempSubdirectory("chalk-replay-").FullName;
        try
        {
            var refused = Path.Combine(folder, "self", "01.sql");
            Directory.CreateDirectory(Path.GetDirectoryName(refused)!);
            await File.WriteAllTextAsync(refused, "select top 5 \"Id\" from \"main\".\"trades\" order by \"Id\"", Ct);
            await File.WriteAllTextAsync(Path.ChangeExtension(refused, ".refused.json"), """{ "SqlStates": ["HY000"] }""", Ct);

            Assert.Empty(await ReplayAsync(app, folder));

            await File.WriteAllTextAsync(refused, "SELECT Id FROM trades WHERE Id <= 6", Ct);
            var difference = Assert.Single(await ReplayAsync(app, folder));
            Assert.Contains("recorded as refused", difference, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ------------------------------------------------------------------

    private static async Task<List<string>> ReplayAsync(WebApplication app, string corpus)
    {
        var bearer = await SampleHarness.ConnectAsync(app, "u-alice", "alice@example.com");
        var differences = new List<string>();
        foreach (var statement in Directory.GetFiles(corpus, "*.sql", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var recordedFile = Path.ChangeExtension(statement, ".rows.json");
            if (File.Exists(Path.ChangeExtension(statement, ".refused.json")))
            {
                // A statement Power Query sent to find out what the server takes, and the endpoint refused.
                try
                {
                    await RunAsync(app, bearer, await File.ReadAllTextAsync(statement, Ct));
                    differences.Add($"{statement}: recorded as refused, and the endpoint now runs it: record the corpus again");
                }
                catch (Exception failure) when (IsRefusal(failure))
                {
                }

                continue;
            }

            if (!File.Exists(recordedFile))
            {
                differences.Add($"{statement}: no rows were recorded for it");
                continue;
            }

            var recorded = JsonSerializer.Deserialize<Recording>(await File.ReadAllTextAsync(recordedFile, Ct))!;
            List<string?[]> replayed;
            try
            {
                (_, replayed) = await RunAsync(app, bearer, await File.ReadAllTextAsync(statement, Ct));
            }
            catch (Exception failure)
            {
                differences.Add($"{statement}: the endpoint refused it: {failure.Message}");
                continue;
            }

            var expected = recorded.Rows.Select(Line).Order(StringComparer.Ordinal).ToList();
            var actual = replayed.Select(Line).Order(StringComparer.Ordinal).ToList();
            if (!expected.SequenceEqual(actual))
            {
                differences.Add(
                    $"{statement}: rows differ\n  recorded only: {string.Join("; ", expected.Except(actual).Take(5))}\n  replayed only: {string.Join("; ", actual.Except(expected).Take(5))}");
            }
        }

        return differences;
    }

    private static async Task<(List<string> Columns, List<string?[]> Rows)> RunAsync(WebApplication app, string bearer, string sql)
    {
        var client = new FlightSqlClient(SampleHarness.Flight(app, bearer));
        var info = await client.ExecuteAsync(sql, cancellationToken: Ct);
        var columns = info.Schema.FieldsList.Select(f => f.Name).ToList();
        var rows = new List<string?[]>();
        await foreach (var batch in client.DoGetAsync(info.Endpoints[0].Ticket, cancellationToken: Ct))
        {
            for (var row = 0; row < batch.Length; row++)
            {
                rows.Add([.. Enumerable.Range(0, batch.ColumnCount).Select(c => Cell(batch.Column(c), row))]);
            }
        }

        return (columns, rows);
    }

    /// <summary>One Arrow cell in the canonical text the ODBC recorder writes for the type the driver reads it as.</summary>
    private static string? Cell(IArrowArray array, int row)
    {
        if (array.IsNull(row))
        {
            return null;
        }

        return array switch
        {
            Int8Array a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Integer),
            Int16Array a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Integer),
            Int32Array a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Integer),
            Int64Array a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Integer),
            Decimal128Array a => CanonicalCells.Of(decimal.Parse(a.GetString(row)!, System.Globalization.CultureInfo.InvariantCulture), CanonicalCells.Kind.Decimal),
            FloatArray a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Floating),
            DoubleArray a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Floating),
            BooleanArray a => CanonicalCells.Of(a.GetValue(row), CanonicalCells.Kind.Boolean),
            StringArray a => a.GetString(row),
            Date32Array a => CanonicalCells.Of(a.GetDateOnly(row), CanonicalCells.Kind.Date),
            Time64Array a => CanonicalCells.Of(a.GetTime(row), CanonicalCells.Kind.Time),
            // The driver reads a timestamp's value as wall-clock time, its zone ignored.
            TimestampArray a => CanonicalCells.Of(DateTime.SpecifyKind(a.GetTimestamp(row)!.Value.UtcDateTime, DateTimeKind.Unspecified), CanonicalCells.Kind.Timestamp),
            BinaryArray a => CanonicalCells.Of(a.GetBytes(row).ToArray(), CanonicalCells.Kind.Binary),
            _ => throw new NotSupportedException($"the replay reads no {array.Data.DataType.Name} column: the endpoint sends it as text"),
        };
    }

    private static string Line(string?[] row) => string.Join(" | ", row.Select(c => c ?? "NULL"));

    /// <summary>Whether a call failed with the endpoint's own status, which the client may wrap in an exception of its own.</summary>
    private static bool IsRefusal(Exception failure)
    {
        for (Exception? e = failure; e is not null; e = e.InnerException)
        {
            if (e is Grpc.Core.RpcException)
            {
                return true;
            }
        }

        return false;
    }

    private static string Repository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "corpus")) && Directory.Exists(Path.Combine(directory.FullName, "dotnet")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("the repository root is not above the test's build output");
    }

    /// <summary>A statement's rows, each cell in its canonical text: the form the Windows job's recorder writes.</summary>
    public sealed class Recording
    {
        public required IReadOnlyList<string> Columns { get; init; }

        public required List<string?[]> Rows { get; init; }
    }
}
