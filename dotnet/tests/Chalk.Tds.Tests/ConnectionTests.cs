using System.Net;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources.Poco;
using Microsoft.Data.SqlClient;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Connecting and logging in, as Microsoft's SQL Server client does it: the pre-login exchange, TLS, and a
/// user name with a connection key as its password, which the host decides.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class ConnectionTests(SharedSidecar sidecar)
{
    [Fact]
    public async Task A_client_logs_in_and_reads_a_row()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        await using var connection = await host.OpenAsync();
        var rows = await TdsHost.QueryAsync(connection, "SELECT Id, Symbol FROM trades WHERE Id = 2");

        Assert.Equal([2, "GBP"], Assert.Single(rows));
        Assert.Equal("after the pre-login exchange, Tls12", Assert.Single(host.Requests, r => r.Kind == "tls").Text);
        Assert.Equal("chalk", connection.Database);
        Assert.StartsWith("16.00.", connection.ServerVersion, StringComparison.Ordinal);
    }

    /// <summary>The host is handed what the client sent, to decide the login by: above all the name and the key.</summary>
    [Fact]
    public async Task The_host_is_told_who_logs_in_and_from_where()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        await using var connection = await host.OpenAsync();

        var login = Assert.Single(host.Logins);
        Assert.Equal(TdsHost.User, login.UserName);
        Assert.Equal(TdsHost.Key, login.Password);
        Assert.Equal("chalk", login.Database);
        Assert.Equal("Chalk.Tds.Tests", login.Application);
        Assert.StartsWith("127.0.0.1", login.ServerName, StringComparison.Ordinal);
        Assert.Equal(IPAddress.Loopback, login.Address);
    }

    /// <summary>A key with characters outside ASCII arrives as typed: the password's scrambling is undone exactly.</summary>
    [Fact]
    public async Task A_password_arrives_as_it_was_typed()
    {
        const string Typed = "p\u00e4ss w\u00f6rd \u4e2d\u6587 ~!@#$%^&*()";
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine, attempt => attempt.Password == Typed
            ? TdsLoginResult.Accept("typed")
            : TdsLoginResult.Refuse("no"));

        await using var connection = await host.OpenAsync(password: Typed);

        Assert.Equal(Typed, Assert.Single(host.Logins).Password);
    }

    [Fact]
    public async Task A_login_the_host_refuses_fails_in_the_hosts_words()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        var failure = await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: "not-the-key"));

        Assert.Equal(18456, failure.Number);
        Assert.Contains("The user name or connection key was not accepted.", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A login is logged by its subject and its address. The key is in no line, accepted or refused.</summary>
    [Fact]
    public async Task Neither_login_writes_the_key_to_the_log()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        await using (await host.OpenAsync())
        {
        }

        await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: "a-wrong-key-4f1c"));

        Assert.Contains("login accepted for subject alice", host.Log.All, StringComparison.Ordinal);
        Assert.Contains("login refused", host.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain(TdsHost.Key, host.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain("a-wrong-key-4f1c", host.Log.All, StringComparison.Ordinal);
    }

    /// <summary>
    /// A client that asks for no encryption is told encryption is required, and Microsoft's client then
    /// encrypts: the login and everything after it travel inside TLS all the same.
    /// </summary>
    [Fact]
    public async Task A_client_that_asks_for_no_encryption_is_encrypted_all_the_same()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);

        await using var connection = await host.OpenAsync(more: b => b.Encrypt = SqlConnectionEncryptOption.Optional);
        var rows = await TdsHost.QueryAsync(connection, "SELECT COUNT(*) FROM trades");

        Assert.Equal(12L, Convert.ToInt64(Assert.Single(rows)[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The newer way of encrypting, TDS 8.0: TLS from the first byte, with the pre-login exchange inside
    /// it. The client is given the certificate to expect, and takes no other.
    /// </summary>
    [Fact]
    public async Task A_client_that_starts_with_tls_logs_in()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await TdsHost.StartAsync(engine);
        var expected = host.CertificateFile();
        try
        {
            await using var connection = await host.OpenAsync(more: b =>
            {
                b.Encrypt = SqlConnectionEncryptOption.Strict;
                b.TrustServerCertificate = false;
                b.ServerCertificate = expected;
            });
            var rows = await TdsHost.QueryAsync(connection, "SELECT Id FROM trades WHERE Qty > @qty ORDER BY Id", ("@qty", 1000L));

            Assert.Equal([11, 12], rows.Select(r => r[0]));
            Assert.Single(host.Logins);
            Assert.StartsWith("from the first byte", Assert.Single(host.Requests, r => r.Kind == "tls").Text, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(expected);
        }
    }

    /// <summary>
    /// A client of this protocol takes a catalog for a database, and the endpoint has one. An engine with
    /// several is refused as the host sets the endpoint up, by their names, with a policy or without.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_engine_with_several_catalogs_is_refused_when_the_endpoint_is_added(bool entitled)
    {
        await using var engine = await OfAsync("east", "west");
        await using var one = await OfAsync("east");

        var refused = await Assert.ThrowsAsync<NotSupportedException>(() => StartAsync(engine));
        Assert.Contains("serves an engine with one catalog, and this one has 'east', 'west'", refused.Message, StringComparison.Ordinal);

        await using var host = await StartAsync(one);
        Assert.NotNull(host);

        Task<TdsHost> StartAsync(ChalkEngine served) =>
            entitled ? TdsHost.StartAsync(served.WithEntitlements(), _ => TdsLoginResult.Accept("anyone")) : TdsHost.StartAsync(served);

        async Task<ChalkEngine> OfAsync(params string[] catalogs)
        {
            Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
            return await ChalkEngine.CreateAsync(
                new ChalkEngineOptions
                {
                    ContextId = $"tds-catalogs-{catalogs.Length}",
                    Catalogs =
                    [
                        .. catalogs.Select(name => new ChalkCatalog(
                            name, [new PocoSourceBuilder($"{name}_trades", $"{name}_trades").AddTable("trades", new[] { new { Id = 1 } }).Build()])),
                    ],
                    Planner = sidecar.CreatePlanner(),
                },
                TestContext.Current.CancellationToken);
        }
    }
}
