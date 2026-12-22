using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Chalk.TestKit;

/// <summary>
/// An Oracle Database Free server for the duration of one test run: a container of Oracle's own
/// image that this fixture starts and removes, with one schema per caller.
/// </summary>
/// <remarks>
/// <para>
/// <b>TCP on the loopback, and nowhere else.</b> Oracle's .NET driver (ODP.NET Core) speaks only
/// TCP and TCPS, and Docker Desktop cannot hand a container's Unix socket to macOS, so this is the
/// one fixture whose server listens on TCP (the owner allowed 127.0.0.1 for Oracle). The port is
/// published on <c>127.0.0.1</c> only, on a port Docker picks, and the password is generated per
/// run and never written to disk.
/// </para>
/// <para>
/// <b>No client library.</b> Schemas are created with <c>sqlplus</c> inside the container, fed on
/// standard input so the password is never on a command line; the caller's own provider connects
/// to what <see cref="CreateSchema"/> returns.
/// </para>
/// <para>
/// <c>CHALK_TEST_ORACLE_CONTAINER</c> names a running container to use instead of starting one,
/// with its <c>SYSTEM</c> password in <c>CHALK_TEST_ORACLE_PASSWORD</c>; such a container is left
/// running. That is how the 18c and 21c Express Edition images are run, here under emulation and in
/// CI natively: their pluggable database is <c>XEPDB1</c>, named in <c>CHALK_TEST_ORACLE_SERVICE</c>.
/// The fixture skips with a reason when Docker or the image is missing;
/// <c>CHALK_TEST_ORACLE_REQUIRED=1</c> turns the skip into a failure.
/// </para>
/// </remarks>
public sealed class OracleFixture : IDisposable
{
    /// <summary>The image, Oracle's own: Oracle AI Database Free, multi-architecture.</summary>
    public const string Image = "container-registry.oracle.com/database/free:latest";

    /// <summary>
    /// The pluggable database every schema lives in: <c>CHALK_TEST_ORACLE_SERVICE</c>, or the Free
    /// image's <c>FREEPDB1</c>.
    /// </summary>
    public static string Service => Environment.GetEnvironmentVariable("CHALK_TEST_ORACLE_SERVICE") ?? "FREEPDB1";


    private readonly string? _container;
    private readonly bool _owned;
    private readonly string? _password;
    private bool _disposed;

    private OracleFixture(
        string? container, bool owned, string? password, int port, string? skipReason, string serverVersion, int major = 0)
    {
        Major = major;
        _container = container;
        _owned = owned;
        _password = password;
        Port = port;
        SkipReason = skipReason;
        ServerVersion = serverVersion;
    }

    /// <summary>The loopback port the listener is published on, or 0 when there is no server.</summary>
    public int Port { get; }

    /// <summary>Why there is no server — or null when there is one.</summary>
    public string? SkipReason { get; }

    /// <summary>The server's version, as a report records it.</summary>
    public string ServerVersion { get; }

    /// <summary>The server's major release, such as 21; 0 when there is no server.</summary>
    public int Major { get; }

    /// <summary>Starts a server, or explains why it could not.</summary>
    public static OracleFixture Start()
    {
        var required = Environment.GetEnvironmentVariable("CHALK_TEST_ORACLE_REQUIRED") == "1";
        OracleFixture fixture;
        try
        {
            fixture = StartCore();
        }
        catch (Exception failure) when (failure is not ChalkTestSetupException)
        {
            fixture = new OracleFixture(null, false, null, 0, "Oracle could not be started: " + failure.Message, "Oracle");
        }

        if (required && fixture.SkipReason is { } why)
        {
            fixture.Dispose();
            throw new ChalkTestSetupException("CHALK_TEST_ORACLE_REQUIRED=1, so the Oracle leg may not be skipped. " + why);
        }

        return fixture;
    }

