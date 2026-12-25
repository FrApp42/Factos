using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;

namespace Factos.Tests;

/// Sign-in behind a TLS-terminating proxy: the browser is on https, the app receives http.
public class LoginRedirectTests : ApiTestBase
{
    [Theory]
    [InlineData("https://localhost/admin/dashboard?x=1", "/admin/dashboard?x=1")]
    [InlineData("/admin/items", "/admin/items")]
    [InlineData("https://evil.example/admin/items", "/admin/items")]
    [InlineData("https://localhost//evil.example", "/evil.example")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("javascript:alert(1)", "/")]
    public async Task Return_url_stays_on_this_site(string returnUrl, string expected)
    {
        using HttpResponseMessage response = await PostLogin(returnUrl, null);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Uri target = new(new Uri("http://localhost/"), response.Headers.Location!);
        Assert.Equal("localhost", target.Host);
        Assert.Equal(expected, target.PathAndQuery);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("https", true)]
    public async Task Forwarded_scheme_makes_the_cookie_secure(string? scheme, bool secure)
    {
        using HttpResponseMessage response = await PostLogin("/", scheme);

        string cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(".AspNetCore.Identity.Application="));
        Assert.Equal(secure, cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<HttpResponseMessage> PostLogin(string returnUrl, string? scheme)
    {
        // The raw test client: follows no redirect, keeps no cookie.
        using HttpClient client = ((TestServer)Service<IServer>()).CreateClient();
        if (scheme is not null)
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", scheme);
        string url = $"/Account/Login?returnUrl={Uri.EscapeDataString(returnUrl)}";
        using HttpResponseMessage page = await client.GetAsync(url);
        string token = Regex.Match(await page.Content.ReadAsStringAsync(), "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        client.DefaultRequestHeaders.Add("Cookie", page.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        return await client.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["_handler"] = "login",
            ["Input.Email"] = "jane@example.com",
            ["Input.Password"] = Password,
        }));
    }
}
