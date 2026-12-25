using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Factos.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// apiResource members and members/delete: MemberRequest, UserPolicy, MemberService.
public class MembersApiTests : ApiTestBase
{
    private object NewMember(string email = "carl@example.com", int? company = null, string role = "owner") => new
    {
        name = "Carl",
        email,
        password = "carl-pass",
        companies = new[] { new { id = company ?? CompanyA, role } },
    };

    [Fact]
    public async Task Index_pages_the_other_members_of_the_company()
    {
        await SignIn(company: CompanyA);

        var page = await GetJson("/api/v1/members");

        Assert.Equal(["data", "links", "meta"], page.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["Bob"], page.GetProperty("data").EnumerateArray().Select(u => u.GetProperty("name").GetString()));
        var meta = page.GetProperty("meta");
        Assert.Equal(["current_page", "from", "last_page", "links", "path", "per_page", "to", "total", "user_total_count"],
            meta.EnumerateObject().Select(p => p.Name));
        Assert.Equal(2, meta.GetProperty("user_total_count").GetInt32());
        Assert.Equal(["&laquo; Previous", "1", "Next &raquo;"], meta.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("label").GetString()));
        Assert.EndsWith("/api/v1/members?page=1", page.GetProperty("links").GetProperty("first").GetString());

        Assert.Empty((await GetJson("/api/v1/members?search=nobody")).GetProperty("data").EnumerateArray());
    }

    [Fact]
    public async Task A_member_is_refused_and_is_not_told_anything()
    {
        await SignIn("bob@example.com", CompanyA);

        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync("/api/v1/members")).StatusCode);
        // MemberRequest authorizes before it validates.
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsJsonAsync("/api/v1/members", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsJsonAsync("/api/v1/members/delete", new { users = new[] { Jane } })).StatusCode);
    }

    [Fact]
    public async Task Owner_creates_a_member_who_can_sign_in_with_the_role()
    {
        await SignIn(company: CompanyA);

        var response = await Client.PostAsJsonAsync("/api/v1/members", NewMember());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var data = (await Json(response)).GetProperty("data");
        Assert.Equal("carl@example.com", data.GetProperty("email").GetString());
        Assert.Equal(["owner"], data.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        await Login("carl@example.com", "carl-pass");
        await WithDb(async db =>
        {
            var carl = await db.Users.SingleAsync(u => u.Email == "carl@example.com");
            Assert.Equal(Jane, carl.CreatorId);
            Assert.Equal("default", (await db.UserSettings.SingleAsync(s => s.UserId == carl.Id && s.Key == "language")).Value);
        });
    }

    [Fact]
    public async Task Validation_follows_MemberRequest()
    {
        await SignIn(company: CompanyA);

        var empty = (await Json(await Client.PostAsJsonAsync("/api/v1/members", new { }))).GetProperty("errors");
        Assert.Equal(["name", "email", "password", "companies"], empty.EnumerateObject().Select(p => p.Name));

        // Beta is not Jane's: she cannot place anyone there, and it has no such role.
        var response = await Client.PostAsJsonAsync("/api/v1/members", NewMember("bob@example.com", CompanyB, "boss"));
        var errors = (await Json(response)).GetProperty("errors");
        Assert.Equal("The email has already been taken.", errors.GetProperty("email")[0].GetString());
        Assert.Equal("The selected companies.0.id is invalid.", errors.GetProperty("companies.0.id")[0].GetString());
        Assert.Equal("This role does not exist in that company.", errors.GetProperty("companies.0.role")[0].GetString());
    }

    [Fact]
    public async Task The_credentials_of_a_member_shared_with_another_owner_stay_theirs()
    {
        await WithDb(async db =>
        {
            db.UserCompanies.Add(new UserCompany { UserId = Bob, CompanyId = CompanyB });
            await db.SaveChangesAsync();
        });
        await SignIn(company: CompanyA);

        var refused = await Client.PutAsJsonAsync($"/api/v1/members/{Bob}", new
        {
            name = "Robert", email = "robert@example.com", companies = new[] { new { id = CompanyA, role = "owner" } },
        });
        Assert.Equal("This member also belongs to a company you do not own, so their email and password cannot be changed here.",
            (await Json(refused)).GetProperty("errors").GetProperty("email")[0].GetString());

        var renamed = await Client.PutAsJsonAsync($"/api/v1/members/{Bob}", new
        {
            name = "Robert", email = "bob@example.com", companies = new[] { new { id = CompanyA, role = "owner" } },
        });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Robert", (await Json(renamed)).GetProperty("data").GetProperty("name").GetString());
        // Beta, which Jane does not manage, is kept.
        await WithDb(async db => Assert.True(await db.UserCompanies.AnyAsync(uc => uc.UserId == Bob && uc.CompanyId == CompanyB)));
    }

    [Fact]
    public async Task A_new_password_cuts_off_the_members_tokens()
    {
        await SignIn(company: CompanyA);
        await Login("bob@example.com");

        var response = await Client.PutAsJsonAsync($"/api/v1/members/{Bob}", new
        {
            name = "Bob", email = "bob@example.com", password = "brand-new-pass", companies = new[] { new { id = CompanyA, role = "owner" } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await WithDb(async db => Assert.False(await db.PersonalAccessTokens.AnyAsync(t => t.TokenableId == Bob)));
        await Login("bob@example.com", "brand-new-pass");
    }

    [Fact]
    public async Task Show_needs_the_member_in_the_active_company()
    {
        int stranger = 0;
        await InScope(async sp =>
        {
            var users = sp.GetService(typeof(Microsoft.AspNetCore.Identity.UserManager<Factos.Data.ApplicationUser>)) as Microsoft.AspNetCore.Identity.UserManager<Factos.Data.ApplicationUser>;
            var dave = new Factos.Data.ApplicationUser { UserName = "dave@example.com", Email = "dave@example.com", Name = "Dave" };
            await users!.CreateAsync(dave, Password);
            stranger = dave.Id;
        });
        await SignIn(company: CompanyA);

        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync($"/api/v1/members/{Bob}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync($"/api/v1/members/{stranger}")).StatusCode);
        var missing = await Client.GetAsync("/api/v1/members/9999");
        Assert.Equal(@"No query results for model [App\Domains\Accounts\Models\User] 9999", (await Json(missing)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Delete_removes_members_and_keeps_what_they_authored()
    {
        await WithDb(async db =>
        {
            db.Customers.Add(new Customer { Name = "Client", CompanyId = CompanyA, CreatorId = Bob });
            await db.SaveChangesAsync();
        });
        await SignIn(company: CompanyA);

        var invalid = await Client.PostAsJsonAsync("/api/v1/members/delete", new { users = new object[] { 9999 } });
        Assert.Equal("The selected users.0 is invalid.", (await Json(invalid)).GetProperty("errors").GetProperty("users.0")[0].GetString());

        var response = await Client.PostAsJsonAsync("/api/v1/members/delete", new { users = new[] { Bob } });

        Assert.True((await Json(response)).GetProperty("success").GetBoolean());
        await WithDb(async db =>
        {
            Assert.False(await db.Users.AnyAsync(u => u.Id == Bob));
            Assert.Null((await db.Customers.SingleAsync()).CreatorId);
        });
    }
}
