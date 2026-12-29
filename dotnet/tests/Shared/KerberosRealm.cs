using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Chalk.Tests.Shared;

/// <summary>
/// A Kerberos realm for as long as a test needs one, as a Windows domain is to a client and a server: one
/// person, one service, and MIT's key server listening on a Unix socket in a folder of its own, so that no
/// port is opened. Needs MIT Kerberos 1.22, the first whose key server and clients take such a socket.
/// </summary>
/// <remarks>
/// The person's ticket is got with a keytab made for the run: no password exists. The process's own
/// environment names the realm, the ticket and the service's keytab, which the system's Kerberos library
/// reads as it would in a deployment.
/// </remarks>
public sealed class KerberosRealm : IDisposable
{
    public const string Realm = "CHALK.TEST";
    public const string Host = "chalk.test";
    public const string Person = "alice";

    private static readonly string[] Roots = ["/opt/homebrew/opt/krb5", "/usr/local/opt/krb5", "/usr"];

    private readonly string _root;
    private readonly string _folder;
    private readonly Process _keyServer;

    private KerberosRealm(string root, string folder, Process keyServer)
    {
        _root = root;
        _folder = folder;
        _keyServer = keyServer;
    }

    /// <summary>MIT's library, which makes a client's tokens as Windows' own does.</summary>
    public string ClientLibrary => new[] { "lib/libgssapi_krb5.2.dylib", "lib/x86_64-linux-gnu/libgssapi_krb5.so.2", "lib/aarch64-linux-gnu/libgssapi_krb5.so.2", "lib64/libgssapi_krb5.so.2" }
        .Select(l => Path.Combine(_root, l)).First(File.Exists);

    /// <summary>A realm with a person signed in and a ticket for the service; or why this machine cannot have one.</summary>
    public static (KerberosRealm? Realm, string? Skip) Start()
    {
        if (OperatingSystem.IsWindows())
        {
            return (null, "A Kerberos realm on a Unix socket needs macOS or Linux.");
        }

        var root = Roots.FirstOrDefault(r => File.Exists(Path.Combine(r, "sbin/krb5kdc")) && File.Exists(Path.Combine(r, "bin/krb5-config")));
        if (root is null || !Version.TryParse(Run(root, "bin/krb5-config", null, "--version").Output.Split(' ').LastOrDefault()?.Trim(), out var version) || version < new Version(1, 22))
        {
            return (null, "MIT Kerberos 1.22 or later is not installed, whose key server can listen on a Unix socket.");
        }

        var folder = Path.Combine("/tmp", "chalk-krb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(folder, "krb5.conf"), $$"""
            [libdefaults]
              default_realm = {{Realm}}
              dns_lookup_kdc = false
              dns_lookup_realm = false
              rdns = false
              dns_canonicalize_hostname = false
            [realms]
              {{Realm}} = {
                kdc = {{folder}}/kdc.sock
              }
            [domain_realm]
              {{Host}} = {{Realm}}
            """);
        File.WriteAllText(Path.Combine(folder, "kdc.conf"), $$"""
            [kdcdefaults]
              kdc_listen = {{folder}}/kdc.sock
              kdc_tcp_listen = ""
            [realms]
              {{Realm}} = {
                database_name = {{folder}}/principal
                key_stash_file = {{folder}}/stash
                acl_file = {{folder}}/acl
              }
            """);
        File.WriteAllText(Path.Combine(folder, "acl"), string.Empty);
        var master = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        Must(Run(root, "sbin/kdb5_util", folder, "create", "-s", "-r", Realm, "-P", master));
        foreach (var (principal, keytab) in new[] { (Person, "person"), ($"MSSQLSvc/{Host}", "service"), ("other/" + Host, "other") })
        {
            Must(Run(root, "sbin/kadmin.local", folder, "-r", Realm, "-q", $"addprinc -randkey {principal}"));
            Must(Run(root, "sbin/kadmin.local", folder, "-r", Realm, "-q", $"ktadd -k {folder}/{keytab}.keytab {principal}"));
        }

        var start = Info(root, "sbin/krb5kdc", folder, "-n");
        var keyServer = Process.Start(start)!;
        keyServer.BeginOutputReadLine();
        keyServer.BeginErrorReadLine();
        var realm = new KerberosRealm(root, folder, keyServer);
        try
        {
            // The socket appears a moment before the server answers on it.
            for (var attempt = 0; ; attempt++)
            {
                var got = Run(root, "bin/kinit", folder, "-k", "-t", $"{folder}/person.keytab", Person);
                if (got.Exit == 0)
                {
                    break;
                }

                if (attempt == 50)
                {
                    throw new InvalidOperationException("The key server did not answer: " + got.Output);
                }

                Thread.Sleep(100);
            }

            Must(Run(root, "bin/kvno", folder, $"MSSQLSvc/{Host}"));
            Set("KRB5_CONFIG", $"{folder}/krb5.conf");
            Set("KRB5CCNAME", $"FILE:{folder}/person.cc");
            realm.ServiceKeys("service");
            return (realm, null);
        }
        catch
        {
            realm.Dispose();
            throw;
        }
    }

    /// <summary>Which keytab the service runs with: its own, "service", another's, "other", or one that does not exist.</summary>
    public void ServiceKeys(string name) => Set("KRB5_KTNAME", $"FILE:{_folder}/{name}.keytab");

    public void Dispose()
    {
        if (!_keyServer.HasExited)
        {
            _keyServer.Kill();
            _keyServer.WaitForExit(5_000);
        }

        _keyServer.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private static void Must((int Exit, string Output) run)
    {
        if (run.Exit != 0)
        {
            throw new InvalidOperationException("A Kerberos tool failed: " + run.Output);
        }
    }

    private static ProcessStartInfo Info(string root, string tool, string? folder, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(root, tool), arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (folder is not null)
        {
            start.Environment["KRB5_CONFIG"] = $"{folder}/krb5.conf";
            start.Environment["KRB5_KDC_PROFILE"] = $"{folder}/kdc.conf";
            start.Environment["KRB5CCNAME"] = $"FILE:{folder}/person.cc";
        }

        return start;
    }

    private static (int Exit, string Output) Run(string root, string tool, string? folder, params string[] arguments)
    {
        using var process = Process.Start(Info(root, tool, folder, arguments))!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.Result + errors.Result);
    }

    /// <summary>Sets a variable where the system's libraries read it: .NET's own setter keeps it to .NET.</summary>
    private static void Set(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        _ = setenv(name, value, 1);
    }

    [DllImport("libc", CharSet = CharSet.Ansi)]
    private static extern int setenv(string name, string value, int overwrite);
}
