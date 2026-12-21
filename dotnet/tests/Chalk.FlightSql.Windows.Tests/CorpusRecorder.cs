using System.Data.Odbc;
using System.Text.Json;
using Chalk.Tests.Shared;
using static Chalk.FlightSql.Windows.Tests.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>
/// Records the rows of each statement Power Query was recorded sending (design 92 §7.2, §7.3): run through
/// the ODBC driver, written beside the statement as <c>.rows.json</c>, so that every other run replays the
/// statement through the endpoint and compares its rows.
/// </summary>
/// <remarks>Runs only when the recorder script asks, with <c>CHALK_FLIGHTSQL_RECORD=1</c>.</remarks>
public sealed class CorpusRecorder
{
    [Fact]
    public void Record_the_rows_of_each_recorded_statement()
    {
        var connectionString = ConnectionString;
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CHALK_FLIGHTSQL_RECORD") == "1", "Recording runs only from scripts/flightsql-windows/record-excel-corpus.ps1.");
        var corpus = Path.Combine(Repository(), "corpus", "excel");
        using var connection = Open(connectionString);
        var recorded = 0;
        foreach (var file in Directory.EnumerateFiles(corpus, "*.sql", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            using var command = new OdbcCommand(File.ReadAllText(file), connection);
            using var reader = command.ExecuteReader();
            var schema = reader.GetSchemaTable()!;
            var kinds = Enumerable.Range(0, reader.FieldCount)
                .Select(i => KindOf(reader.GetFieldType(i), (OdbcType)(int)schema.Rows[i]["ProviderType"]))
                .ToArray();
            var rows = new List<string?[]>();
            while (reader.Read())
            {
                rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => CanonicalCells.Of(reader.IsDBNull(i) ? null : reader.GetValue(i), kinds[i]))]);
            }

            File.WriteAllText(
                Path.ChangeExtension(file, ".rows.json"),
                JsonSerializer.Serialize(new Recording { Columns = [.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)], Rows = rows }, Indented));
            recorded++;
        }

        TestContext.Current.SendDiagnosticMessage($"recorded the rows of {recorded} statements");
    }

    private static CanonicalCells.Kind KindOf(Type type, OdbcType odbc) => odbc switch
    {
        OdbcType.Date => CanonicalCells.Kind.Date,
        OdbcType.Time => CanonicalCells.Kind.Time,
        OdbcType.DateTime or OdbcType.SmallDateTime or OdbcType.Timestamp => CanonicalCells.Kind.Timestamp,
        _ when type == typeof(decimal) => CanonicalCells.Kind.Decimal,
        _ when type == typeof(double) || type == typeof(float) => CanonicalCells.Kind.Floating,
        _ when type == typeof(bool) => CanonicalCells.Kind.Boolean,
        _ when type == typeof(byte[]) => CanonicalCells.Kind.Binary,
        _ when type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(int) || type == typeof(long) => CanonicalCells.Kind.Integer,
        _ => CanonicalCells.Kind.Text,
    };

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

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>A statement's rows as the driver read them, each cell in its canonical text.</summary>
    public sealed class Recording
    {
        public required IReadOnlyList<string> Columns { get; init; }

        public required IReadOnlyList<string?[]> Rows { get; init; }
    }
}
