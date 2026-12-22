using System.Data.Odbc;
using static Chalk.FlightSql.Windows.Tests.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>
/// What the ODBC driver reports for each way a connection is refused (design 92 §5.5), which is what Excel
/// is given to show: one test per outcome. Each first checks the rules that need no recording, that the
/// key appears nowhere in what the driver reports above all, then compares the SQLSTATEs and messages with
/// the ones the job recorded, in <c>corpus/excel/refusals</c>.
/// </summary>
/// <remarks>
/// Bob and Carol are signed in and out here, one test at a time (the tests of a class run in turn), and
/// never Alice, whose sign-in the other tests use. Five refusals here count as failed handshakes against
/// the job's address, and two in <see cref="OdbcTests"/> (a wrong key, and a key the server never issued
/// sent as the token): seven, under the host's limit of ten. A key the server did issue, sent as the token,
/// is revoked and not counted.
/// </remarks>
public sealed class OdbcRefusalTests
{
    private const string Bob = "u-bob";
    private const string BobsUserName = "bob@example.com";

    /// <summary>
    /// A key that is unknown, expired or revoked, or a right key under another person's user name: the same
    /// SQLSTATE and the same message for all four, so the refusal does not say which part was wrong.
    /// </summary>
    [Fact]
    public async Task A_key_that_is_not_accepted_is_refused_the_same_way_whatever_was_wrong()
    {
        var (aliceUserName, alicesKey) = Credentials;
        var unknown = KeyFixtures.Unknown();
        var expired = KeyFixtures.Expired("u-alice", aliceUserName);
        string revoked;
        using (var site = new Site())
        {
            var keys = await site.SignInAsync(Bob);
            revoked = await site.CreateKeyAsync(keys, "revoked-by-the-odbc-tests");
            await site.RevokeAsync("revoked-by-the-odbc-tests");
        }

        var refusals = new (string What, DriverRefusal Refusal)[]
        {
            ("an unknown key", Refused(aliceUserName, unknown)),
            ("an expired key", Refused(aliceUserName, expired)),
            ("a revoked key", Refused(BobsUserName, revoked)),
            ("a right key under another person's user name", Refused(BobsUserName, alicesKey)),
        };

        foreach (var (what, refusal) in refusals[1..])
        {
            Assert.True(
                refusals[0].Refusal.Errors.SequenceEqual(refusal.Errors),
                $"{what} was refused differently from {refusals[0].What}:\n  {refusal}\n  {refusals[0].Refusal}");
        }

        refusals[0].Refusal.Matches("key-not-accepted");
    }

    /// <summary>
    /// A right key whose owner has no live sign-in from this address: the message names the sign-in page, and
    /// the SQLSTATE is not the one for a key that is not accepted, so Excel need not ask for the key again.
    /// The design expects 28000 for that one and HY000 for this; the recording says what the driver gives.
    /// </summary>
    [Fact]
    public async Task A_right_key_with_no_live_sign_in_names_the_sign_in_page()
    {
        string key;
        using (var site = new Site())
        {
            var keys = await site.SignInAsync(Bob);
            key = await site.CreateKeyAsync(keys, "signed-out-by-the-odbc-tests");
            await site.SignOutAsync();
        }

        var refusal = Refused(BobsUserName, key);

        var signIn = BaseUrl.TrimEnd('/') + "/sign-in";
        Assert.Contains(refusal.Errors, e => e.Message.Contains(signIn, StringComparison.Ordinal));
        Assert.NotEqual(Refused(Credentials.UserName, KeyFixtures.Unknown()).SqlState, refusal.SqlState);
        refusal.Matches("no-live-sign-in");
    }

    /// <summary>Carol has no desk, so the host gives her no request context: refused at the handshake, not at a query.</summary>
    [Fact]
    public async Task A_person_the_host_gives_no_context_is_refused_when_connecting()
    {
        string key;
        using (var site = new Site())
        {
            var keys = await site.SignInAsync("u-carol");
            key = await site.CreateKeyAsync(keys, "no-desk-for-the-odbc-tests");
        }

        var refusal = Refused("carol@example.com", key);

        refusal.Matches("no-request-context");
    }

    /// <summary>
    /// A sign-in that ends between two statements on one open connection: the first statement reads, and the
    /// next is refused, as the next call after a session ends is (design 92 §5.5).
    /// </summary>
    [Fact]
    public async Task A_sign_in_that_ends_between_two_statements_refuses_the_next()
    {
        using var site = new Site();
        var keys = await site.SignInAsync(Bob);
        var key = await site.CreateKeyAsync(keys, "ended-by-the-odbc-tests");
        using var connection = Open($"DSN={Dsn};UID={BobsUserName};PWD={key}");
        Assert.Equal(100L, Convert.ToInt64(Rows(connection, "SELECT COUNT(*) FROM trades").Single()[0], System.Globalization.CultureInfo.InvariantCulture));

        await site.SignOutAsync();
        var refused = Assert.ThrowsAny<OdbcException>(() => Rows(connection, "SELECT COUNT(*) FROM trades"));

        DriverRefusal.Of(refused, key).Matches("sign-in-ended-between-statements");
    }

    /// <summary>
    /// A key the server issued, set as the driver's token: refused, and revoked there and then, because the
    /// driver repeats a refused token in its own error text. The server's message says so through the driver.
    /// What the driver reported is neither recorded nor printed here, since it may hold the key.
    /// </summary>
    [Fact]
    public async Task A_key_sent_as_the_token_is_revoked_and_the_refusal_says_so()
    {
        string key;
        using (var site = new Site())
        {
            var keys = await site.SignInAsync(Bob);
            key = await site.CreateKeyAsync(keys, "sent-as-the-token-by-the-odbc-tests");
        }

        var refused = Assert.ThrowsAny<OdbcException>(() => Open($"DSN={Dsn};token={key}"));

        DriverRefusal.ReachedTheDriver(refused);
        Assert.True(
            refused.Errors.Cast<OdbcError>().Any(e => e.Message.Contains("has been revoked", StringComparison.Ordinal)),
            "The refusal did not say that the key has been revoked. What the driver said is not printed, since it may hold the key.");
    }

    /// <summary>Connects as <paramref name="userName"/> with <paramref name="key"/>, which must be refused: what the driver reported.</summary>
    private static DriverRefusal Refused(string userName, string key)
    {
        var refused = Assert.ThrowsAny<OdbcException>(() => Open($"DSN={Dsn};UID={userName};PWD={key}"));
        return DriverRefusal.Of(refused, key);
    }
}
