using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Chalk.Client;
using Chalk.Sources.Poco;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Runs <c>Jdbc/JdbcProbe.java</c>, which makes the calls applications and tools make through Microsoft's
/// JDBC driver, against the endpoint on 127.0.0.1 and on a Unix socket, and writes down for each what came of it and what the
/// driver sent: how what the endpoint must answer is learnt, so that none of it is guessed.
/// </summary>
/// <remarks>
/// Runs only when <c>CHALK_JDBC_JAR</c> names the driver's jar, which is not in the repository (Maven Central's
/// <c>com.microsoft.sqlserver:mssql-jdbc:13.6.3.jre11</c> is the one it was written with), and needs a JDK of 21
/// or later in <c>JAVA_HOME</c>. <c>CHALK_JDBC_REPORT</c> names the folder the report goes to, and
/// <c>CHALK_JDBC_CASES</c>, if set, the start of the names of the cases to run. The cases about SQL Server's own tables
/// need <c>CHALK_TDS_SYSTEM_TABLES=1</c>.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed partial class JdbcProbe(SharedSidecar sidecar)
{
    [Fact]
    public async Task Make_the_calls_a_java_program_makes()
    {
        var jar = Environment.GetEnvironmentVariable("CHALK_JDBC_JAR");
        var folder = Environment.GetEnvironmentVariable("CHALK_JDBC_REPORT");
        Assert.SkipWhen(string.IsNullOrEmpty(jar) || string.IsNullOrEmpty(folder), "The probe runs only when CHALK_JDBC_JAR names Microsoft's JDBC driver and CHALK_JDBC_REPORT a folder.");
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Directory.CreateDirectory(folder!);
        var only = Environment.GetEnvironmentVariable("CHALK_JDBC_CASES") ?? string.Empty;

        // Made for its user alone, as a folder that holds a socket must be.
        var made = Directory.CreateTempSubdirectory("chalk-jdbc-").FullName;
        try
        {
            var classes = await CompileAsync(jar!, Path.Combine(made, "classes"));
            var names = (await CasesAsync(classes)).Where(n => TdsHost.SystemTablesEverywhere || !n.StartsWith("system.", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(names);
            var source = new PocoSourceBuilder("desk")
                .AddTable("trades", Trades(200), t => t.UniqueKey(x => x.Id).ForeignKey(x => x.Symbol, to: "currencies", "Code", verify: true).Index(x => x.Day))
                .AddTable("currencies", Currencies, t => t.UniqueKey(x => x.Code))
                .Build();
            await using var engine = await ChalkEngine.CreateAsync(
                new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);

            // Each over a transport of its own, with a program and a host of its own, at the same time.
            var tcp = RunAsync("tcp", engine, classes, [.. names.Where(n => n.StartsWith(only, StringComparison.Ordinal) && !n.StartsWith("unix.", StringComparison.Ordinal))], null, folder!);
            var unix = RunAsync("unix", engine, classes, [.. names.Where(n => n.StartsWith(only, StringComparison.Ordinal))], made, folder!);
            var both = await Task.WhenAll(tcp, unix);

            var differences = both[1].Where(l => !l.StartsWith("unix.", StringComparison.Ordinal)).Except(both[0]).Select(l => "unix  " + l)
                .Concat(both[0].Except(both[1]).Select(l => "tcp   " + l)).Order(StringComparer.Ordinal);
            await File.WriteAllLinesAsync(Path.Combine(folder!, "differences.txt"), differences, Ct);

            // A call the endpoint refuses is there to be read in the report. An answer that is not the right one is a defect.
            Assert.DoesNotContain(both.SelectMany(b => b), l => l.Contains(" wrong ", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(made, recursive: true);
        }
    }

    /// <summary>Runs the cases over one transport and writes its report; returns each check's line, without what differs from run to run.</summary>
    private async Task<List<string>> RunAsync(string transport, ChalkEngine engine, string classes, List<string> names, string? sockets, string folder)
    {
        await using var host = sockets is null ? await TdsHost.StartAsync(engine) : await TdsHost.StartOnSocketAsync(engine, Path.Combine(sockets, "s"));
        var certificate = host.CertificateFile();
        var report = new StringBuilder();
        var found = new List<string>();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        try
        {
            using var java = Start(classes);
            await java.StandardInput.WriteAsync($"{TdsHost.User}\n{TdsHost.Key}\n{certificate}\n");
            foreach (var name in names)
            {
                var lines = name.StartsWith("slow.", StringComparison.Ordinal)
                    ? await SlowAsync(java, name, sockets, report)
                    : await CaseAsync(java, name, sockets is null ? $"{host.Port}" : Path.Combine(sockets, "s"), host, report);
                foreach (var line in lines)
                {
                    var status = line.Split('\t')[0];
                    counts[status] = counts.GetValueOrDefault(status) + 1;
                    found.Add($"{name} {Settled().Replace(line, "<id>").Replace('\t', ' ')}");
                }
            }

            java.StandardInput.Close();
            await java.WaitForExitAsync(Ct);
        }
        finally
        {
            File.Delete(certificate);
        }

        report.Insert(0, $"over {transport}: {string.Join(", ", counts.Select(c => $"{c.Value} {c.Key}"))}\n\n");
        var text = report.ToString();
        await File.WriteAllTextAsync(Path.Combine(folder, $"report-{transport}.txt"), text, Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, $"host-{transport}.log"), host.Log.All, Ct);
        Assert.DoesNotContain(TdsHost.Key, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TdsHost.Key, host.Log.All, StringComparison.Ordinal);
        return found;
    }

    /// <summary>What is different each time: connection and correlation ids.</summary>
    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex Settled();

    /// <summary>A case whose statement is held part-way until the driver gives it up, on a host of its own.</summary>
    private async Task<List<string>> SlowAsync(Process java, string name, string? sockets, StringBuilder report)
    {
        var valve = new Valve(pauseAt: 40);
        await using var engine = await Gauges.EngineAsync(sidecar, valve);
        var socket = sockets is null ? null : Path.Combine(sockets, name);
        await using var host = socket is null ? await TdsHost.StartAsync(engine) : await TdsHost.StartOnSocketAsync(engine, socket);
        var running = CaseAsync(java, name, socket ?? $"{host.Port}", host, report);
        await Task.WhenAny(host.SeenAsync("attention"), host.SeenAsync("dropped"), running, Task.Delay(TimeSpan.FromSeconds(8), Ct));
        valve.Open();
        return await running;
    }

    private static async Task<List<string>> CaseAsync(Process java, string name, string where, TdsHost host, StringBuilder report)
    {
        var before = host.Requests.Count;
        var started = Stopwatch.GetTimestamp();
        await java.StandardInput.WriteAsync($"{name} {where}\n");
        await java.StandardInput.FlushAsync(Ct);
        var lines = new List<string>();
        while (await java.StandardOutput.ReadLineAsync(Ct) is { } line && line != "end")
        {
            lines.Add(line);
        }

        report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"== {name} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms)");
        foreach (var line in lines)
        {
            var parts = line.Split('\t', 3);
            report.Append("  ").Append(parts[0].PadRight(7)).Append(parts[1]).Append(": ").AppendLine(parts[2]);
        }

        foreach (var (kind, text) in host.Requests.Skip(before))
        {
            report.Append("    -> ").Append(kind).Append(": ").AppendLine(text.ReplaceLineEndings("\\n"));
        }

        report.AppendLine();
        return lines;
    }

    /// <summary>
    /// Compiles the program and the socket factory it can be told to use into <paramref name="into"/>; returns
    /// the class path. Not run from its source: the driver looks the factory up on its own class path.
    /// </summary>
    internal static async Task<string> CompileAsync(string jar, string into)
    {
        var folder = Path.GetDirectoryName(Program())!;
        var start = new ProcessStartInfo(Jdk("javac"), ["-d", into, "-cp", jar, .. Directory.GetFiles(folder, "*.java")]) { RedirectStandardError = true };
        using var compiler = Process.Start(start)!;
        var said = await compiler.StandardError.ReadToEndAsync(Ct);
        await compiler.WaitForExitAsync(Ct);
        Assert.True(compiler.ExitCode == 0, said);
        return jar + Path.PathSeparator + into;
    }

    private static string Jdk(string program) => Path.Combine(
        Environment.GetEnvironmentVariable("JAVA_HOME")
            ?? throw new InvalidOperationException("JAVA_HOME names no JDK: set it to one of 21 or later."),
        "bin",
        program);

    private static async Task<List<string>> CasesAsync(string classes)
    {
        using var java = Start(classes);
        await java.StandardInput.WriteAsync("list\n");
        java.StandardInput.Close();
        var names = (await java.StandardOutput.ReadToEndAsync(Ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await java.WaitForExitAsync(Ct);
        return [.. names];
    }

    /// <summary>
    /// The program, its clock in New York: a value shifted by the client's time zone would show, as it would
    /// not on a machine that keeps UTC.
    /// </summary>
    internal static Process Start(string classes, string program = "JdbcProbe")
    {
        var start = new ProcessStartInfo(Jdk("java"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-Duser.timezone=America/New_York");
        start.ArgumentList.Add("-cp");
        start.ArgumentList.Add(classes);
        start.ArgumentList.Add(program);
        return Process.Start(start)!;
    }

    private static string Program([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "Jdbc", "JdbcProbe.java");
}
