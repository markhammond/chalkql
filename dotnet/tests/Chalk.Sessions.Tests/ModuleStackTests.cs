using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Chalk.Sessions.Tests;

/// <summary>
/// How modules and requirements stack, whatever they are: the first module that reads a credential decides,
/// every requirement must be met, and one that fails or oversteps lets nobody in.
/// </summary>
public sealed class ModuleStackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_first_module_that_reads_the_credential_decides()
    {
        var first = new Module("first", _ => IdentityDecision.NotMine);
        var second = new Module("second", _ => Person("bob"));
        var third = new Module("third", _ => Person("carol"));

        var (decision, _) = await LogInAsync([first, second, third], []);

        Assert.Equal(("bob", "second"), (decision.Connection!.Subject, decision.Connection.Module));
        Assert.Equal((1, 1, 0), (first.Asked, second.Asked, third.Asked));
    }

    /// <summary>What a module refuses, no module after it may accept: an order of modules is never a list of chances.</summary>
    [Fact]
    public async Task A_refusal_is_final()
    {
        var after = new Module("after", _ => Person("bob"));

        var (decision, _) = await LogInAsync([new Module("first", _ => IdentityDecision.Refuse("no", "wrong")), after], []);

        Assert.Equal((LoginRefusal.NotIdentified, "no"), (decision.Refusal, decision.Message));
        Assert.Equal(0, after.Asked);
    }

    [Fact]
    public async Task Every_requirement_must_be_met_and_each_may_add_to_the_person()
    {
        var phone = new Requirement("phone", _ => RequirementDecision.Met(Attribute("factor", "phone")));
        var badge = new Requirement("badge", _ => RequirementDecision.Met(Attribute("site", "london")));
        var (met, person) = await LogInAsync([new Module("m", _ => Person("bob"))], [phone, badge]);
        var never = new Requirement("never", _ => RequirementDecision.Met());
        var (unmet, _) = await LogInAsync(
            [new Module("m", _ => Person("bob"))],
            [phone, new Requirement("badge", _ => RequirementDecision.NotMet("Tap your badge, then refresh.", "no badge")), never]);

        Assert.NotNull(met.Connection);
        Assert.Equal(("phone", "london"), (person!.FindFirst("factor")!.Value, person.FindFirst("site")!.Value));
        Assert.Equal((LoginRefusal.RequirementNotMet, "Tap your badge, then refresh."), (unmet.Refusal, unmet.Message));
        Assert.Equal(0, never.Asked);
    }

    /// <summary>A requirement that asks a person something asks at the login, and is told when it is being asked again.</summary>
    [Fact]
    public async Task A_requirement_is_told_whether_it_is_the_login_or_a_later_request()
    {
        var asked = new List<bool>();
        var authenticator = Of([new Module("m", _ => Person("bob"))], [new Requirement("push", r =>
        {
            asked.Add(r.Again);
            return RequirementDecision.Met();
        })]);

        var connection = (await authenticator.LogInAsync(Attempt(), null, Ct)).Connection!;
        Assert.Null(await authenticator.AgainAsync(connection, IPAddress.Loopback, null, Ct));

        Assert.Equal([false, true], asked);
    }

    /// <summary>A module or requirement that throws lets nobody in, and its detail is for the log alone.</summary>
    [Fact]
    public async Task One_that_throws_lets_nobody_in()
    {
        static IdentityDecision Broken(ConnectionAttempt _) => throw new InvalidOperationException("vault at 10.1.2.3");

        var (module, _) = await LogInAsync([new Module("m", Broken), new Module("n", _ => Person("bob"))], []);
        var (requirement, _) = await LogInAsync(
            [new Module("m", _ => Person("bob"))], [new Requirement("r", _ => throw new InvalidOperationException("vault at 10.1.2.3"))]);

        foreach (var decision in new[] { module, requirement })
        {
            Assert.Null(decision.Connection);
            Assert.Equal(LoginRefusal.CheckFailed, decision.Refusal);
            Assert.DoesNotContain("10.1.2.3", decision.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Only the identity says who a person is: an attribute under a name that would is refused, whoever gives it.</summary>
    [Theory]
    [InlineData("sub")]
    [InlineData("name")]
    [InlineData("chalkql:connection")]
    public async Task An_attribute_cannot_say_who_a_person_is(string name)
    {
        var (decision, _) = await LogInAsync(
            [new Module("m", _ => Person("bob"))], [new Requirement("r", _ => RequirementDecision.Met(Attribute(name, "alice")))]);

        Assert.Null(decision.Connection);
        Assert.Equal(LoginRefusal.CheckFailed, decision.Refusal);
    }

    [Fact]
    public async Task A_credential_no_module_reads_is_refused_and_does_not_count_against_the_address()
    {
        var authenticator = Of([new Module("m", _ => IdentityDecision.NotMine)], [], failures: 1);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(ConnectionAuthenticator.NothingReadsIt, (await authenticator.LogInAsync(Attempt(), null, Ct)).Message);
        }
    }

    /// <summary>One factor is never what an empty list means: the host has to say so.</summary>
    [Fact]
    public void An_empty_requirement_is_refused_unless_the_host_says_one_factor_is_meant()
    {
        var module = new Module("m", _ => Person("bob"));

        var refused = Assert.Throws<ArgumentException>(() => new ConnectionAuthentication { Identify = [module], Require = [] }.Validate("options"));
        Assert.Throws<ArgumentException>(() => new ConnectionAuthentication { Identify = [], Require = [], IdentityAlone = true }.Validate("options"));
        new ConnectionAuthentication { Identify = [module], Require = [], IdentityAlone = true }.Validate("options");

        Assert.Contains("IdentityAlone", refused.Message, StringComparison.Ordinal);
    }

    private static IdentityDecision Person(string subject) =>
        IdentityDecision.Is(new ConnectionIdentity { Subject = subject, UserName = subject + "@example.com" });

    private static Dictionary<string, IReadOnlyList<string>> Attribute(string name, string value) => new() { [name] = [value] };

    private static ConnectionAttempt Attempt() =>
        new() { Credential = new PasswordCredential("bob", "secret"), Address = IPAddress.Loopback, Services = new ServiceCollection().BuildServiceProvider() };

    private static ConnectionAuthenticator Of(IIdentityModule[] identify, IConnectionRequirement[] require, int failures = 10) =>
        new(new ConnectionAuthentication { Identify = identify, Require = require, IdentityAlone = true, MaxFailures = failures }, string.Empty, new ServiceCollection().BuildServiceProvider());

    private static async Task<(LoginDecision Decision, ClaimsPrincipal? Person)> LogInAsync(IIdentityModule[] identify, IConnectionRequirement[] require)
    {
        ClaimsPrincipal? person = null;
        var decision = await Of(identify, require).LogInAsync(Attempt(), (user, _) =>
        {
            person = user;
            return ValueTask.FromResult<string?>(null);
        }, Ct);
        return (decision, person);
    }

    private sealed class Module(string name, Func<ConnectionAttempt, IdentityDecision> decide) : IIdentityModule
    {
        public string Name => name;

        public int Asked { get; private set; }

        public ValueTask<IdentityDecision> IdentifyAsync(ConnectionAttempt attempt, CancellationToken ct)
        {
            Asked++;
            return ValueTask.FromResult(decide(attempt));
        }
    }

    private sealed class Requirement(string name, Func<RequirementRequest, RequirementDecision> decide) : IConnectionRequirement
    {
        public string Name => name;

        public int Asked { get; private set; }

        public ValueTask<RequirementDecision> CheckAsync(RequirementRequest request, CancellationToken ct)
        {
            Asked++;
            return ValueTask.FromResult(decide(request));
        }
    }
}
