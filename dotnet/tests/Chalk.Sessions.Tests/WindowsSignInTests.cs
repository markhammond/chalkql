using System.Net;
using Chalk.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sessions.Tests;

/// <summary>
/// Windows sign-in against a real Kerberos realm: who is let in, and that nothing else is, whatever a client
/// sends. The exchange runs through the platform's own library, as it does in a deployment.
/// </summary>
[Collection("kerberos")]
public sealed class WindowsSignInTests(WindowsSignInTests.RealmFixture fixture) : IClassFixture<WindowsSignInTests.RealmFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_persons_own_ticket_identifies_them()
    {
        var realm = fixture.Realm();
        realm.ServiceKeys("service");
        using var client = new KerberosClient(realm);

        var (decision, last) = await SignInAsync(client);

        Assert.Null(decision.Message);
        Assert.Equal("person:alice", decision.Identity!.Subject);
        Assert.Equal("alice@CHALK.TEST", decision.Identity.UserName);
        Assert.NotEmpty(last);
    }

    /// <summary>The host maps an account to a subject, and an account it does not take is refused in the words any other is.</summary>
    [Fact]
    public async Task An_account_the_host_does_not_take_is_refused()
    {
        var realm = fixture.Realm();
        realm.ServiceKeys("service");
        using var client = new KerberosClient(realm);
        WindowsAccount? asked = null;

        var (decision, last) = await SignInAsync(client, account =>
        {
            asked = account;
            return account.Domain == "ELSEWHERE.TEST" ? account.User : null;
        });

        Assert.Equal(("alice", "CHALK.TEST"), (asked!.User, asked.Domain));
        Assert.Equal(SessionMessages.WindowsNotAccepted, decision.Message);
        Assert.Contains("takes no account called alice@CHALK.TEST", decision.Reason, StringComparison.Ordinal);
        Assert.Empty(last);
    }

    /// <summary>
    /// A server that cannot read the ticket, because it has another service's keys or none, refuses. The
    /// client then gives up in a way .NET can report as completed: with no identity in it, and none is read.
    /// </summary>
    [Theory]
    [InlineData("other", true)]
    [InlineData("other", false)]
    [InlineData("missing", true)]
    public async Task A_server_with_the_wrong_keys_refuses(string keys, bool mutual)
    {
        var realm = fixture.Realm();
        realm.ServiceKeys(keys);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var client = new KerberosClient(realm, mutual: mutual);
                var (decision, _) = await SignInAsync(client);

                Assert.Null(decision.Identity);
                Assert.Equal(SessionMessages.WindowsNotAccepted, decision.Message);
            }
        }
        finally
        {
            realm.ServiceKeys("service");
        }
    }

    /// <summary>A client need not ask the server to prove itself: Microsoft's own does not, off Windows. Its ticket is as good.</summary>
    [Fact]
    public async Task A_client_that_does_not_ask_who_the_server_is_is_identified_too()
    {
        var realm = fixture.Realm();
        realm.ServiceKeys("service");
        using var client = new KerberosClient(realm, mutual: false);

        var (decision, _) = await SignInAsync(client);

        Assert.Equal("person:alice", decision.Identity?.Subject);
    }

    /// <summary>What a stranger with no ticket can send, in every order that ends an exchange: no identity, and no crash.</summary>
    [Fact]
    public async Task Tokens_that_hold_no_ticket_identify_nobody()
    {
        fixture.Realm().ServiceKeys("service");
        byte[] completed = [0xa1, 0x07, 0x30, 0x05, 0xa0, 0x03, 0x0a, 0x01, 0x00];
        byte[][] tokens =
        [
            Offer([0xa2, 0x06, 0x04, 0x04, 1, 2, 3, 4]), Offer([]), completed, [], [1, 2, 3, 4], new byte[70_000],
            System.Text.Encoding.ASCII.GetBytes("NTLMSSP\0\u0001\0\0\0\u0007\u0082\0\0"),
        ];

        foreach (var token in tokens)
        {
            var credential = new NegotiateCredential(token);
            var decision = await Module().IdentifyAsync(Attempt(credential), Ct);

            Assert.Null(decision.Identity);
            Assert.Equal(SessionMessages.WindowsNotAccepted, decision.Message);
        }
    }

    [Theory]
    [InlineData("CORP\\alice", "alice", "CORP")]
    [InlineData("alice@CORP.EXAMPLE", "alice", "CORP.EXAMPLE")]
    [InlineData("a@b@CORP.EXAMPLE", "a@b", "CORP.EXAMPLE")]
    [InlineData("alice", "alice", "")]
    public void An_account_is_read_as_either_platform_names_it(string name, string user, string domain)
    {
        var account = WindowsAccount.Parse(name);

        Assert.Equal((user, domain), (account.User, account.Domain));
    }

    [Fact]
    public async Task A_password_is_not_this_modules() =>
        Assert.Same(IdentityDecision.NotMine, await Module().IdentifyAsync(Attempt(new PasswordCredential("a", "b")), Ct));

    private static async Task<(IdentityDecision Decision, byte[] Last)> SignInAsync(KerberosClient client, Func<WindowsAccount, string?>? subjectFor = null)
    {
        var credential = new NegotiateCredential(client.Next(null)!);
        var decision = await Module(subjectFor).IdentifyAsync(Attempt(credential), Ct);
        return (decision, credential.Last.ToArray());
    }

    private static WindowsSignInModule Module(Func<WindowsAccount, string?>? subjectFor = null) =>
        new() { SubjectFor = subjectFor ?? (account => "person:" + account.User) };

    private static ConnectionAttempt Attempt(ConnectionCredential credential) =>
        new() { Credential = credential, Address = IPAddress.Loopback, Services = new ServiceCollection().BuildServiceProvider() };

    /// <summary>The first token of an exchange, offering Kerberos, with <paramref name="more"/> after the offer.</summary>
    private static byte[] Offer(byte[] more)
    {
        byte[] kerberos = [0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x12, 0x01, 0x02, 0x02];
        byte[] body = [0xa0, 0x0d, 0x30, 0x0b, .. kerberos, .. more];
        return [0x60, (byte)(body.Length + 12), 0x06, 0x06, 0x2b, 0x06, 0x01, 0x05, 0x05, 0x02, 0xa0, (byte)(body.Length + 2), 0x30, (byte)body.Length, .. body];
    }

    public sealed class RealmFixture : IDisposable
    {
        private readonly (KerberosRealm? Realm, string? Skip) _started = KerberosRealm.Start();

        public KerberosRealm Realm()
        {
            Assert.SkipWhen(_started.Realm is null, _started.Skip ?? string.Empty);
            return _started.Realm!;
        }

        public void Dispose() => _started.Realm?.Dispose();
    }
}
