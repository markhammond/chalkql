using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Chalk.TestKit;

/// <summary>
/// A MySQL server for the duration of one test run, of one release line (<c>8.4</c>, <c>9.7</c>):
/// a data directory this fixture initialises with <c>mysqld --initialize-insecure</c>, a
/// <c>mysqld</c> it starts and stops itself, and a directory it deletes on dispose — the same
/// approach as <see cref="PostgresFixture"/> (D133).
/// </summary>
/// <remarks>
/// <para>
/// <b>A Unix socket, and nothing else.</b> The server runs with <c>--skip-networking</c> and
/// <c>--mysqlx=OFF</c>, so it opens no TCP port at all, X Protocol's included. Its socket sits in a
/// directory only this user can enter (mode 0700), which is what makes a password-less
/// <c>root</c> acceptable: nobody else on the machine can reach it. Connections name the socket
/// with <c>Protocol=Unix</c>.
/// </para>
/// <para>
/// <b>No client library.</b> The fixture creates databases with the <c>mysql</c> client that ships
/// beside <c>mysqld</c>, so this project stays free of a MySQL driver; the caller's own provider
/// connects to what it returns.
/// </para>
/// <para>
/// When no binaries for the line can be found the fixture <em>skips with a reason that names what
/// to install</em>. <c>CHALK_TEST_MYSQL_REQUIRED=1</c> turns the skip into a failure.
/// </para>
/// </remarks>
public sealed class MySqlFixture : IDisposable
{
    /// <summary>The account every connection uses. <c>--initialize-insecure</c>, so no password.</summary>
    public const string User = "root";

    /// <summary>The release lines the MySQL legs run against.</summary>
    public static IReadOnlyList<string> Lines { get; } = ["8.4", "9.7"];

    private readonly string? _root;
    private readonly string? _binDirectory;
    private readonly Process? _server;
    private bool _disposed;

    private MySqlFixture(
        string line,
        string? socketPath,
        string? skipReason,
        string serverVersion,
        string? root,
        string? binDirectory,
        Process? server,
        string origin)
    {
        Line = line;
        SocketPath = socketPath;
        SkipReason = skipReason;
        ServerVersion = serverVersion;
        Origin = origin;
        _root = root;
        _binDirectory = binDirectory;
        _server = server;
    }

    /// <summary>The release line asked for: <c>8.4</c> or <c>9.7</c>.</summary>
    public string Line { get; }

    /// <summary>The server's Unix socket, or null when <see cref="SkipReason"/> says why there is none.</summary>
    public string? SocketPath { get; }

    /// <summary>Why there is no server, naming what to install — or null when there is one.</summary>
    public string? SkipReason { get; }

    /// <summary>The server's version, as a report records it: <c>"MySQL 8.4.13"</c>.</summary>
    public string ServerVersion { get; }

    /// <summary>Where the binaries came from, for the skip/diagnostic line.</summary>
    public string Origin { get; }

    /// <summary>
    /// A connection string for <paramref name="database"/> over the socket. MySqlConnector's
    /// spelling; its other settings are left at the provider's defaults, which is what a host has.
    /// </summary>
    public string ConnectionString(string database = "mysql")
    {
        if (SocketPath is null)
        {
            throw new InvalidOperationException($"there is no MySQL {Line} server: " + SkipReason);
        }

        return $"Server={SocketPath};Protocol=Unix;User ID={User};Database={database};SslMode=None";
    }

    /// <summary>
    /// Starts a server of <paramref name="line"/>, or explains why it could not. Never throws for a
    /// missing MySQL unless <c>CHALK_TEST_MYSQL_REQUIRED=1</c> is set.
    /// </summary>
    public static MySqlFixture Start(string line)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(line);
        var required = Environment.GetEnvironmentVariable("CHALK_TEST_MYSQL_REQUIRED") == "1";
        MySqlFixture fixture;
        try
        {
            fixture = StartCore(line);
        }
        catch (Exception failure) when (failure is not ChalkTestSetupException)
        {
            fixture = Unavailable(line, $"MySQL {line} could not be started: {failure.Message}", "a start that failed");
        }

        if (required && fixture.SkipReason is { } why)
        {
            fixture.Dispose();
            throw new ChalkTestSetupException(
                "CHALK_TEST_MYSQL_REQUIRED=1, so the MySQL leg may not be skipped. " + why);
        }

