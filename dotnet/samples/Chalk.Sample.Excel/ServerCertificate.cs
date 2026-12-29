using System.Security.Cryptography.X509Certificates;

namespace Chalk.Sample.Excel;

/// <summary>
/// The certificate the SQL Server endpoint proves itself with. It begins TLS itself, inside the protocol, so it
/// is handed a certificate rather than using the one Kestrel finds for the page. They may be the same file.
/// </summary>
internal static class ServerCertificate
{
    /// <summary>What marks a certificate as the one <c>dotnet dev-certs https</c> made.</summary>
    private const string DevelopmentMark = "1.3.6.1.4.1.311.84.1.1";

    /// <summary>
    /// The certificate the settings name: <c>Path</c> and <c>KeyPath</c> of PEM files, as Kestrel's own settings
    /// have them, or <c>Path</c> and <c>Password</c> of a PFX file. With none named, .NET's development
    /// certificate, and in Development only.
    /// </summary>
    public static X509Certificate2 From(IConfiguration settings, bool development)
    {
        if (settings["Path"] is { Length: > 0 } path)
        {
            if (settings["KeyPath"] is not { Length: > 0 } keyPath)
            {
                return X509CertificateLoader.LoadPkcs12FromFile(path, settings["Password"]);
            }

            // Through PFX and back: Windows will not serve TLS with a key that was never given a home.
            using var pem = X509Certificate2.CreateFromPemFile(path, keyPath);
            return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), password: null);
        }

        return (development ? Development() : null)
            ?? throw new InvalidOperationException(
                "The SQL Server endpoint has no certificate. Set SqlServer:Certificate:Path and KeyPath"
                + (development ? ", or run: dotnet dev-certs https --trust" : "."));
    }

    private static X509Certificate2? Development()
    {
        if (OperatingSystem.IsMacOS())
        {
            // Here the tool keeps it in a file, since the keychain asks before it gives a key to a program.
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aspnet", "dev-certs", "https");
            return Directory.Exists(folder)
                ? Newest(Directory.EnumerateFiles(folder, "aspnetcore-localhost-*.pfx").Select(f => X509CertificateLoader.LoadPkcs12FromFile(f, password: null)))
                : null;
        }

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return Newest(store.Certificates.Where(c => c.Extensions.Any(e => e.Oid?.Value == DevelopmentMark)));
    }

    private static X509Certificate2? Newest(IEnumerable<X509Certificate2> certificates)
    {
        var now = DateTime.Now;
        return certificates
            .Where(c => c.HasPrivateKey && c.NotBefore <= now && c.NotAfter > now)
            .MaxBy(c => c.NotAfter);
    }
}
