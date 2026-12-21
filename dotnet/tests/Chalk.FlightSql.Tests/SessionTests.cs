using System.Net;
using System.Security.Cryptography;
using System.Text;
using Chalk.Client;
using Chalk.FlightSql.Sessions;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.FlightSql.Tests.Calls;

namespace Chalk.FlightSql.Tests;

/// <summary>
/// Sessions (design 92 §5): a long-lived connection key, let through only while its owner has a live
/// multi-factor sign-in, made from the same address. Each rule of the design is a test here.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SessionTests(SharedSidecar sidecar)
{
    private const string Statement = "SELECT Id FROM trades WHERE Id = 1";

    // ------------------------------------------------------------------ keys

    [Fact]
    public async Task A_key_is_256_random_bits_written_for_a_secret_scanner_and_kept_only_hashed()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);

        var one = await harness.KeyAsync();
        var two = await harness.KeyAsync();

        Assert.Matches("^cqk_[A-Za-z0-9_-]{43}$", one.Key);
        Assert.NotEqual(one.Key, two.Key);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(one.Key)), one.Record.Hash.ToArray());
        Assert.DoesNotContain(one.Key, one.ToString(), StringComparison.Ordinal);
        foreach (var kept in await harness.KeyStore.ListAsync("alice", Ct))
        {
            Assert.DoesNotContain(one.Key, kept.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(two.Key, kept.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_person_holds_at_most_MaxKeysPerSubject_and_may_revoke_any()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        var keys = new List<CreatedConnectionKey>();
        for (var i = 0; i < 5; i++)
        {
            keys.Add(await harness.KeyAsync());
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.KeyAsync());
        Assert.True(await harness.Sessions.RevokeKeyAsync("alice", keys[2].Record.Id, Ct));
        Assert.False(await harness.Sessions.RevokeKeyAsync("mallory", keys[3].Record.Id, Ct));
        await harness.KeyAsync();
        harness.Host.Clock.Advance(TimeSpan.FromDays(91));
        for (var i = 0; i < 5; i++)
        {
            await harness.KeyAsync();
        }
    }

    // ------------------------------------------------------------------ the handshake

    [Fact]
    public async Task A_key_with_a_live_sign_in_from_its_address_connects()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);

        var bearer = await harness.ConnectAsync();
        var (_, rows) = await ReadAsync(harness.Flight(bearer), await harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct));

        Assert.StartsWith("Bearer cqb_", bearer, StringComparison.Ordinal);
        Assert.Equal([1], Column(rows, "Id"));
    }

    /// <summary>
    /// Unknown, expired, revoked, or typed with another user name: one status and one message for all four,
    /// which says neither which nor the key.
    /// </summary>
    [Fact]
    public async Task A_bad_key_gets_one_refusal_that_does_not_say_which_part_was_wrong()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var revoked = await harness.KeyAsync();
        await harness.Sessions.RevokeKeyAsync("alice", revoked.Record.Id, Ct);
        var good = await harness.KeyAsync();
        var expiring = await harness.KeyAsync();

        var refusals = new List<RpcException>
        {
            await FailsAsync(() => harness.HandshakeAsync("alice@example.com", "cqk_" + new string('A', 43))),
            await FailsAsync(() => harness.HandshakeAsync("alice@example.com", revoked.Key)),
            await FailsAsync(() => harness.HandshakeAsync("bob@example.com", good.Key)),
            await FailsAsync(() => harness.HandshakeAsync("alice@example.com", "not a key")),
        };
        harness.Host.Clock.Advance(TimeSpan.FromDays(90));
        await harness.SignInAsync();
        refusals.Add(await FailsAsync(() => harness.HandshakeAsync("alice@example.com", expiring.Key)));

        Assert.All(refusals, r =>
        {
            Assert.Equal(StatusCode.Unauthenticated, r.StatusCode);
            Assert.Equal("The user name or connection key was not accepted.", r.Status.Detail);
        });
        AssertNoKeyIn(harness, refusals);
    }

    [Fact]
    public async Task A_right_key_without_a_live_sign_in_is_told_where_to_sign_in()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        var key = await harness.KeyAsync();

        var refused = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Equal($"Sign in at {SessionHarness.SignInPage}, then refresh.", refused.Status.Detail);
        // The key was right: asking again is not guessing, and never exhausts the address.
        for (var i = 0; i < 12; i++)
        {
            await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key));
        }

        await harness.SignInAsync();
        await harness.HandshakeAsync("alice@example.com", key.Key);
    }

    [Fact]
    public async Task Basic_not_over_TLS_is_refused_before_the_key_is_read()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();

        var refused = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key, tls: false));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("only over TLS", refused.Status.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Host.Log.Lines, l => l.Text.Contains("handshake", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_development_switch_allows_Basic_not_over_TLS()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, allowInsecureTransport: true);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();

        await harness.HandshakeAsync("alice@example.com", key.Key, tls: false);
    }

    /// <summary>
    /// The ODBC driver's <c>token</c> property sends the key as a bearer: refused, at the handshake and on any
    /// call, never repeating the key. The driver repeats a refused token in its own error text, so the key is
    /// no longer a secret: the server revokes it there and then, and says so.
    /// </summary>
    [Fact]
    public async Task A_key_presented_as_a_bearer_is_refused_and_revoked()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var open = await harness.HandshakeAsync("alice@example.com", key.Key);

        var atHandshake = await FailsAsync(() => harness.HandshakeWithAsync("Bearer " + key.Key));
        var onACall = await FailsAsync(() => harness.Sql("Bearer " + key.Key).ExecuteAsync(Statement, cancellationToken: Ct));

        foreach (var refused in new[] { atHandshake, onACall })
        {
            Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
            Assert.Contains("has been revoked", refused.Status.Detail, StringComparison.Ordinal);
            Assert.Contains("as the password", refused.Status.Detail, StringComparison.Ordinal);
        }

        var record = Assert.Single(await harness.Sessions.ListKeysAsync("alice", Ct));
        Assert.NotNull(record.Revoked);

        // The key is dead everywhere: as the password, and for the connection it had already opened.
        var asPassword = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key));
        Assert.Equal(StatusCode.Unauthenticated, asPassword.StatusCode);
        Assert.Equal("The user name or connection key was not accepted.", asPassword.Status.Detail);
        var onTheOpenConnection = await FailsAsync(() => harness.Sql(open).ExecuteAsync(Statement, cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, onTheOpenConnection.StatusCode);

        // Revoked once, and logged once, with the key's identifier and never the key.
        var revocation = Assert.Single(harness.Host.Log.Lines, l => l.Text.Contains("presented as a bearer", StringComparison.Ordinal) && l.Text.Contains("has been revoked", StringComparison.Ordinal));
        Assert.Contains(record.Id, revocation.Text, StringComparison.Ordinal);
        AssertNoKeyIn(harness, [atHandshake, onACall, asPassword, onTheOpenConnection]);
    }

    /// <summary>
    /// A key the server never issued, sent as a bearer, revokes nothing: it is told to use the password, and
    /// counts as a failed handshake from its address, so that guesses cannot be looked up without end.
    /// </summary>
    [Fact]
    public async Task An_unknown_key_presented_as_a_bearer_counts_as_a_failed_handshake()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            MaxFailedHandshakes = 2,
        });
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var unknown = "cqk_" + new string('A', 43);

        for (var i = 0; i < 2; i++)
        {
            var refused = await FailsAsync(() => harness.HandshakeWithAsync("Bearer " + unknown));
            Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
            Assert.Contains("only as the password", refused.Status.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("revoked", refused.Status.Detail, StringComparison.Ordinal);
        }

        // Past the limit the address is refused at the handshake, and a key sent as a bearer is not looked
        // up, so it is not revoked either.
        Assert.Equal(StatusCode.ResourceExhausted, (await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key))).StatusCode);
        var pastTheLimit = await FailsAsync(() => harness.HandshakeWithAsync("Bearer " + key.Key));
        Assert.Equal(StatusCode.Unauthenticated, pastTheLimit.StatusCode);
        Assert.Contains("only as the password", pastTheLimit.Status.Detail, StringComparison.Ordinal);
        Assert.Null(Assert.Single(await harness.Sessions.ListKeysAsync("alice", Ct)).Revoked);
        AssertNoKeyIn(harness, [pastTheLimit]);
    }

    /// <summary>A key store that fails while a key sent as a bearer is checked refuses the call: closed, never open.</summary>
    [Fact]
    public async Task A_key_presented_as_a_bearer_is_refused_when_the_key_store_fails()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        var keys = new Faulty<IConnectionKeyStore>(new InMemoryConnectionKeyStore());
        await using var harness = await SessionHarness.StartAsync(engine, keys: keys.Store());
        await harness.SignInAsync();
        var key = await harness.KeyAsync();

        keys.Failing = true;
        var refused = await FailsAsync(() => harness.HandshakeWithAsync("Bearer " + key.Key));

        Assert.Equal(StatusCode.Internal, refused.StatusCode);
        Assert.Contains("correlation id", refused.Status.Detail, StringComparison.Ordinal);
        AssertNoKeyIn(harness, [refused]);
    }

    [Fact]
    public async Task A_caller_the_host_gives_no_context_is_refused_at_the_handshake()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(
            engine,
            contextFor: (caller, _) => ValueTask.FromResult(caller.Subject == "alice" ? RequestContext.Empty.With("tenant", caller.User.FindFirst("tenant")!.Value) : null));
        await harness.SignInAsync("bob");
        var bobs = await harness.KeyAsync("bob");

        var refused = await FailsAsync(() => harness.HandshakeAsync("bob@example.com", bobs.Key));
        var alice = await harness.ConnectAsync("alice");

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        await harness.Sql(alice).ExecuteAsync(Statement, cancellationToken: Ct);
    }

    // ------------------------------------------------------------------ the proof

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
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            RequiredAcr = ["urn:example:loa:3"],
        });
        var key = await harness.KeyAsync();

        var signIn = await harness.SignInAsync(amr: amr, acr: acr);

        Assert.Equal(accepted, signIn.Accepted);
        Assert.Equal(accepted, signIn.Refusal is null);
        if (accepted)
        {
            await harness.HandshakeAsync("alice@example.com", key.Key);
        }
        else
        {
            Assert.Contains("second factor", signIn.Refusal!, StringComparison.Ordinal);
            Assert.Equal(StatusCode.FailedPrecondition, (await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key))).StatusCode);
        }
    }

    [Fact]
    public async Task MaxSignInAge_asks_for_a_recent_auth_time()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            MaxSignInAge = TimeSpan.FromMinutes(10),
        });
        var now = harness.Host.Clock.GetUtcNow();

        Assert.False((await harness.SignInAsync(authTime: null)).Accepted);
        Assert.False((await harness.SignInAsync(authTime: now.AddMinutes(-11))).Accepted);
        Assert.True((await harness.SignInAsync(authTime: now.AddMinutes(-9))).Accepted);
    }

    // ------------------------------------------------------------------ the session's life

    /// <summary>Absolute: eight hours from the sign-in, never extended by use; the next call after it is refused.</summary>
    [Fact]
    public async Task A_session_ends_eight_hours_after_the_sign_in_however_it_is_used()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        var bearer = await harness.ConnectAsync();

        for (var hour = 0; hour < 8; hour++)
        {
            harness.Host.Clock.Advance(TimeSpan.FromMinutes(59));
            await harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct);
        }

        harness.Host.Clock.Advance(TimeSpan.FromMinutes(8));
        var refused = await FailsAsync(() => harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct));
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains(SessionHarness.SignInPage, refused.Status.Detail, StringComparison.Ordinal);
    }

    /// <summary>A session's end takes effect on the next call: a result already streaming finishes.</summary>
    [Fact]
    public async Task A_result_streaming_when_the_session_ends_finishes()
    {
        var valve = new LimitTests.Valve(pauseAt: 8);
        await using var engine = await LimitTests.GaugeEngineAsync(sidecar, valve);
        await using var harness = await SessionHarness.StartAsync(engine);
        var bearer = await harness.ConnectAsync();
        var info = await harness.Sql(bearer).ExecuteAsync("SELECT Id, Value FROM gauge", cancellationToken: Ct);
        var call = harness.Flight(bearer).GetStream(Assert.Single(info.Endpoints).Ticket);
        Assert.True(await call.ResponseStream.MoveNext(Ct));
        await valve.Paused.Task.WaitAsync(Ct);

        await harness.Sessions.SignOutAsync("alice", IPAddress.Parse(SessionHarness.Home), Ct);
        valve.Open();
        var rows = call.ResponseStream.Current.Length;
        while (await call.ResponseStream.MoveNext(Ct))
        {
            rows += call.ResponseStream.Current.Length;
        }

        Assert.Equal(LimitTests.Total, rows);
        Assert.Equal(StatusCode.FailedPrecondition, (await FailsAsync(() => harness.Sql(bearer).ExecuteAsync("SELECT Id FROM gauge WHERE Id = 1", cancellationToken: Ct))).StatusCode);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_on_the_next_call()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        var bearer = await harness.ConnectAsync();
        await harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct);

        Assert.Equal(1, await harness.Sessions.SignOutAsync("alice", IPAddress.Parse(SessionHarness.Home), Ct));

        Assert.Equal(StatusCode.FailedPrecondition, (await FailsAsync(() => harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct))).StatusCode);
    }

    /// <summary>Signing in again replaces the session at that address, and a bearer of the old one is refused.</summary>
    [Fact]
    public async Task A_new_sign_in_from_the_same_address_ends_the_old_session()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var first = await harness.HandshakeAsync("alice@example.com", key.Key);

        await harness.SignInAsync();
        var second = await harness.HandshakeAsync("alice@example.com", key.Key);

        Assert.Equal(StatusCode.FailedPrecondition, (await FailsAsync(() => harness.Sql(first).ExecuteAsync(Statement, cancellationToken: Ct))).StatusCode);
        await harness.Sql(second).ExecuteAsync(Statement, cancellationToken: Ct);
    }

    [Fact]
    public async Task A_revoked_key_ends_its_connections_on_the_next_call()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var bearer = await harness.HandshakeAsync("alice@example.com", key.Key);

        await harness.Sessions.RevokeKeyAsync("alice", key.Record.Id, Ct);
        var refused = await FailsAsync(() => harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
        Assert.Equal("The user name or connection key was not accepted.", refused.Status.Detail);
    }

    [Fact]
    public async Task An_altered_bearer_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        var bearer = await harness.ConnectAsync();
        var altered = bearer[..^4] + (bearer[^4] == 'A' ? "B" : "A") + bearer[^3..];

        var refused = await FailsAsync(() => harness.Sql(altered).ExecuteAsync(Statement, cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
    }

    /// <summary>
    /// A ticket or a statement handle belongs to the connection it was issued on: another connection of the
    /// same person, from the same address, is refused it.
    /// </summary>
    [Fact]
    public async Task A_handle_from_another_connection_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var one = await harness.HandshakeAsync("alice@example.com", key.Key);
        var two = await harness.HandshakeAsync("alice@example.com", key.Key);
        var info = await harness.Sql(one).ExecuteAsync(Statement, cancellationToken: Ct);

        var refused = await FailsAsync(() => ReadAsync(harness.Flight(two), info));

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        await ReadAsync(harness.Flight(one), info);
    }

    // ------------------------------------------------------------------ the address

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
    public async Task A_connection_must_come_from_where_its_owner_signed_in(string signedIn, string connects, int v4, int v6, bool admitted)
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            IPv4PrefixLength = v4,
            IPv6PrefixLength = v6,
        });
        await harness.SignInAsync(address: signedIn);
        var key = await harness.KeyAsync();

        if (admitted)
        {
            var bearer = await harness.HandshakeAsync("alice@example.com", key.Key, connects);
            await harness.Sql(bearer, connects).ExecuteAsync(Statement, cancellationToken: Ct);
        }
        else
        {
            var refused = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key, connects));
            Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        }
    }

    /// <summary>A bearer taken to another network is refused there, even while its owner is signed in.</summary>
    [Fact]
    public async Task A_bearer_used_from_another_address_is_refused()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        var bearer = await harness.ConnectAsync();

        var refused = await FailsAsync(() => harness.Sql(bearer, "198.51.100.23").ExecuteAsync(Statement, cancellationToken: Ct));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        await harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct);
    }

    [Fact]
    public async Task The_address_check_may_be_switched_off()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            CheckAddress = false,
        });
        await harness.SignInAsync();
        var key = await harness.KeyAsync();

        var bearer = await harness.HandshakeAsync("alice@example.com", key.Key, "198.51.100.23");
        await harness.Sql(bearer, "192.0.2.1").ExecuteAsync(Statement, cancellationToken: Ct);
    }

    /// <summary>
    /// Behind a proxy, ASP.NET Core's forwarded-headers middleware, told its known proxies, supplies the
    /// client's address and whether the outer hop was TLS; the endpoint reads no header itself. A proxy it was
    /// not told of is not believed.
    /// </summary>
    [Fact]
    public async Task Behind_a_known_proxy_the_forwarded_address_and_scheme_are_the_callers()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, beforeMap: app =>
        {
            var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
            forwarded.KnownProxies.Add(IPAddress.Parse("10.0.0.5"));
            app.UseForwardedHeaders(forwarded);
        });
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice@example.com:" + key.Key));
        var through = new Dictionary<string, string> { ["x-forwarded-for"] = SessionHarness.Home, ["x-forwarded-proto"] = "https" };

        var known = harness.Host.Flight(subject: null, address: "10.0.0.5", tls: false, headers: through);
        var call = known.Handshake(new Grpc.Core.Metadata { { "authorization", basic } });
        await call.RequestStream.CompleteAsync();
        while (await call.ResponseStream.MoveNext(Ct))
        {
        }

        Assert.StartsWith("Bearer ", (await call.ResponseHeadersAsync).GetValue("authorization"), StringComparison.Ordinal);

        var unknown = harness.Host.Flight(subject: null, address: "10.0.0.6", tls: false, headers: through);
        var refusedCall = unknown.Handshake(new Grpc.Core.Metadata { { "authorization", basic } });
        await refusedCall.RequestStream.CompleteAsync();
        var refused = await FailsAsync(() => refusedCall.ResponseStream.MoveNext(Ct));
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("only over TLS", refused.Status.Detail, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ failures

    [Fact]
    public async Task Failed_handshakes_are_counted_per_address_and_refused_past_the_limit()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            MaxFailedHandshakes = 3,
        });
        await harness.SignInAsync();
        await harness.SignInAsync(address: "198.51.100.23");
        var key = await harness.KeyAsync();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(StatusCode.Unauthenticated, (await FailsAsync(() => harness.HandshakeAsync("alice@example.com", "cqk_wrong"))).StatusCode);
        }

        var exhausted = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key));
        Assert.Equal(StatusCode.ResourceExhausted, exhausted.StatusCode);
        await harness.HandshakeAsync("alice@example.com", key.Key, "198.51.100.23");

        harness.Host.Clock.Advance(TimeSpan.FromMinutes(15));
        await harness.SignInAsync();
        await harness.HandshakeAsync("alice@example.com", key.Key);
    }

    [Fact]
    public async Task IPv6_failures_are_counted_per_64()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine, new ChalkSessionOptions
        {
            SignInUrl = new Uri(SessionHarness.SignInPage),
            MaxFailedHandshakes = 2,
            IPv6PrefixLength = 64,
        });
        await harness.SignInAsync(address: "2001:db8:1:2::10");
        var key = await harness.KeyAsync();

        await FailsAsync(() => harness.HandshakeAsync("alice@example.com", "cqk_wrong", "2001:db8:1:2::1"));
        await FailsAsync(() => harness.HandshakeAsync("alice@example.com", "cqk_wrong", "2001:db8:1:2::2"));

        Assert.Equal(StatusCode.ResourceExhausted, (await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key, "2001:db8:1:2::10"))).StatusCode);
    }

    /// <summary>A store that fails refuses the connection: closed, never open.</summary>
    [Fact]
    public async Task A_store_that_throws_fails_closed()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        var keys = new Faulty<IConnectionKeyStore>(new InMemoryConnectionKeyStore());
        var signIns = new Faulty<ISignInStore>(new InMemorySignInStore());
        await using var harness = await SessionHarness.StartAsync(engine, keys: keys.Store(), signIns: signIns.Store());
        var bearer = await harness.ConnectAsync();
        var key = await harness.KeyAsync();

        keys.Failing = true;
        var atHandshake = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key));
        var onACall = await FailsAsync(() => harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct));
        keys.Failing = false;
        signIns.Failing = true;
        var signInsFail = await FailsAsync(() => harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct));
        var handshakeSignInsFail = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", key.Key));
        signIns.Failing = false;

        Assert.All([atHandshake, onACall, signInsFail, handshakeSignInsFail], r =>
        {
            Assert.Equal(StatusCode.Internal, r.StatusCode);
            Assert.DoesNotContain("store is down", r.Status.Detail, StringComparison.Ordinal);
        });
        await harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct);
    }

    // ------------------------------------------------------------------ the log

    /// <summary>
    /// Every handshake, accepted or refused, is logged with the subject, the key's identifier, the address and
    /// the reason; and no log line, no message and no trailer ever holds a key.
    /// </summary>
    [Fact]
    public async Task Handshakes_are_logged_and_no_key_ever_is()
    {
        await using var engine = await Desk.EngineAsync(sidecar);
        await using var harness = await SessionHarness.StartAsync(engine);
        await harness.SignInAsync();
        var key = await harness.KeyAsync();
        var revoked = await harness.KeyAsync();
        await harness.Sessions.RevokeKeyAsync("alice", revoked.Record.Id, Ct);

        var bearer = await harness.HandshakeAsync("alice@example.com", key.Key);
        await harness.Sql(bearer).ExecuteAsync(Statement, cancellationToken: Ct);
        var refused = await FailsAsync(() => harness.HandshakeAsync("alice@example.com", revoked.Key));

        var accepted = Assert.Single(harness.Host.Log.Lines, l => l.Text.StartsWith("handshake accepted", StringComparison.Ordinal));
        Assert.Contains("alice", accepted.Text, StringComparison.Ordinal);
        Assert.Contains(key.Record.Id, accepted.Text, StringComparison.Ordinal);
        Assert.Contains(SessionHarness.Home, accepted.Text, StringComparison.Ordinal);
        var refusedLine = Assert.Single(harness.Host.Log.Lines, l => l.Text.StartsWith("handshake refused", StringComparison.Ordinal));
        Assert.Contains(revoked.Record.Id, refusedLine.Text, StringComparison.Ordinal);
        Assert.Contains("revoked", refusedLine.Text, StringComparison.Ordinal);
        AssertNoKeyIn(harness, [refused]);
        Assert.DoesNotContain(bearer["Bearer ".Length..], harness.Host.Log.All, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ registration

    [Fact]
    public void Session_options_out_of_range_are_refused_at_registration()
    {
        var url = new Uri(SessionHarness.SignInPage);
        ChalkSessionOptions[] wrong =
        [
            new() { SignInUrl = new Uri("/sign-in", UriKind.Relative) },
            new() { SignInUrl = url, RequiredAmr = [], RequiredAcr = [] },
            new() { SignInUrl = url, IPv4PrefixLength = 0 },
            new() { SignInUrl = url, IPv6PrefixLength = 129 },
            new() { SignInUrl = url, KeyLifetime = TimeSpan.Zero },
            new() { SignInUrl = url, SessionLifetime = TimeSpan.Zero },
            new() { SignInUrl = url, MaxKeysPerSubject = 0 },
            new() { SignInUrl = url, MaxFailedHandshakes = 0 },
            new() { SignInUrl = url, MaxSignInAge = TimeSpan.Zero },
        ];

        foreach (var options in wrong)
        {
            Assert.Throws<ArgumentException>(() => new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddAuthentication().AddChalkSessions(options));
        }
    }

    [Fact]
    public async Task Sessions_without_stores_are_refused_when_the_endpoint_is_mapped()
    {
        await using var engine = await Desk.EngineAsync(sidecar);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => EndpointHost.StartAsync(
            engine,
            new ChalkFlightSqlOptions { AuthenticationSchemes = [ChalkSessionDefaults.AuthenticationScheme] },
            services: s => s.AddAuthentication().AddChalkSessions(new ChalkSessionOptions { SignInUrl = new Uri(SessionHarness.SignInPage) })));

        Assert.Contains("InMemoryConnectionKeyStore", refused.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------

    private static void AssertNoKeyIn(SessionHarness harness, IEnumerable<RpcException> refusals)
    {
        foreach (var key in harness.Keys)
        {
            Assert.DoesNotContain(key, harness.Host.Log.All, StringComparison.Ordinal);
            foreach (var refusal in refusals)
            {
                Assert.DoesNotContain(key, refusal.Status.Detail, StringComparison.Ordinal);
                Assert.DoesNotContain(key, refusal.Message, StringComparison.Ordinal);
                Assert.All(refusal.Trailers, t => Assert.DoesNotContain(key, t.Value ?? string.Empty, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>A store that fails on demand, as a database that is down does.</summary>
    private sealed class Faulty<T>(T inner)
        where T : class
    {
        public volatile bool Failing;

        public T Store()
        {
            var proxy = System.Reflection.DispatchProxy.Create<T, Proxy>();
            ((Proxy)(object)proxy).Init(inner, this);
            return proxy;
        }

        public class Proxy : System.Reflection.DispatchProxy
        {
            private T? _inner;
            private Faulty<T>? _owner;

            public void Init(T inner, Faulty<T> owner)
            {
                _inner = inner;
                _owner = owner;
            }

            protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
                _owner!.Failing
                    ? throw new InvalidOperationException("the store is down")
                    : targetMethod!.Invoke(_inner, args);
        }
    }
}