        return fixture;
    }

    private static MySqlFixture StartCore(string line)
    {
        var (bin, origin) = FindBinaries(line);
        if (bin is null)
        {
            return Unavailable(line, InstallAdvice(line), origin);
        }

        var root = RepoLayout.TestTempPath("my-" + Guid.NewGuid().ToString("N")[..12]);
        if (!RepoLayout.IsUnderTestTemp(root))
        {
            throw new ChalkTestSetupException(
                $"the directory '{root}' is not under the test temp root; refusing to initialise there.");
        }

        Private(root);
        var data = Path.Combine(root, "data");
        var sockets = Path.Combine(root, "s");
        Private(sockets);
        var socket = Path.Combine(sockets, "m.sock");
        var log = Path.Combine(root, "error.log");
        var baseDirectory = Path.GetDirectoryName(bin)!;

        Run(
            Path.Combine(bin, "mysqld"),
            [
                "--no-defaults",
                "--initialize-insecure",
                "--basedir=" + baseDirectory,
                "--datadir=" + data,
                "--log-error=" + log,
            ],
            "mysqld --initialize-insecure",
            log);

        var start = new ProcessStartInfo(Path.Combine(bin, "mysqld"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[]
        {
            // First, or mysqld reads Homebrew's my.cnf and whatever ~/.my.cnf says.
            "--no-defaults",
            "--basedir=" + baseDirectory,
            "--datadir=" + data,
            "--socket=" + socket,
            "--pid-file=" + Path.Combine(root, "mysqld.pid"),
            "--log-error=" + log,

            // No TCP listener of any kind: the socket is the only way in.
            "--skip-networking",
            "--mysqlx=OFF",

            // A throwaway server: nothing here needs to survive a crash.
            "--skip-log-bin",
            "--innodb-flush-log-at-trx-commit=0",
            "--innodb-doublewrite=OFF",
            "--innodb-buffer-pool-size=64M",
            "--performance-schema=OFF",
            "--max-connections=100",
        })
        {
            start.ArgumentList.Add(argument);
        }

        var server = Process.Start(start)
            ?? throw new ChalkTestSetupException($"mysqld '{bin}' did not start.");
        server.OutputDataReceived += static (_, _) => { };
        server.ErrorDataReceived += static (_, _) => { };
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();

        var fixture = new MySqlFixture(line, socket, null, VersionOf(bin), root, bin, server, origin);
        try
        {
            fixture.WaitUntilReady(log);
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    private void WaitUntilReady(string log)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (_server!.HasExited)
            {
                throw new ChalkTestSetupException(
                    $"mysqld exited with code {_server.ExitCode} while starting:\n{ReadLog(log)}");
            }

            if (File.Exists(SocketPath) && TryAdmin("ping"))
            {
                return;
            }

            Thread.Sleep(100);
        }

        throw new ChalkTestSetupException($"mysqld did not answer within 60 s:\n{ReadLog(log)}");
    }

    /// <summary>
    /// A fresh database on this server under <paramref name="characterSet"/> and
    /// <paramref name="collation"/>, and a connection string for it. Its tables take both unless
    /// they say otherwise.
    /// </summary>
    public string CreateDatabase(string name, string characterSet = "utf8mb4", string collation = "utf8mb4_0900_ai_ci")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Execute(
            $"DROP DATABASE IF EXISTS `{name}`; "
            + $"CREATE DATABASE `{name}` CHARACTER SET {characterSet} COLLATE {collation}");
        return ConnectionString(name);
    }

    /// <summary>Runs SQL through the <c>mysql</c> client, over the socket, as root.</summary>
    public string Execute(string sql)
    {
        if (SocketPath is null || _binDirectory is null)
        {
            throw new InvalidOperationException($"there is no MySQL {Line} server: " + SkipReason);
        }

        var output = Capture(
            Path.Combine(_binDirectory, "mysql"),
            ["--no-defaults", "--socket=" + SocketPath, "--user=" + User, "--batch", "--skip-column-names", "-e", sql],
            out var error);
        return output ?? throw new ChalkTestSetupException($"mysql -e failed: {error}\nThe SQL was: {sql}");
    }

    private bool TryAdmin(string command) =>
        Capture(
            Path.Combine(_binDirectory!, "mysqladmin"),
            ["--no-defaults", "--socket=" + SocketPath!, "--user=" + User, command],
            out _) is not null;

    /// <summary>
    /// The resolution order, first hit wins: <c>CHALK_MYSQL_BIN_8_4</c> (the line with its dot as an
    /// underscore), then the Homebrew keg <c>mysql@8.4</c>, then the unversioned keg when its
    /// version is of the line.
    /// </summary>
    private static (string? Bin, string Origin) FindBinaries(string line)
    {
        var variable = "CHALK_MYSQL_BIN_" + line.Replace('.', '_');
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } named && HasBinaries(named))
        {
            return (named, variable);
        }

        foreach (var prefix in new[] { "/opt/homebrew/opt", "/usr/local/opt" })
        {
            var keg = Path.Combine(prefix, "mysql@" + line, "bin");
            if (HasBinaries(keg))
            {
                return (keg, "the Homebrew keg mysql@" + line);
            }

            var plain = Path.Combine(prefix, "mysql", "bin");
            if (HasBinaries(plain) && VersionOf(plain).StartsWith("MySQL " + line + ".", StringComparison.Ordinal))
            {
                return (plain, "the Homebrew keg mysql");
            }
        }

        return (null, "nothing found");
    }

    private static bool HasBinaries(string? dir) =>
        dir is { Length: > 0 }
        && File.Exists(Path.Combine(dir, "mysqld"))
        && File.Exists(Path.Combine(dir, "mysql"))
        && File.Exists(Path.Combine(dir, "mysqladmin"));

    private static string VersionOf(string bin)
    {
        // "/opt/homebrew/opt/mysql@8.4/bin/mysqld  Ver 8.4.13 for macos26.4 on arm64 (Homebrew)"
        var output = Capture(Path.Combine(bin, "mysqld"), ["--no-defaults", "--version"], out _)?.Trim();
        if (output is null)
        {
            return string.Empty;
        }

        var words = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.IndexOf(words, "Ver");
        return at >= 0 && at + 1 < words.Length ? "MySQL " + words[at + 1] : output;
    }

    private static void Private(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static MySqlFixture Unavailable(string line, string why, string origin) =>
        new(line, null, why, string.Empty, null, null, null, origin);

    private static string InstallAdvice(string line) =>
        $"No MySQL {line} binaries were found, so the MySQL {line} leg is skipped. Looked at "
        + $"CHALK_MYSQL_BIN_{line.Replace('.', '_')}, /opt/homebrew/opt/mysql@{line}/bin, "
        + $"/usr/local/opt/mysql@{line}/bin and the unversioned Homebrew keg. Install them with "
        + $"`brew install mysql@{line}` on macOS, or point CHALK_MYSQL_BIN_{line.Replace('.', '_')} "
        + "at a directory holding mysqld, mysql and mysqladmin. Set CHALK_TEST_MYSQL_REQUIRED=1 to "
        + "make this a failure instead of a skip.";

    private static string ReadLog(string log) =>
        File.Exists(log) ? File.ReadAllText(log) : "(no error log)";

    private static void Run(string exe, string[] arguments, string what, string log)
    {
        if (Capture(exe, arguments, out var error) is null)
        {
            throw new ChalkTestSetupException(
                new StringBuilder(what).Append(" failed:\n").Append(error)
                    .Append("\nerror log:\n").Append(ReadLog(log)).ToString());
        }
    }

    private static string? Capture(string exe, string[] arguments, out string error)
    {
        var start = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["LC_ALL"] = "C";

        using var process = Process.Start(start);
        if (process is null)
        {
            error = $"'{exe}' did not start";
            return null;
        }

        var stderr = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        error = stderr.GetAwaiter().GetResult();
        return process.ExitCode == 0 ? output : null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_server is not null)
        {
            if (!_server.HasExited)
            {
                TryAdmin("shutdown");
                if (!_server.WaitForExit(TimeSpan.FromSeconds(30)))
                {
                    _server.Kill(entireProcessTree: true);
                    _server.WaitForExit(TimeSpan.FromSeconds(10));
                }
            }

            _server.Dispose();
        }

        if (_root is null)
        {
            return;
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: the directory is under the machine's temp root, which is swept anyway.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public override string ToString() =>
        SkipReason is null
            ? $"{ServerVersion} on {SocketPath} ({Origin})"
            : $"MySQL {Line}: {SkipReason}";
}
