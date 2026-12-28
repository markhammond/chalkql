using System.Data.Odbc;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Chalk.FlightSql.Windows.Tests.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>
/// What the ODBC driver reported for a refusal: each of its errors, with its SQLSTATE and its message, the
/// message with what changes from run to run (times, the peer's port, correlation ids) written as a mark.
/// </summary>
/// <remarks>
/// The job records these the first time it runs, into <c>corpus/excel/refusals</c>, and every later run
/// compares what it sees with them. Nothing here is written by hand: until a recording is committed, a test
/// that would compare says so and is skipped, once the rules that need no recording have held.
/// </remarks>
internal sealed partial record DriverRefusal(IReadOnlyList<DriverError> Errors)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The first error's SQLSTATE: the one the driver manager returns from the failed call.</summary>
    [JsonIgnore]
    public string SqlState => Errors.Count > 0 ? Errors[0].SqlState : string.Empty;

    /// <summary>The refusal <paramref name="refused"/> carries, once it is shown not to repeat <paramref name="key"/>.</summary>
    public static DriverRefusal Of(OdbcException refused, string key)
    {
        ReachedTheDriver(refused);
        Assert.DoesNotContain(key, refused.Message, StringComparison.Ordinal);
        Assert.All(refused.Errors.Cast<OdbcError>(), e =>
        {
            Assert.DoesNotContain(key, e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(key, e.Source ?? string.Empty, StringComparison.Ordinal);
        });
        TestContext.Current.SendDiagnosticMessage(
            $"the driver said: {string.Join(" | ", refused.Errors.Cast<OdbcError>().Select(e => $"[{e.SQLState}] ({e.NativeError}) {e.Message}"))}");
        return new DriverRefusal([.. refused.Errors.Cast<OdbcError>().Select(e => new DriverError(e.SQLState, e.NativeError, Steady(e.Message)))]);
    }

    /// <summary>
    /// Fails when the error is the ODBC driver manager's own, such as a data source it could not find: the
    /// driver was never reached, so nothing was refused by the server, and a test of a refusal would
    /// otherwise pass on it, or record it.
    /// </summary>
    public static void ReachedTheDriver(OdbcException refused)
    {
        var managers = refused.Errors.Cast<OdbcError>()
            .Where(e => e.Message.Contains("[ODBC Driver Manager]", StringComparison.Ordinal))
            .Select(e => $"[{e.SQLState}] {e.Message}")
            .ToList();
        Assert.True(
            managers.Count == 0,
            "The ODBC driver manager failed before the driver was reached, so the server refused nothing: " + string.Join(" | ", managers));
    }

    /// <summary>
    /// Compares this refusal with the one recorded as <paramref name="name"/>; records it when the job asks;
    /// and is skipped, saying so, while no recording has been committed.
    /// </summary>
    public void Matches(string name) =>
        Matches(Path.Combine(Repository(), "corpus", "excel", "refusals", name + ".json"), IsRecording);

    public override string ToString() => string.Join(" | ", Errors.Select(e => $"[{e.SqlState}] ({e.NativeError}) {e.Message}"));

    /// <summary>Compares this refusal with the recording at <paramref name="recorded"/>, or writes it there when <paramref name="record"/>.</summary>
    internal void Matches(string recorded, bool record)
    {
        var name = Path.GetFileNameWithoutExtension(recorded);
        var seen = JsonSerializer.Serialize(this, Indented);
        if (record)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(recorded)!);
            File.WriteAllText(recorded, seen + "\n");
            TestContext.Current.SendDiagnosticMessage($"recorded {name}: {seen}");
            return;
        }

        if (NotRecordedYet(recorded) is { } why)
        {
            Assert.Skip(why);
        }

        Assert.Equal(File.ReadAllText(recorded).TrimEnd(), seen.TrimEnd());
    }

    /// <summary>Why a comparison with <paramref name="recorded"/> is skipped, or null when it is there to compare with.</summary>
    internal static string? NotRecordedYet(string recorded) =>
        File.Exists(recorded)
            ? null
            : $"What the driver reports for this refusal is not recorded yet: the flight-sql-windows job records "
              + $"corpus/excel/refusals/{Path.GetFileName(recorded)} the first time it runs, and a maintainer commits it. "
              + "The rules that need no recording held.";

    /// <summary>A message with what differs between runs written as a mark, and its spaces collapsed.</summary>
    internal static string Steady(string message)
    {
        var text = Time().Replace(message, "{time}");
        text = Peer().Replace(text, "${family}:{peer}");
        text = Guid().Replace(text, "{id}");
        return Space().Replace(text, " ").Trim();
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:?\d{2})?")]
    private static partial Regex Time();

    [GeneratedRegex(@"(?<family>ipv4|ipv6):(\d{1,3}(\.\d{1,3}){3}|\[[^\]]*\]|%5B[^%]*%5D):\d+")]
    private static partial Regex Peer();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex Guid();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}

/// <summary>One of the errors the driver reported: its SQLSTATE, its native code, its steady message.</summary>
internal sealed record DriverError(string SqlState, int NativeError, string Message);
