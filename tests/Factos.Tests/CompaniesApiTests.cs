using System.Net;
using System.Net.Http.Json;
using Factos.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// POST companies, POST companies/delete and PUT company.
public class CompaniesApiTests : ApiTestBase
{
    private async Task<int> CountryId() => await WithResult(db => db.Countries.Select(c => c.Id).FirstAsync());

    private async Task<T> WithResult<T>(Func<Factos.Data.ApplicationDbContext, Task<T>> query)
    {
        T result = default!;
        await WithDb(async db => result = await query(db));
        return result;
    }

    [Fact]
    public async Task An_owner_creates_a_company_set_up_like_upstream()
    {
        await SignIn(company: CompanyA);
        var country = await CountryId();

        var response = await Client.PostAsJsonAsync("/api/v1/companies", new { name = "Gamma", currency = 1, address = new { country_id = country, city = "Lyon" } });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await Json(response)).GetProperty("data").GetProperty("id").GetInt32();
        await WithDb(async db =>
        {
            Assert.True(await db.UserCompanies.AnyAsync(uc => uc.UserId == Jane && uc.CompanyId == id));
            Assert.Equal("Lyon", (await db.Addresses.SingleAsync(a => a.CompanyId == id)).City);
            Assert.Equal("1", (await db.CompanySettings.SingleAsync(s => s.CompanyId == id && s.Option == "currency")).Value);
            // The owner role holds the whole catalog.
            var owner = await db.Roles.SingleAsync(r => r.Scope == id && r.Name == "owner");
            Assert.Equal(71, await db.Permissions.CountAsync(p => p.EntityId == owner.Id && p.EntityType == "bouncer_role"));
        });
    }

    [Fact]
    public async Task Creation_validates_then_needs_an_owner()
    {
        await SignIn(company: CompanyA);
        var errors = (await Json(await Client.PostAsJsonAsync("/api/v1/companies", new { name = "Acme" }))).GetProperty("errors");
        Assert.Equal("The name has already been taken.", errors.GetProperty("name")[0].GetString());
        Assert.Equal("The currency field is required.", errors.GetProperty("currency")[0].GetString());
        Assert.Equal("The address.country id field is required.", errors.GetProperty("address.country_id")[0].GetString());

        await SignIn("bob@example.com", CompanyA);
        var refused = await Client.PostAsJsonAsync("/api/v1/companies", new { name = "Delta", currency = 1, address = new { country_id = await CountryId() } });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task Update_renames_the_active_company_for_its_owner_only()
    {
        var country = await CountryId();
        await SignIn("bob@example.com", CompanyA);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Client.PutAsJsonAsync("/api/v1/company", new { name = "Acme 2", address = new { country_id = country } })).StatusCode);

        await SignIn(company: CompanyA);
        // The active company may keep its own name.
        var response = await Client.PutAsJsonAsync("/api/v1/company", new { name = "Acme", vat_id = "FR1", address = new { country_id = country, user_id = Bob } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Acme", (await Json(response)).GetProperty("data").GetProperty("name").GetString());
        await WithDb(async db =>
        {
            Assert.Equal("FR1", (await db.Companies.FindAsync(CompanyA))!.VatId);
            Assert.Null((await db.Addresses.SingleAsync(a => a.CompanyId == CompanyA)).UserId);   // not writable here
        });
    }

    [Fact]
    public async Task Delete_needs_the_exact_name_and_takes_everything_the_company_owns()
    {
        await WithDb(async db =>
        {
            var customer = new Customer { Name = "Client", CompanyId = CompanyA };
            db.Customers.Add(customer);
            db.Units.Add(new Unit { Name = "box", CompanyId = CompanyA });
            await db.SaveChangesAsync();
            db.Addresses.Add(new Address { CustomerId = customer.Id, City = "Paris" });
            await db.SaveChangesAsync();
        });

        await SignIn("bob@example.com", CompanyA);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsJsonAsync("/api/v1/companies/delete", new { name = "Acme" })).StatusCode);

        await SignIn(company: CompanyA);
        var wrong = await Client.PostAsJsonAsync("/api/v1/companies/delete", new { name = "acme" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Equal("company_name_must_match_with_given_name", (await Json(wrong)).GetProperty("error").GetString());

        var response = await Client.PostAsJsonAsync("/api/v1/companies/delete", new { name = "Acme" });

        Assert.True((await Json(response)).GetProperty("success").GetBoolean());
        await WithDb(async db =>
        {
            Assert.False(await db.Companies.AnyAsync(c => c.Id == CompanyA));
            Assert.False(await db.Customers.AnyAsync());
            Assert.False(await db.Addresses.AnyAsync(a => a.City == "Paris"));
            Assert.False(await db.Roles.AnyAsync(r => r.Scope == CompanyA));
            Assert.True(await db.Companies.AnyAsync(c => c.Id == CompanyB));
            Assert.True(await db.Users.AnyAsync(u => u.Id == Bob));
        });
    }
}
