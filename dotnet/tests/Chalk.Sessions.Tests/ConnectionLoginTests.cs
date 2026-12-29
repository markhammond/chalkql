using System.Net;

namespace Chalk.Sessions.Tests;

/// <summary>
/// A connection's login by connection key with a live sign-in required, and the check before each of its
/// requests, as an endpoint of any protocol asks its modules for them: who is let in, who is
/// refused and in what words, and what is logged.
/// </summary>
public sealed class ConnectionLoginTests
{
    private const string SignInFirst = "Sign in at https://chalk.example/sign-in, then refresh.";
    private const string NotAccepted = "The user name or connection key was not accepted.";
    private static readonly IPAddress Home = World.Home;
    private static readonly IPAddress Elsewhere = IPAddress.Parse("198.51.100.9");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_with_a_live_sign_in_from_the_address_is_let_in()
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();

        var decision = await world.LogInAsync("alice@example.com", key.Key, Home);

        Assert.Null(decision.Message);
        Assert.Equal("alice", decision.Connection!.Subject);
        Assert.Equal("connection key", decision.Connection.Module);
        Assert.Equal(key.Record.Id, decision.Connection.Identity.By);
        Assert.Equal("alice", world.Seen!.FindFirst("sub")!.Value);
        Assert.Equal("alice@example.com", world.Seen.Identity!.Name);
        Assert.Equal("t-alice", world.Seen.FindFirst("tenant")!.Value);
        Assert.Contains("connection let in for subject alice, identified by connection key", world.Log.All, StringComparison.Ordinal);
        Assert.NotNull((await world.Keys.FindAsync(key.Record.Id, Ct))!.LastUsed);
    }

    /// <summary>
    /// A key that is unknown, revoked or expired, or typed with a user name that is not its owner's, is
    /// refused in one message, so that a guess learns nothing; the log says which it was, and never the key.
    /// </summary>
    [Theory]
    [InlineData("unknown")]
    [InlineData("not a key")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("another's user name")]
    public async Task A_key_that_is_not_good_is_refused_in_one_message(string what)
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();
        var presented = key.Key;
        var userName = "alice@example.com";
        switch (what)
        {
            case "unknown":
                presented = key.Key[..^4] + (key.Key.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA");
                break;
            case "not a key":
                presented = "hunter2";
                break;
            case "revoked":
                Assert.True(await world.Sessions.RevokeKeyAsync("alice", key.Record.Id, Ct));
                break;
            case "expired":
                world.Clock.Advance(TimeSpan.FromDays(91));
                await world.SignInAsync();
                break;
            default:
                userName = "bob@example.com";
                break;
        }

        var decision = await world.LogInAsync(userName, presented, Home);

        Assert.Null(decision.Connection);
        Assert.Equal(LoginRefusal.NotIdentified, decision.Refusal);
        Assert.Equal(NotAccepted, decision.Message);
        Assert.Contains("connection refused", world.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain(key.Key, world.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain(presented, world.Log.All, StringComparison.Ordinal);
    }

    /// <summary>The key is right, and its owner has not signed in, or not from here: told where to sign in, and the key is not counted as wrong.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_right_key_without_a_live_sign_in_from_the_address_is_told_to_sign_in(bool signedInElsewhere)
    {
        using var world = new World(maxFailures: 1);
        if (signedInElsewhere)
        {
            await world.SignInAsync(address: Elsewhere);
        }

        var key = await world.KeyAsync();

        var first = await world.LogInAsync("alice@example.com", key.Key, Home);
        var second = await world.LogInAsync("alice@example.com", key.Key, Home);

        Assert.Equal(LoginRefusal.RequirementNotMet, first.Refusal);
        Assert.Equal(SignInFirst, first.Message);
        // One failure is all this address may have, and a right key is not one.
        Assert.Equal(LoginRefusal.RequirementNotMet, second.Refusal);
    }

    /// <summary>Past the limit an address is refused unread, a right key included, until its window has passed.</summary>
    [Fact]
    public async Task An_address_that_fails_too_often_is_refused_unread()
    {
        using var world = new World(maxFailures: 2);
        await world.SignInAsync();
        var key = await world.KeyAsync();
        await world.LogInAsync("alice@example.com", "cqk_" + new string('x', 43), Home);
        await world.LogInAsync("alice@example.com", "cqk_" + new string('y', 43), Home);
        var lookups = world.Keys.Lookups;

        var refused = await world.LogInAsync("alice@example.com", key.Key, Home);
        var lookupsAfter = world.Keys.Lookups;
        var fromElsewhere = await world.LogInAsync("alice@example.com", "cqk_" + new string('z', 43), Elsewhere);
        world.Clock.Advance(TimeSpan.FromMinutes(16));
        var later = await world.LogInAsync("alice@example.com", key.Key, Home);

        Assert.Equal(LoginRefusal.TooManyFailures, refused.Refusal);
        Assert.Contains("Too many sign-ins", refused.Message, StringComparison.Ordinal);
        Assert.Equal(LoginRefusal.NotIdentified, fromElsewhere.Refusal);
        Assert.Equal(lookups, lookupsAfter);
        Assert.NotNull(later.Connection);
    }

    /// <summary>The endpoint's own check is asked before the login is counted as made, and its words are the refusal.</summary>
    [Fact]
    public async Task The_endpoints_own_check_can_refuse_a_caller_the_modules_would_let_in()
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();
        world.Admits = "The server gives this caller no request context, so nothing can be run for it.";

        var decision = await world.LogInAsync("alice@example.com", key.Key, Home);

        Assert.Null(decision.Connection);
        Assert.Equal(LoginRefusal.NotAdmitted, decision.Refusal);
        Assert.StartsWith("The server gives this caller no request context", decision.Message, StringComparison.Ordinal);
        Assert.Null((await world.Keys.FindAsync(key.Record.Id, Ct))!.LastUsed);
        Assert.DoesNotContain("connection let in", world.Log.All, StringComparison.Ordinal);
    }

    /// <summary>A store that fails refuses the login, with an identifier to find the failure by: it is never let through.</summary>
    [Fact]
    public async Task A_store_that_fails_refuses_the_login()
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();
        world.Keys.Fail = new InvalidOperationException("the key database is at db-internal-7");

        var decision = await world.LogInAsync("alice@example.com", key.Key, Home);

        Assert.Null(decision.Connection);
        Assert.Equal(LoginRefusal.CheckFailed, decision.Refusal);
        Assert.Contains("correlation id", decision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("db-internal-7", decision.Message, StringComparison.Ordinal);
        Assert.Contains("db-internal-7", world.Log.All, StringComparison.Ordinal);
    }

    /// <summary>
    /// Before each request the connection is checked again: its key, its owner's sign-in and the address. What
    /// ends takes effect on the next request, and a new sign-in makes the same connection good again, so a
    /// client that pools its connections has nothing to reset. A revoked key ends it for good.
    /// </summary>
    [Fact]
    public async Task A_connection_is_good_while_its_key_and_a_sign_in_are()
    {
        using var world = new World();
        var signIn = await world.SignInAsync();
        var key = await world.KeyAsync();
        var connection = (await world.LogInAsync("alice@example.com", key.Key, Home)).Connection!;

        Assert.Null(await world.AgainAsync(connection, Home));
        Assert.Equal(SignInFirst, await world.AgainAsync(connection, Elsewhere));

        Assert.True(await world.Sessions.EndSignInAsync("alice", signIn.Session!.Id, Ct));
        Assert.Equal(SignInFirst, await world.AgainAsync(connection, Home));
        Assert.Contains("live sign-in: no live sign-in from this address", world.Log.All, StringComparison.Ordinal);

        await world.SignInAsync();
        Assert.Null(await world.AgainAsync(connection, Home));

        Assert.True(await world.Sessions.RevokeKeyAsync("alice", key.Record.Id, Ct));
        Assert.Equal(NotAccepted, await world.AgainAsync(connection, Home));
        await world.SignInAsync();
        Assert.Equal(NotAccepted, await world.AgainAsync(connection, Home));
    }

    [Fact]
    public async Task A_connection_ends_when_its_sign_in_runs_out()
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();
        var connection = (await world.LogInAsync("alice@example.com", key.Key, Home)).Connection!;

        world.Clock.Advance(TimeSpan.FromHours(7));
        var before = await world.AgainAsync(connection, Home);
        world.Clock.Advance(TimeSpan.FromHours(2));
        var after = await world.AgainAsync(connection, Home);

        Assert.Null(before);
        Assert.Equal(SignInFirst, after);
    }

    [Fact]
    public async Task A_store_that_fails_refuses_the_request()
    {
        using var world = new World();
        await world.SignInAsync();
        var key = await world.KeyAsync();
        var connection = (await world.LogInAsync("alice@example.com", key.Key, Home)).Connection!;
        world.Keys.Fail = new InvalidOperationException("the key database is at db-internal-7");

        var refused = await world.AgainAsync(connection, Home);

        Assert.NotNull(refused);
        Assert.Contains("correlation id", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("db-internal-7", refused, StringComparison.Ordinal);
    }
}
