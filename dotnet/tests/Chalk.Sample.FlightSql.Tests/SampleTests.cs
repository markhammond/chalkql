using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Apache.Arrow;
using Apache.Arrow.Flight;
using Apache.Arrow.Flight.Client;
using Apache.Arrow.Flight.Sql.Client;
using Chalk.FlightSql.Sessions;
using Chalk.TestKit;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sample.FlightSql.Tests;

/// <summary>
/// The sample host (design 92 §5.6, §8 step 4): the reference provider starts only in Development and on
/// loopback; and on ASP.NET Core's in-memory server, a person signs in with a second factor, creates a key,
/// and Excel's handshake with it reads their own desk's trades.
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
    [InlineData("https://localhost:5443")]
    [InlineData("https://127.0.0.1:5443")]
    [InlineData("https://[::1]:5443")]
    [InlineData("http://localhost:5000;https://localhost:5443")]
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
    /// The whole path a person takes: sign in at the page through the provider, with the second step;
    /// create a key; and Excel connects with it, reading their own desk's trades and no one else's.
    /// </summary>
    [Fact]
    public async Task A_person_signs_in_with_a_second_factor_creates_a_key_and_Excel_reads_their_desk()
    {
        await using var app = await fixture.StartAsync();

        var bearer = await SampleHarness.ConnectAsync(app, "u-alice", "alice@example.com");
        var sql = new FlightSqlClient(SampleHarness.Flight(app, bearer));
        var info = await sql.ExecuteAsync("SELECT DISTINCT Desk FROM trades", cancellationToken: Ct);
        var desks = new List<int>();
        await foreach (var batch in sql.DoGetAsync(info.Endpoints[0].Ticket, cancellationToken: Ct))
        {
            var column = (Int32Array)batch.Column(0);
            desks.AddRange(Enumerable.Range(0, batch.Length).Select(i => column.GetValue(i)!.Value));
        }

        Assert.Equal([1], desks);
    }

    /// <summary>
    /// Carol has no desk, so the host's delegate gives her no request context. She signs in and creates a key,
    /// and her connection is refused at the handshake, not at her first query, without repeating the key.
    /// </summary>
    [Fact]
    public async Task A_person_the_host_gives_no_context_is_refused_at_the_handshake()
    {
        await using var app = await fixture.StartAsync();
        var key = await SampleHarness.CreateKeyAsync(app, "u-carol");

        var refused = await Assert.ThrowsAsync<RpcException>(() => SampleHarness.HandshakeAsync(app, "carol@example.com", key));

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Equal("The server gives this caller no request context, so nothing can be run for it.", refused.Status.Detail);
        Assert.DoesNotContain(key, refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_without_the_second_factor_makes_no_session()
    {
        await using var app = await fixture.StartAsync();
        var browser = new SampleHarness.Browser(app.GetTestServer());

        var refused = await browser.SignInAsync("u-bob", secondFactor: false, expect: HttpStatusCode.Forbidden);

        Assert.Contains("second factor", refused, StringComparison.Ordinal);
        Assert.Empty(await app.Services.GetRequiredService<ChalkSessions>().ListSignInsAsync("u-bob", Ct));
    }
}
