using System.Net;
using System.Text.RegularExpressions;
using static Chalk.FlightSql.Windows.Tests.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>
/// A person's browser at the sample host the job runs: it signs in through the development identity provider
/// with the second step, creates and revokes connection keys, and signs out, as a person does at the page.
/// </summary>
/// <remarks>
/// It reaches the host over HTTPS on loopback, as the ODBC driver does, so the sign-ins it makes are from the
/// address the driver connects from. The job's certificate is trusted by the machine, so nothing here turns
/// a certificate check off.
/// </remarks>
internal sealed partial class Site : IDisposable
{
    private readonly HttpClient _client;

    public Site()
    {
        _client = new HttpClient(new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
        })
        {
            BaseAddress = new Uri(BaseUrl),
        };
    }

    /// <summary>Signs <paramref name="user"/> in with the second step: the key page it lands on.</summary>
    public async Task<string> SignInAsync(string user)
    {
        var authorize = await GetAsync("/sign-in");
        var second = await PostFormAsync("/dev-idp/authorize/first", authorize, new() { ["user"] = user });
        var keys = await PostFormAsync("/dev-idp/authorize/complete", second, new() { ["mfa"] = "true" });
        Assert.Contains("Connection keys", keys, StringComparison.Ordinal);
        return keys;
    }

    /// <summary>Creates a connection key labelled <paramref name="label"/>, from the key page: the key, shown once.</summary>
    public async Task<string> CreateKeyAsync(string keysPage, string label)
    {
        var created = await PostFormAsync("/keys", keysPage, new() { ["label"] = label });
        var key = KeyOnPage().Match(created).Groups[1].Value;
        Assert.True(key.Length > 0, "The key page showed no connection key.");
        return key;
    }

    /// <summary>Revokes the key labelled <paramref name="label"/> at the key page, as its owner does.</summary>
    public async Task RevokeAsync(string label)
    {
        var keys = await GetAsync("/keys");
        var row = Regex.Match(keys, $"<tr><td>{Regex.Escape(WebUtility.HtmlEncode(label))}</td><td>([^<]+)</td>");
        Assert.True(row.Success, $"The key page lists no key labelled {label}.");
        await PostFormAsync("/keys/revoke", keys, new() { ["id"] = WebUtility.HtmlDecode(row.Groups[1].Value) });
    }

    /// <summary>Signs out at the home page, which ends the person's sign-in from this address.</summary>
    public async Task SignOutAsync()
    {
        var home = await GetAsync("/");
        var after = await PostFormAsync("/sign-out", home, []);
        Assert.Contains("Sign in to use ChalkQL", after, StringComparison.Ordinal);
    }

    public void Dispose() => _client.Dispose();

    private async Task<string> GetAsync(string path)
    {
        using var response = await _client.GetAsync(path, Ct);
        return await BodyAsync(response, $"GET {path}");
    }

    /// <summary>Posts the hidden fields of the forms on <paramref name="page"/>, with <paramref name="fields"/>, to <paramref name="action"/>.</summary>
    private async Task<string> PostFormAsync(string action, string page, Dictionary<string, string> fields)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match hidden in HiddenField().Matches(page))
        {
            form[WebUtility.HtmlDecode(hidden.Groups[1].Value)] = WebUtility.HtmlDecode(hidden.Groups[2].Value);
        }

        foreach (var (name, value) in fields)
        {
            form[name] = value;
        }

        using var content = new FormUrlEncodedContent(form);
        using var response = await _client.PostAsync(action, content, Ct);
        return await BodyAsync(response, $"POST {action}");
    }

    private static async Task<string> BodyAsync(HttpResponseMessage response, string what)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{what}: {(int)response.StatusCode}\n{body}");
        return body;
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenField();

    [GeneratedRegex("<code>(cqk_[A-Za-z0-9_-]{43})</code>")]
    private static partial Regex KeyOnPage();
}
