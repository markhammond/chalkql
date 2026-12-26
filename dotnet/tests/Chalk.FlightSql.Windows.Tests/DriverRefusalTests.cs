namespace Chalk.FlightSql.Windows.Tests;

/// <summary>
/// The recordings' steady form, checked on every machine: what changes between runs is written as a mark,
/// and nothing else of the driver's message is touched.
/// </summary>
public sealed class DriverRefusalTests
{
    [Fact]
    public void Times_peers_and_correlation_ids_are_written_as_marks()
    {
        const string message = "[Apache Arrow][Flight SQL] (100) Flight returned unauthenticated error, with message: The user name or "
            + "connection key was not accepted. gRPC client debug context: UNKNOWN:Error received from peer ipv4:127.0.0.1:5443 "
            + "{created_time:\"2026-12-22T10:31:07.123456789+00:00\", grpc_status:16} id 0f8fad5b-d9cb-469f-a165-70867728950e";

        Assert.Equal(
            "[Apache Arrow][Flight SQL] (100) Flight returned unauthenticated error, with message: The user name or "
            + "connection key was not accepted. gRPC client debug context: UNKNOWN:Error received from peer ipv4:{peer} "
            + "{created_time:\"{time}\", grpc_status:16} id {id}",
            DriverRefusal.Steady(message));
    }

    /// <summary>A recording is written once, the same refusal then matches it, and another refusal does not.</summary>
    [Fact]
    public void A_recording_is_written_then_compared()
    {
        var folder = Directory.CreateTempSubdirectory("chalk-refusals-").FullName;
        try
        {
            var recorded = Path.Combine(folder, "refusals", "key-not-accepted.json");
            var refusal = new DriverRefusal([new DriverError("28000", 100, "The user name or connection key was not accepted.")]);

            refusal.Matches(recorded, record: true);
            refusal.Matches(recorded, record: false);
            var other = new DriverRefusal([new DriverError("HY000", 100, "The user name or connection key was not accepted.")]);
            var differs = Assert.ThrowsAny<Exception>(() => other.Matches(recorded, record: false));

            Assert.Contains("\"sqlState\": \"28000\"", File.ReadAllText(recorded), StringComparison.Ordinal);
            Assert.Contains("HY000", differs.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>With no recording, the comparison is skipped, rather than passed, and says why.</summary>
    [Fact]
    public void With_no_recording_the_comparison_says_so()
    {
        var absent = Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}", "no-live-sign-in.json");

        var why = DriverRefusal.NotRecordedYet(absent);

        Assert.NotNull(why);
        Assert.Contains("not recorded yet", why, StringComparison.Ordinal);
        Assert.Contains("corpus/excel/refusals/no-live-sign-in.json", why, StringComparison.Ordinal);
        Assert.Null(DriverRefusal.NotRecordedYet(typeof(DriverRefusalTests).Assembly.Location));
    }

    [Theory]
    [InlineData("from peer ipv6:[::1]:5443 now", "from peer ipv6:{peer} now")]
    [InlineData("from peer ipv6:%5B::1%5D:5443 now", "from peer ipv6:{peer} now")]
    [InlineData("at 2026-12-22 10:31:07Z", "at {time}")]
    [InlineData("  two\r\n  lines  ", "two lines")]
    [InlineData("Sign in at https://localhost:5443/sign-in, then refresh.", "Sign in at https://localhost:5443/sign-in, then refresh.")]
    public void Only_what_changes_between_runs_is_marked(string message, string steady) =>
        Assert.Equal(steady, DriverRefusal.Steady(message));
}
