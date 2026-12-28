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
/// <remarks>
/// Power Query also sends statements to find out what a server takes: the row-limit clause it was told to
/// write, above all. One the endpoint refuses is recorded as refused, in <c>.refused.json</c>, with the
/// SQLSTATE the driver gave, and every other run checks that the endpoint still refuses it.
/// </remarks>
/// <remarks>Runs only when the recorder script asks, with <c>CHALK_FLIGHTSQL_RECORD=1</c>.</remarks>
public sealed class CorpusRecorder
{
    [Fact]
    public void Record_the_rows_of_each_recorded_statement()
    {
        var connectionString = ConnectionString;
        Assert.SkipUnless(IsRecording, "Recording runs only from scripts/flightsql-windows/record-excel-corpus.ps1.");
        var corpus = Path.Combine(Repository(), "corpus", "excel");
        using var connection = Open(connectionString);
        var recorded = 0;
        var refused = 0;
        foreach (var file in Directory.EnumerateFiles(corpus, "*.sql", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            using var command = new OdbcCommand(File.ReadAllText(file), connection);
            OdbcDataReader reader;
            try
            {
                reader = command.ExecuteReader();
            }
            catch (OdbcException failure)
            {
                // The statement's own refusal. The message is the parser's, and changes with it: only the
                // SQLSTATE is kept.
                File.WriteAllText(
                    Path.ChangeExtension(file, ".refused.json"),
                    JsonSerializer.Serialize(new Refusal { SqlStates = [.. failure.Errors.Cast<OdbcError>().Select(e => e.SQLState)] }, Indented));
                TestContext.Current.SendDiagnosticMessage($"{Path.GetRelativePath(corpus, file)} is refused: {failure.Message.Split('\n')[0]}");
                refused++;
                continue;
            }

            using var open = reader;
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

        TestContext.Current.SendDiagnosticMessage($"recorded the rows of {recorded} statements, and {refused} as refused");
        Assert.True(recorded > 0, "No recorded statement ran: every one was refused.");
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

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>A statement the endpoint refused: the SQLSTATE of each error the driver gave.</summary>
    public sealed class Refusal
    {
        public required IReadOnlyList<string> SqlStates { get; init; }
    }

    /// <summary>A statement's rows as the driver read them, each cell in its canonical text.</summary>
    public sealed class Recording
    {
        public required IReadOnlyList<string> Columns { get; init; }

        public required IReadOnlyList<string?[]> Rows { get; init; }
    }
}
