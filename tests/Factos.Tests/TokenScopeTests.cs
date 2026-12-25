using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// GET /abilities, and the Factos-only `abilities` / `expires_at` asked for at login.
public class TokenScopeTests : ApiTestBase
{
    private Task<HttpResponseMessage> LoginWith(object extra)
    {
        var body = new Dictionary<string, object?> { ["username"] = "jane@example.com", ["password"] = Password, ["device_name"] = "ci" };
        foreach (var p in extra.GetType().GetProperties())
            body[p.Name] = p.GetValue(extra);
        return Client.PostAsJsonAsync("/api/v1/auth/login", body);
    }

    private async Task UseToken(HttpResponseMessage login)
    {
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await Json(login)).GetProperty("token").GetString()!;
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Client.DefaultRequestHeaders.Add("company", CompanyA.ToString());
    }

    private Task<HttpResponseMessage> WriteSettings()
        => Client.PostAsJsonAsync("/api/v1/company/settings", new { settings = new { language = "fr" } });

    [Fact]
    public async Task Abilities_lists_the_upstream_catalog()
    {
        await SignIn(company: CompanyA);

        var abilities = (await GetJson("/api/v1/abilities")).GetProperty("abilities");
        Assert.Equal(71, abilities.GetArrayLength());
        var first = abilities[0];
        Assert.Equal(["name", "ability", "presets", "model", "depends_on", "owner_only"], first.EnumerateObject().Select(p => p.Name));
        Assert.Equal("view-supplier", first.GetProperty("ability").GetString());
        Assert.Equal(@"App\Domains\Purchases\Models\Supplier", first.GetProperty("model").GetString());
    }

    [Fact]
    public async Task Unknown_abilities_and_past_expiry_are_refused()
    {
        var response = await LoginWith(new { abilities = new[] { "view-invoice", "launch-rockets" }, expires_at = "2020-01-01" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = (await Json(response)).GetProperty("errors");
        Assert.Equal("The selected abilities.1 is invalid.", errors.GetProperty("abilities.1")[0].GetString());
        Assert.Equal("The expires at field must be a date after now.", errors.GetProperty("expires_at")[0].GetString());
    }

    [Fact]
    public async Task A_default_token_keeps_every_ability()
    {
        await UseToken(await LoginWith(new { }));

        Assert.Equal(HttpStatusCode.OK, (await WriteSettings()).StatusCode);
        await WithDb(async db => Assert.Equal("[\"*\"]", (await db.PersonalAccessTokens.SingleAsync()).Abilities));
    }

    [Fact]
    public async Task A_scoped_token_cannot_go_beyond_its_abilities_even_for_the_owner()
    {
        await UseToken(await LoginWith(new { abilities = new[] { "view-invoice" } }));

        Assert.Equal(HttpStatusCode.Forbidden, (await WriteSettings()).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync("/api/v1/me")).StatusCode);
        // Account changes need an unrestricted token.
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PutAsJsonAsync("/api/v1/me", new { name = "X", email = "jane@example.com", password = "Another-pass1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PutAsJsonAsync("/api/v1/me/settings", new { settings = new { language = "fr" } })).StatusCode);
    }

    [Fact]
    public async Task A_scoped_token_holding_the_ability_still_needs_the_user_to_hold_it()
    {
        await UseToken(await LoginWith(new { abilities = new[] { "view-invoice" } }));
        await WithDb(async db => Assert.Equal("[\"view-invoice\"]", (await db.PersonalAccessTokens.SingleAsync()).Abilities));

        // "manage company" is not in the token: refused even though Jane owns Acme.
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync("/api/v1/company/has-transactions")).StatusCode);
    }

    [Fact]
    public async Task A_scoped_token_signs_itself_out_but_not_other_devices()
    {
        var other = await Login();
        var otherId = other.Split('|')[0];
        await UseToken(await LoginWith(new { abilities = new[] { "view-invoice" } }));
        var self = Client.DefaultRequestHeaders.Authorization!.Parameter!.Split('|')[0];

        Assert.Equal(HttpStatusCode.Forbidden, (await Client.DeleteAsync($"/api/v1/auth/tokens/{otherId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync($"/api/v1/auth/tokens/{self}")).StatusCode);
    }

    [Fact]
    public async Task An_expiring_token_works_until_its_date()
    {
        await UseToken(await LoginWith(new { expires_at = DateTime.UtcNow.AddDays(1).ToString("O") }));
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync("/api/v1/me")).StatusCode);

        await WithDb(async db =>
        {
            var token = await db.PersonalAccessTokens.SingleAsync();
            Assert.NotNull(token.ExpiresAt);
            token.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/v1/me")).StatusCode);
    }
}
