using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sessions.Tests;

/// <summary>
/// The rules sessions keep whatever endpoint asks: what a key is and how many a person may hold, what proof a
/// sign-in must show, how long it lasts, and which address it counts for.
/// </summary>
public sealed class SessionTests
{
    private const string User = "alice@example.com";
    private static readonly Uri Page = new(World.SignInPage);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_is_256_random_bits_written_for_a_secret_scanner_and_kept_only_hashed()
    {
        using var world = new World();

        var one = await world.KeyAsync();
        var two = await world.KeyAsync();

        Assert.Matches("^cqk_[A-Za-z0-9_-]{43}$", one.Key);
        Assert.NotEqual(one.Key, two.Key);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(one.Key)), one.Record.Hash.ToArray());
        Assert.DoesNotContain(one.Key, one.ToString(), StringComparison.Ordinal);
        Assert.All(await world.Keys.ListAsync("alice", Ct), kept => Assert.DoesNotContain(one.Key, kept.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(one.Key, world.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_person_holds_at_most_MaxKeysPerSubject_and_may_revoke_any()
    {
        using var world = new World();
        var keys = new List<CreatedConnectionKey>();
        for (var i = 0; i < 5; i++)
        {
            keys.Add(await world.KeyAsync());
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.KeyAsync());
        Assert.True(await world.Sessions.RevokeKeyAsync("alice", keys[2].Record.Id, Ct));
        Assert.False(await world.Sessions.RevokeKeyAsync("mallory", keys[3].Record.Id, Ct));
        await world.KeyAsync();

        // An expired key counts no more than a revoked one.
        world.Clock.Advance(TimeSpan.FromDays(91));
        for (var i = 0; i < 5; i++)
        {
            await world.KeyAsync();
        }
    }

    [Theory]
    [InlineData(new[] { "pwd", "mfa" }, null, true)]
    [InlineData(new[] { "mfa" }, null, true)]
    [InlineData(new[] { "pwd" }, null, false)]
    [InlineData(new string[0], null, false)]
    [InlineData(new[] { "pwd" }, "urn:example:loa:3", true)]
    [InlineData(new[] { "pwd" }, "urn:example:loa:1", false)]
    [InlineData(new[] { "MFA" }, null, false)]
    public async Task A_sign_in_makes_a_session_only_with_the_required_proof(string[] amr, string? acr, bool accepted)
    {
        using var world = new World(new ChalkSessionOptions { SignInUrl = Page, RequiredAcr = ["urn:example:loa:3"] });
        var key = await world.KeyAsync();

        var signIn = await world.SignInAsync(amr: amr, acr: acr);
        var decision = await world.LogInAsync(User, key.Key, World.Home);

        Assert.Equal(accepted, signIn.Accepted);
        Assert.Equal(accepted ? null : LoginRefusal.RequirementNotMet, decision.Refusal);
        if (!accepted)
        {
            Assert.Contains("second factor", signIn.Refusal, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MaxSignInAge_asks_for_a_recent_auth_time()
    {
        using var world = new World(new ChalkSessionOptions { SignInUrl = Page, MaxSignInAge = TimeSpan.FromMinutes(10) });
        var now = world.Clock.GetUtcNow();

        Assert.False((await world.SignInAsync(authTime: null)).Accepted);
        Assert.False((await world.SignInAsync(authTime: now.AddMinutes(-11))).Accepted);
        Assert.True((await world.SignInAsync(authTime: now.AddMinutes(-9))).Accepted);
    }

    /// <summary>Eight hours from the sign-in, and never extended by use: a workbook on a timer would keep it for ever.</summary>
    [Fact]
    public async Task A_session_ends_eight_hours_after_the_sign_in_however_it_is_used()
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();
        var connection = (await world.LogInAsync(User, key.Key, World.Home)).Connection!;

        for (var hour = 0; hour < 8; hour++)
        {
            world.Clock.Advance(TimeSpan.FromMinutes(59));
            Assert.Null(await world.AgainAsync(connection, World.Home));
        }

        world.Clock.Advance(TimeSpan.FromMinutes(8));

        Assert.Contains(World.SignInPage, await world.AgainAsync(connection, World.Home), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_on_the_next_request_and_at_that_address_alone()
    {
        using var world = new World();
        var office = IPAddress.Parse("198.51.100.23");
        await world.SignInAsync();
        await world.SignInAsync(address: office);
        var key = await world.KeyAsync();
        var home = (await world.LogInAsync(User, key.Key, World.Home)).Connection!;
        var atWork = (await world.LogInAsync(User, key.Key, office)).Connection!;

        Assert.Equal(1, await world.Sessions.SignOutAsync("alice", World.Home, Ct));

        Assert.NotNull(await world.AgainAsync(home, World.Home));
        Assert.Null(await world.AgainAsync(atWork, office));
    }

    [Fact]
    public async Task A_new_sign_in_from_the_same_address_replaces_the_old_one()
    {
        using var world = new World();
        var first = await world.SignInAsync();

        var second = await world.SignInAsync();

        var kept = await world.Sessions.ListSignInsAsync("alice", Ct);
        Assert.NotNull(kept.Single(s => s.Id == first.Session!.Id).Ended);
        Assert.Null(kept.Single(s => s.Id == second.Session!.Id).Ended);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", 32, 128, true)]
    [InlineData("203.0.113.7", "203.0.113.9", 32, 128, false)]
    [InlineData("203.0.113.7", "203.0.113.9", 24, 128, true)]
    [InlineData("203.0.113.7", "203.0.114.7", 24, 128, false)]
    [InlineData("203.0.113.7", "::ffff:203.0.113.7", 32, 128, true)]
    [InlineData("2001:db8:1:2::10", "2001:db8:1:2::10", 32, 128, true)]
    [InlineData("2001:db8:1:2::10", "2001:db8:1:2:aaaa::11", 32, 128, false)]
    [InlineData("2001:db8:1:2::10", "2001:db8:1:2:aaaa::11", 32, 64, true)]
    [InlineData("2001:db8:1:2::10", "2001:db8:1:3::10", 32, 64, false)]
    [InlineData("203.0.113.7", "2001:db8:1:2::10", 32, 64, false)]
    // One machine by both its names for itself: a browser takes localhost for ::1, and Excel for 127.0.0.1.
    [InlineData("::1", "127.0.0.1", 32, 128, true)]
    [InlineData("127.0.0.1", "::1", 32, 128, true)]
    [InlineData("127.0.0.1", "203.0.113.7", 32, 128, false)]
    public async Task A_connection_must_come_from_where_its_owner_signed_in(string signedIn, string connects, int v4, int v6, bool admitted)
    {
        using var world = new World(new ChalkSessionOptions { SignInUrl = Page, IPv4PrefixLength = v4, IPv6PrefixLength = v6 });
        await world.SignInAsync(address: IPAddress.Parse(signedIn));
        var key = await world.KeyAsync();

        var decision = await world.LogInAsync(User, key.Key, IPAddress.Parse(connects));

        Assert.Equal(admitted ? null : LoginRefusal.RequirementNotMet, decision.Refusal);
    }

    [Fact]
    public async Task The_address_check_may_be_switched_off()
    {
        using var world = new World(new ChalkSessionOptions { SignInUrl = Page, CheckAddress = false });
        await world.SignInAsync();
        var key = await world.KeyAsync();

        Assert.Null((await world.LogInAsync(User, key.Key, IPAddress.Parse("198.51.100.23"))).Refusal);
    }

    [Fact]
    public async Task IPv6_failures_are_counted_per_64()
    {
        using var world = new World(maxFailures: 2);
        await world.SignInAsync(address: IPAddress.Parse("2001:db8:1:2::10"));
        var key = await world.KeyAsync();
        await world.LogInAsync(User, "cqk_wrong", IPAddress.Parse("2001:db8:1:2::1"));
        await world.LogInAsync(User, "cqk_wrong", IPAddress.Parse("2001:db8:1:2::2"));

        var refused = await world.LogInAsync(User, key.Key, IPAddress.Parse("2001:db8:1:2::10"));

        Assert.Equal(LoginRefusal.TooManyFailures, refused.Refusal);
    }

    /// <summary>
    /// A test and a production application may keep their keys and sign-ins in one database: each record names
    /// its environment, and what one made is not there for the other.
    /// </summary>
    [Fact]
    public async Task Two_environments_on_one_store_see_only_their_own()
    {
        var keys = new FaultyKeys();
        var signIns = new InMemorySignInStore();
        using var test = new World(new ChalkSessionOptions { SignInUrl = Page, Environment = "test" }, keys: keys, signIns: signIns);
        using var prod = new World(new ChalkSessionOptions { SignInUrl = Page, Environment = "prod" }, keys: keys, signIns: signIns);
        await test.SignInAsync();
        var key = await test.KeyAsync();
        var prodKey = await prod.KeyAsync();

        Assert.Null((await test.LogInAsync(User, key.Key, World.Home)).Refusal);
        Assert.Equal(LoginRefusal.NotIdentified, (await prod.LogInAsync(User, key.Key, World.Home)).Refusal);
        Assert.Equal(LoginRefusal.RequirementNotMet, (await prod.LogInAsync(User, prodKey.Key, World.Home)).Refusal);
        Assert.Equal(key.Record.Id, Assert.Single(await test.Sessions.ListKeysAsync("alice", Ct)).Id);
        Assert.False(await prod.Sessions.RevokeKeyAsync("alice", key.Record.Id, Ct));
    }

    [Fact]
    public void Options_out_of_range_are_refused_when_they_are_added()
    {
        ChalkSessionOptions[] wrong =
        [
            new() { SignInUrl = new Uri("/sign-in", UriKind.Relative) },
            new() { SignInUrl = Page, RequiredAmr = [], RequiredAcr = [] },
            new() { SignInUrl = Page, IPv4PrefixLength = 0 },
            new() { SignInUrl = Page, IPv6PrefixLength = 129 },
            new() { SignInUrl = Page, KeyLifetime = TimeSpan.Zero },
            new() { SignInUrl = Page, SessionLifetime = TimeSpan.Zero },
            new() { SignInUrl = Page, MaxKeysPerSubject = 0 },
            new() { SignInUrl = Page, MaxSignInAge = TimeSpan.Zero },
            new() { SignInUrl = Page, Environment = "no spaces" },
        ];

        Assert.All(wrong, options => Assert.Throws<ArgumentException>(() => new ServiceCollection().AddChalkSessions(options)));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection()
            .AddChalkSessions(new ChalkSessionOptions { SignInUrl = Page })
            .AddChalkSessions(new ChalkSessionOptions { SignInUrl = Page }));
    }

    /// <summary>What a host left out is said when it starts, and not to the first person who connects.</summary>
    [Theory]
    [InlineData(false, false, "", "AddChalkSessions")]
    [InlineData(true, false, "", "InMemoryConnectionKeyStore")]
    [InlineData(true, true, "prod", "one Environment")]
    public void A_host_whose_logins_need_sessions_it_did_not_add_is_refused(bool sessions, bool stores, string environment, string says)
    {
        var services = new ServiceCollection();
        if (sessions)
        {
            services.AddChalkSessions(new ChalkSessionOptions { SignInUrl = Page });
        }

        if (stores)
        {
            services.AddSingleton<IConnectionKeyStore, InMemoryConnectionKeyStore>().AddSingleton<ISignInStore, InMemorySignInStore>();
        }

        using var provider = services.BuildServiceProvider();
        var refused = Assert.Throws<InvalidOperationException>(() => new ConnectionAuthenticator(
            new ConnectionAuthentication { Identify = [new ConnectionKeyModule()], Require = [new LiveSignInRequirement()] }, environment, provider));

        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
    }
}
