using System.Net;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sessions;
using Chalk.TestKit;
using Chalk.Tests.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Signing in as a deployment has it, through Microsoft's SQL Server client: by connection key, or by the
/// person's Windows sign-in with nothing typed, and in both with a live sign-in required beside it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class SignInTests(SharedSidecar sidecar)
{
    private const string Page = "https://chalk.example/sign-in";
    private const string SignInFirst = "Sign in at https://chalk.example/sign-in, then refresh.";

    [Fact]
    public async Task A_connection_key_works_while_its_owner_is_signed_in()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, new ConnectionKeyModule());
        var sessions = host.Services.GetRequiredService<ChalkSessions>();
        var key = await sessions.CreateKeyAsync("alice", TdsHost.User, "laptop", Ct);

        var before = await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: key.Key));
        var signIn = await SignInAsync(sessions);
        await using var connection = await host.OpenAsync(password: key.Key);
        var rows = await TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Id] = 1");

        // A right key without a sign-in is no reason to ask for another password: the number is not a failed login's.
        Assert.Equal(50_000, before.Number);
        Assert.Contains(SignInFirst, before.Message, StringComparison.Ordinal);
        Assert.Equal([1], Assert.Single(rows));

        // The sign-in ends, and the connection with it, until the person signs in again.
        Assert.True(await sessions.EndSignInAsync("alice", signIn.Session!.Id, Ct));
        var ended = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "select [Id] from [main].[trades]"));
        await SignInAsync(sessions);
        var again = await TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Id] = 2");
        Assert.Contains(SignInFirst, ended.Message, StringComparison.Ordinal);
        Assert.Equal([2], Assert.Single(again));

        Assert.True(await sessions.RevokeKeyAsync("alice", key.Record.Id, Ct));
        var revoked = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(connection, "select [Id] from [main].[trades]"));
        Assert.Contains("was not accepted", revoked.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key.Key, host.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_key_is_a_failed_login_and_too_many_shut_the_address_out()
    {
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, new ConnectionKeyModule());
        var sessions = host.Services.GetRequiredService<ChalkSessions>();
        await SignInAsync(sessions);
        var key = await sessions.CreateKeyAsync("alice", TdsHost.User, "laptop", Ct);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(18456, (await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: "cqk_" + new string('x', 43)))).Number);
        }

        var shut = await Assert.ThrowsAsync<SqlException>(() => host.OpenAsync(password: key.Key));
        Assert.Contains("Too many sign-ins", shut.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An entitled engine: each person's statements run under the policy with the context the host makes from
    /// their own sign-in, asked for again before each request, so what changes about them takes effect at once.
    /// </summary>
    [Fact]
    public async Task An_entitled_engine_runs_each_person_under_their_own_context()
    {
        const string Members = "select [id] from [members] order by [id]";
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = TenancyFixture.ContextId,
                Sources = [TenancyFixture.Shared.Source],
                Planner = sidecar.CreatePlanner(),
            },
            Ct);
        var roles = new Dictionary<string, string> { ["alice"] = "u1", ["bob"] = "u5" };
        await using var host = await TdsHost.StartWithAsync(
            (services, options) => services.AddChalkTds(engine.WithEntitlements(), options),
            Keys,
            Services,
            (caller, _) => ValueTask.FromResult<RequestContext?>(
                roles.TryGetValue(caller.User.FindFirst("person")!.Value, out var role) ? TenancyFixture.Principals.First(p => p.Name == role).Context : null));
        var sessions = host.Services.GetRequiredService<ChalkSessions>();

        await using var alice = await ConnectAsync(host, sessions, "alice");
        await using var bob = await ConnectAsync(host, sessions, "bob");
        var hers = await TdsHost.QueryAsync(alice, Members);
        var theirs = await TdsHost.QueryAsync(bob, Members);
        roles["alice"] = "u5";
        var moved = await TdsHost.QueryAsync(alice, Members);
        roles.Remove("alice");
        var refused = await Assert.ThrowsAsync<SqlException>(() => TdsHost.QueryAsync(alice, Members));

        Assert.NotEmpty(hers);
        Assert.NotEqual(hers.Select(r => r[0]), theirs.Select(r => r[0]));
        Assert.Equal(theirs.Select(r => r[0]), moved.Select(r => r[0]));
        Assert.Contains("gives this caller no request context", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The person's Windows sign-in: Microsoft's client gets a ticket from the realm and types no password,
    /// the server reads it with its keytab, and the live sign-in is still required.
    /// </summary>
    [Fact]
    public async Task A_windows_sign_in_connects_with_nothing_typed()
    {
        var (realm, skip) = KerberosRealm.Start();
        Assert.SkipWhen(realm is null, skip ?? string.Empty);
        using var _ = realm;
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, new WindowsSignInModule
        {
            SubjectFor = account => account.Domain == KerberosRealm.Realm ? account.User : null,
        });
        var sessions = host.Services.GetRequiredService<ChalkSessions>();

        var before = await Assert.ThrowsAsync<SqlException>(() => OpenAsWindowsAsync(host));
        await SignInAsync(sessions);
        await using var connection = await OpenAsWindowsAsync(host);
        var rows = await TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Id] = @id", ("@id", 3));

        Assert.Equal(50_000, before.Number);
        Assert.Contains(SignInFirst, before.Message, StringComparison.Ordinal);
        Assert.Equal([3], Assert.Single(rows));
        Assert.Contains("connection let in for subject alice, identified by windows sign-in (alice@CHALK.TEST)", host.Log.All, StringComparison.Ordinal);

        // The server's keys are not the ones the ticket was made for: nobody is let in, and who was stays.
        realm!.ServiceKeys("other");
        var wrongKeys = await Assert.ThrowsAsync<SqlException>(() => OpenAsWindowsAsync(host));
        realm.ServiceKeys("service");
        Assert.Equal(18456, wrongKeys.Number);
        Assert.Single(await TdsHost.QueryAsync(connection, "select [Id] from [main].[trades] where [Id] = 4"));
        await using var again = await OpenAsWindowsAsync(host);
    }

    /// <summary>
    /// Many sign-ins, taken and refused, with garbage collected all the while: the server goes on, since what
    /// the system's library holds for each is let go when it is decided and none is left to a collection.
    /// </summary>
    [Fact]
    public async Task Many_windows_sign_ins_leave_the_server_running()
    {
        var (realm, skip) = KerberosRealm.Start();
        Assert.SkipWhen(realm is null, skip ?? string.Empty);
        using var _ = realm;
        await using var engine = await EngineAsync(sidecar);
        await using var host = await HostAsync(engine, new WindowsSignInModule { SubjectFor = account => account.User });
        await SignInAsync(host.Services.GetRequiredService<ChalkSessions>());

        for (var i = 0; i < 40; i++)
        {
            realm!.ServiceKeys(i % 4 == 3 ? "other" : "service");
            if (i % 4 == 3)
            {
                await Assert.ThrowsAsync<SqlException>(() => OpenAsWindowsAsync(host));
            }
            else
            {
                await using var connection = await OpenAsWindowsAsync(host);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static async Task<SqlConnection> OpenAsWindowsAsync(TdsHost host)
    {
        var connection = new SqlConnection(host.ConnectionString(more: b =>
        {
            b.Remove("User ID");
            b.Remove("Password");
            b.IntegratedSecurity = true;
            b.ServerSPN = "MSSQLSvc/" + KerberosRealm.Host;
        }));
        try
        {
            await connection.OpenAsync(Ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static readonly ConnectionAuthentication Keys = new() { Identify = [new ConnectionKeyModule()], Require = [new LiveSignInRequirement()] };

    private static Task<TdsHost> HostAsync(ChalkEngine engine, IIdentityModule module) =>
        TdsHost.StartWithAsync(
            (services, options) => services.AddChalkTds(engine, options),
            new ConnectionAuthentication { Identify = [module], Require = [new LiveSignInRequirement()] },
            Services);

    private static void Services(IServiceCollection services)
    {
        services.AddSingleton<IConnectionKeyStore, InMemoryConnectionKeyStore>();
        services.AddSingleton<ISignInStore, InMemorySignInStore>();
        services.AddChalkSessions(new ChalkSessionOptions { SignInUrl = new Uri(Page) });
    }

    /// <summary>A person signed in at the page and connected with a key of their own.</summary>
    private static async Task<SqlConnection> ConnectAsync(TdsHost host, ChalkSessions sessions, string person)
    {
        await SignInAsync(sessions, person);
        var key = await sessions.CreateKeyAsync(person, person + "@example.com", "laptop", Ct);
        return await host.OpenAsync(person + "@example.com", key.Key);
    }

    private static Task<ChalkSignIn> SignInAsync(ChalkSessions sessions, string person = "alice") =>
        sessions.SignInAsync(
            new SignInGrant
            {
                Subject = person,
                UserName = person + "@example.com",
                Amr = ["pwd", "mfa"],
                Attributes = new Dictionary<string, IReadOnlyList<string>> { ["person"] = [person] },
            },
            IPAddress.Loopback,
            Ct);
}
