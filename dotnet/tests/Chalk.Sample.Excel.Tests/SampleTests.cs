using System.Net;
using Chalk.Sessions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sample.Excel.Tests;

/// <summary>
/// The sample host: the reference provider starts only in Development and on loopback; and a person signs in
/// with a second factor, creates a key, and a SQL Server client connects with it and reads their own desk's trades.
/// </summary>
public sealed class SampleTests(SampleFixture fixture) : IClassFixture<SampleFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => fixture.Folder;

    [Theory]
    [InlineData("Production", "https://localhost:5443")]
    [InlineData("Staging", "https://localhost:5443")]
    [InlineData("Development", "https://0.0.0.0:5443")]
    [InlineData("Development", "https://*:5443")]
    [InlineData("Development", "https://+:5443")]
    [InlineData("Development", "https://chalk.example:5443")]
    [InlineData("Development", "https://localhost:5443;https://192.0.2.10:5443")]
    public async Task The_reference_provider_will_not_start_outside_Development_or_off_loopback(string environment, string urls)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SampleHost.BuildAsync(["--environment", environment, "--urls", urls]));

        Assert.Contains("development identity provider", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.0.0.0:1433")]
    [InlineData("[::]:1433")]
    [InlineData("192.0.2.10:1433")]
    public async Task The_reference_provider_will_not_start_beside_an_endpoint_others_can_reach(string listen)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SampleHost.BuildAsync(["--environment", "Development", "--SqlServer:Listen", listen]));

        Assert.Contains("development identity provider", refused.Message, StringComparison.Ordinal);
        Assert.Contains(listen, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://localhost:5443")]
    [InlineData("https://127.0.0.1:5443")]
    [InlineData("https://[::1]:5443")]
    [InlineData("http://localhost:5000;https://localhost:5443")]
    [InlineData("https://localhost:5443;tcp://127.0.0.1:1433")]
    [InlineData("https://unix:/run/chalk/page.sock")]
    public void The_reference_provider_starts_in_Development_on_loopback(string urls) =>
        DevIdentityProvider.RequireDevelopmentOnLoopback(development: true, urls.Split(';'));

    [Fact]
    public async Task Keys_outlive_a_restart_in_the_durable_store()
    {
        var path = Path.Combine(Folder, "keys.db");
        var key = new ConnectionKeyRecord
        {
            Id = "k1",
            Subject = "u-alice",
            UserName = "alice@example.com",
            Label = "laptop",
            Hash = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
            Created = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000),
            Expires = DateTimeOffset.FromUnixTimeSeconds(1_807_776_000),
        };
        await new SqliteConnectionKeyStore(path).AddAsync(key, Ct);

        var again = new SqliteConnectionKeyStore(path);
        Assert.Equal(key, await again.FindByHashAsync(key.Hash, Ct) is { } found ? found with { Hash = key.Hash } : null);
        Assert.Equal(key.Hash.ToArray(), (await again.FindAsync("k1", Ct))!.Hash.ToArray());
        await again.UpdateAsync(key with { Revoked = key.Created.AddDays(1) }, Ct);
        Assert.Equal(key.Created.AddDays(1), (await new SqliteConnectionKeyStore(path).ListAsync("u-alice", Ct)).Single().Revoked);
        Assert.Null(await again.FindByHashAsync(new byte[32], Ct));
    }

    /// <summary>
    /// A key names the environment it was made in, and the store keeps it. A key file from before keys
    /// named one gains the column when it is opened, and its keys belong to the environment with no name.
    /// </summary>
    [Fact]
    public async Task The_key_store_keeps_a_keys_environment_and_opens_a_file_from_before_it_did()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("chalk-keys-").FullName, "keys.db");
        await using (var old = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await old.OpenAsync(Ct);
            await using var create = old.CreateCommand();
            create.CommandText = """
                CREATE TABLE connection_keys (
                    id TEXT PRIMARY KEY, subject TEXT NOT NULL, user_name TEXT NOT NULL, label TEXT NOT NULL,
                    hash BLOB NOT NULL UNIQUE, created INTEGER NOT NULL, expires INTEGER NOT NULL,
                    last_used INTEGER NULL, revoked INTEGER NULL);
                INSERT INTO connection_keys VALUES ('k0', 'u-alice', 'alice@example.com', 'old', x'01', 1800000000000, 1807776000000, NULL, NULL);
                """;
            await create.ExecuteNonQueryAsync(Ct);
        }

        var store = new SqliteConnectionKeyStore(path);
        var key = new ConnectionKeyRecord
        {
            Id = "k1",
            Subject = "u-alice",
            UserName = "alice@example.com",
            Label = "laptop",
            Hash = new byte[] { 2 },
            Created = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000),
            Expires = DateTimeOffset.FromUnixTimeSeconds(1_807_776_000),
            Environment = "test",
        };
        await store.AddAsync(key, Ct);

        var keys = await new SqliteConnectionKeyStore(path).ListAsync("u-alice", Ct);
        Assert.Equal(["", "test"], keys.OrderBy(k => k.Id, StringComparer.Ordinal).Select(k => k.Environment));
        await store.UpdateAsync(key with { Revoked = key.Created.AddDays(1) }, Ct);
        Assert.Equal("test", (await store.FindAsync("k1", Ct))!.Environment);
    }

    /// <summary>
    /// The whole path a person takes: sign in at the page through the provider, with the second step;
    /// create a key; and Excel's protocol connects with it, reading their own desk's trades and no one else's. Signing out
    /// ends the connection until they sign in again.
    /// </summary>
    [Fact]
    public async Task A_person_signs_in_with_a_second_factor_creates_a_key_and_Excel_reads_their_desk()
    {
        await using var app = await fixture.StartAsync();

        var key = await SampleHarness.CreateKeyAsync(app, "u-alice");
        await using var connection = await SampleHarness.ConnectAsync(app, "alice@example.com", key);
        var desks = await DesksAsync(connection);
        await app.Services.GetRequiredService<ChalkSessions>().SignOutAsync("u-alice", IPAddress.IPv6Loopback, Ct);
        var signedOut = await Assert.ThrowsAsync<SqlException>(() => DesksAsync(connection));

        Assert.Contains("Sign in at https://localhost/sign-in, then refresh.", signedOut.Message, StringComparison.Ordinal);
        Assert.Equal([1], desks);
    }

    /// <summary>
    /// Carol has no desk, so the host's delegate gives her no request context. She signs in and creates a key,
    /// and her connection is refused as she logs in, not at her first query, without repeating the key.
    /// </summary>
    [Fact]
    public async Task A_person_the_host_gives_no_context_is_refused_as_they_log_in()
    {
        await using var app = await fixture.StartAsync();
        var key = await SampleHarness.CreateKeyAsync(app, "u-carol");

        var refused = await Assert.ThrowsAsync<SqlException>(() => SampleHarness.ConnectAsync(app, "carol@example.com", key));

        Assert.Contains("The server gives this caller no request context, so nothing can be run for it.", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_without_the_second_factor_makes_no_session()
    {
        await using var app = await fixture.StartAsync();
        var browser = new SampleHarness.Browser(app);

        var refused = await browser.SignInAsync("u-bob", secondFactor: false, expect: HttpStatusCode.Forbidden);

        Assert.Contains("second factor", refused, StringComparison.Ordinal);
        Assert.Empty(await app.Services.GetRequiredService<ChalkSessions>().ListSignInsAsync("u-bob", Ct));
    }

    /// <summary>
    /// A provider that names the policy a person completed in <c>acr</c>, and never says <c>mfa</c>, as PingOne
    /// documents: settings alone make the named policy the proof, and one that asked for less is no proof.
    /// </summary>
    [Fact]
    public async Task A_provider_that_names_its_policy_is_taken_by_that_name()
    {
        await using var app = await fixture.StartAsync(("Oidc:AcrValues", "PingID_Always"), ("Sessions:RequiredAcr:0", "PingID_Always"));

        var refused = await new SampleHarness.Browser(app).SignInAsync("u-bob", secondFactor: false, expect: HttpStatusCode.Forbidden);
        await new SampleHarness.Browser(app).SignInAsync("u-alice", secondFactor: true);

        Assert.Contains("second factor", refused, StringComparison.Ordinal);
        Assert.Empty(await app.Services.GetRequiredService<ChalkSessions>().ListSignInsAsync("u-bob", Ct));
        Assert.Single(await app.Services.GetRequiredService<ChalkSessions>().ListSignInsAsync("u-alice", Ct));
    }

    /// <summary>The same provider, its policy not named in the settings: nothing it says is proof, so nobody is let in.</summary>
    [Fact]
    public async Task A_policy_the_settings_do_not_name_is_no_proof()
    {
        await using var app = await fixture.StartAsync(("Oidc:AcrValues", "PingID_Always"));

        await new SampleHarness.Browser(app).SignInAsync("u-alice", secondFactor: true, expect: HttpStatusCode.Forbidden);

        Assert.Empty(await app.Services.GetRequiredService<ChalkSessions>().ListSignInsAsync("u-alice", Ct));
    }

    private static async Task<List<int>> DesksAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("select distinct [Desk] from [main].[trades]", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var desks = new List<int>();
        while (await reader.ReadAsync(Ct))
        {
            desks.Add(reader.GetInt32(0));
        }

        return desks;
    }
}