    private static OracleFixture StartCore()
    {
        if (Docker(["info", "--format", "{{.ServerVersion}}"], out var dockerError) is null)
        {
            return new OracleFixture(null, false, null, 0, "Docker is not running: " + dockerError.Trim(), "Oracle");
        }

        string container;
        string password;
        var owned = false;
        if (Environment.GetEnvironmentVariable("CHALK_TEST_ORACLE_CONTAINER") is { Length: > 0 } named)
        {
            container = named;
            password = Environment.GetEnvironmentVariable("CHALK_TEST_ORACLE_PASSWORD")
                ?? throw new ChalkTestSetupException("CHALK_TEST_ORACLE_CONTAINER is set but CHALK_TEST_ORACLE_PASSWORD is not.");
        }
        else
        {
            if (Docker(["image", "inspect", Image, "--format", "{{.Id}}"], out _) is null)
            {
                return new OracleFixture(null, false, null, 0, $"the image {Image} has not been pulled", "Oracle");
            }

            // Letters and digits, starting with a letter: Oracle's rules for an unquoted password.
            password = "C" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            container = "chalk-oracle-" + Guid.NewGuid().ToString("N")[..8];
            var run = Docker(
                ["run", "-d", "--name", container, "-p", "127.0.0.1::1521", "-e", "ORACLE_PWD", Image],
                out var runError,
                environment: ("ORACLE_PWD", password));
            if (run is null)
            {
                throw new ChalkTestSetupException("docker run failed: " + runError);
            }

            owned = true;
        }

        var fixture = new OracleFixture(container, owned, password, 0, null, "Oracle");
        try
        {
            fixture.WaitUntilReady(TimeSpan.FromMinutes(10));
            var mapping = Docker(["port", container, "1521/tcp"], out var portError)
                ?? throw new ChalkTestSetupException("docker port failed: " + portError);
            var first = mapping.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            if (!first.StartsWith("127.0.0.1:", StringComparison.Ordinal))
            {
                throw new ChalkTestSetupException($"the listener is published on {first}, not on the loopback alone");
            }

            var port = int.Parse(first["127.0.0.1:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            var version = fixture.Query("SELECT banner_full FROM v$version").ReplaceLineEndings(" ").Trim();
            var release = fixture.Query("SELECT version FROM v$instance").Trim();
            var major = int.Parse(release.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
            return new OracleFixture(container, owned, password, port, null, version, major);
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A fresh schema — in Oracle, a user — named <paramref name="name"/> exactly (quoted, so case
    /// is kept), with what it needs to create and read its own tables, and a connection string that
    /// logs in as it. ODP.NET's spelling; its other settings are left at the provider's defaults.
    /// </summary>
    public string CreateSchema(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Execute(
            $"BEGIN EXECUTE IMMEDIATE 'DROP USER \"{name}\" CASCADE'; EXCEPTION WHEN OTHERS THEN NULL; END;\n/\n"
            + $"CREATE USER \"{name}\" IDENTIFIED BY \"{_password}\" QUOTA UNLIMITED ON USERS;\n"
            + $"GRANT CREATE SESSION, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE TO \"{name}\";");
        return ConnectionString(name);
    }

    /// <summary>A connection string that logs in as <paramref name="user"/>.</summary>
    public string ConnectionString(string user)
    {
        if (SkipReason is not null)
        {
            throw new InvalidOperationException("there is no Oracle server: " + SkipReason);
        }

        return $"User Id=\"{user}\";Password=\"{_password}\";Data Source=127.0.0.1:{Port}/{Service}";
    }

    /// <summary>Runs a script through <c>sqlplus</c> as <c>SYSTEM</c>, stopping at the first error.</summary>
    public string Execute(string script) => Sqlplus(script, query: false);

    /// <summary>One value, read through <c>sqlplus</c> as <c>SYSTEM</c>.</summary>
    public string Query(string sql) => Sqlplus(sql.TrimEnd(';') + ";", query: true);

    private string Sqlplus(string script, bool query)
    {
        if (_container is null)
        {
            throw new InvalidOperationException("there is no Oracle server: " + SkipReason);
        }

        var input = new StringBuilder()
            .Append("WHENEVER SQLERROR EXIT FAILURE\n")
            .Append("SET HEADING OFF FEEDBACK OFF PAGESIZE 0 LINESIZE 32767 TRIMSPOOL ON\n")
            .Append("CONNECT system/\"").Append(_password).Append("\"@//localhost:1521/").Append(Service).Append('\n')
            .Append(script).Append('\n')
            .Append("EXIT\n")
            .ToString();
        // sqlplus writes its errors to standard output, so both are kept for the message, with the
        // password taken out.
        var output = Docker(["exec", "-i", _container, "sqlplus", "-S", "-L", "/nolog"], out var error, input, mergeError: true);
        if (output is null || output.Contains("ORA-", StringComparison.Ordinal) || output.Contains("SP2-", StringComparison.Ordinal))
        {
            throw new ChalkTestSetupException(
                ("sqlplus failed: " + (output ?? error) + "\nThe script was:\n" + script).Replace(_password!, "***", StringComparison.Ordinal));
        }

        return query ? output.Trim() : output;
    }

    private void WaitUntilReady(TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            var logs = Docker(["logs", _container!], out _, mergeError: true) ?? string.Empty;
            if (logs.Contains("DATABASE IS READY TO USE!", StringComparison.Ordinal))
            {
                return;
            }

            if (logs.Contains("DATABASE SETUP WAS NOT SUCCESSFUL", StringComparison.Ordinal))
            {
                throw new ChalkTestSetupException("the database did not start:\n" + logs);
            }

            Thread.Sleep(TimeSpan.FromSeconds(2));
        }

        throw new ChalkTestSetupException($"the database was not ready within {limit}");
    }

    private static string? Docker(
        IReadOnlyList<string> arguments,
        out string error,
        string? input = null,
        (string Name, string Value)? environment = null,
        bool mergeError = false)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is { } variable)
        {
            start.Environment[variable.Name] = variable.Value;
        }

        using var process = Process.Start(start)
            ?? throw new ChalkTestSetupException("docker could not be started");
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }

        var stderr = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        error = stderr.GetAwaiter().GetResult();
        if (mergeError)
        {
            output += error;
            error = output;
        }

        return process.ExitCode == 0 ? output : null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_owned && _container is not null)
        {
            Docker(["rm", "-f", _container], out _);
        }
    }

    public override string ToString() =>
        SkipReason is null ? $"{ServerVersion} on 127.0.0.1:{Port}" : "Oracle: " + SkipReason;
}
