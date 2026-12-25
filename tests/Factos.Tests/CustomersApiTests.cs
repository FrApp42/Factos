using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Factos.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// customers resource, customers/delete, currencies and countries.
public class CustomersApiTests : ApiTestBase
{
    private async Task<JsonElement> Create(object body)
    {
        var response = await Client.PostAsJsonAsync("/api/v1/customers", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await Json(response)).GetProperty("data");
    }

    [Fact]
    public async Task Currencies_list_the_common_ones_first_and_countries_are_public()
    {
        var countries = await GetJson("/api/v1/countries");
        Assert.Equal(["id", "code", "name", "phone_code"], countries.GetProperty("data")[0].EnumerateObject().Select(p => p.Name));

        await SignIn(company: CompanyA);
        var codes = (await GetJson("/api/v1/currencies")).GetProperty("data").EnumerateArray().Select(c => c.GetProperty("code").GetString()).ToList();
        Assert.Equal(["USD", "EUR", "GBP", "JPY", "CAD", "AUD", "CHF", "CNY", "INR", "BRL"], codes.Take(10));
    }

    [Fact]
    public async Task Owner_creates_a_customer_with_addresses()
    {
        await SignIn(company: CompanyA);

        var customer = await Create(new
        {
            name = "  Client ",
            email = "client@example.com",
            enable_portal = true,
            password = "portal-pass",
            billing = new { city = "Paris", user_id = Bob },
            shipping = new { name = (string?)null },
            invoice_prefix = "ignored",
        });

        Assert.Equal("Client", customer.GetProperty("name").GetString());
        Assert.True(customer.GetProperty("password_added").GetBoolean());
        Assert.True(customer.GetProperty("enable_portal").GetBoolean());
        Assert.Equal(0, customer.GetProperty("account_balance").GetInt64());
        Assert.Equal("Paris", customer.GetProperty("billing").GetProperty("city").GetString());
        Assert.Equal(JsonValueKind.Null, customer.GetProperty("billing").GetProperty("user_id").ValueKind);
        Assert.False(customer.TryGetProperty("shipping", out _));   // a block of nulls is no address
        Assert.Equal("Acme", customer.GetProperty("company").GetProperty("name").GetString());
        await WithDb(async db => Assert.StartsWith("$2", (await db.Customers.SingleAsync()).Password));
    }

    [Fact]
    public async Task Validation_follows_CustomerRequest()
    {
        await SignIn(company: CompanyA);
        await Create(new { name = "One", email = "dup@example.com" });

        var errors = (await Json(await Client.PostAsJsonAsync("/api/v1/customers", new { email = "dup@example.com", enable_portal = "yes" })))
            .GetProperty("errors");

        Assert.Equal("The name field is required.", errors.GetProperty("name")[0].GetString());
        Assert.Equal("The email has already been taken.", errors.GetProperty("email")[0].GetString());
        Assert.Equal("The enable portal field must be true or false.", errors.GetProperty("enable_portal")[0].GetString());
    }

    [Fact]
    public async Task Index_pages_with_balances_and_never_crosses_companies()
    {
        long foreign = 0;
        await WithDb(async db =>
        {
            // A company Jane has nothing to do with (she is a member of Beta).
            var gamma = new Company { Name = "Gamma", Slug = "gamma" };
            db.Companies.Add(gamma);
            await db.SaveChangesAsync();
            var other = new Customer { Name = "Other", CompanyId = gamma.Id };
            db.Customers.Add(other);
            await db.SaveChangesAsync();
            foreign = other.Id;
        });
        await SignIn(company: CompanyA);
        await Create(new { name = "Alpha" });

        var page = await GetJson($"/api/v1/customers?customer_id={foreign}");
        Assert.Equal(["Alpha"], page.GetProperty("data").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(1, page.GetProperty("meta").GetProperty("customer_total_count").GetInt32());
        var all = await GetJson("/api/v1/customers?limit=all");
        Assert.Equal(["data", "meta"], all.EnumerateObject().Select(p => p.Name));

        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync($"/api/v1/customers/{foreign}")).StatusCode);
    }

    [Fact]
    public async Task Members_without_customer_abilities_are_refused()
    {
        await SignIn("bob@example.com", CompanyA);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync("/api/v1/customers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsJsonAsync("/api/v1/customers", new { name = "X" })).StatusCode);
    }

    [Fact]
    public async Task Update_replaces_addresses_and_locks_the_currency_once_documents_exist()
    {
        await SignIn(company: CompanyA);
        var id = (await Create(new { name = "Client", currency_id = 1, billing = new { city = "Paris" } })).GetProperty("id").GetInt64();

        var updated = await Client.PutAsJsonAsync($"/api/v1/customers/{id}", new { name = "Client", currency_id = 1, shipping = new { city = "Lyon" } });
        var data = (await Json(updated)).GetProperty("data");
        Assert.False(data.TryGetProperty("billing", out _));
        Assert.Equal("Lyon", data.GetProperty("shipping").GetProperty("city").GetString());

        await WithDb(async db =>
        {
            db.Estimates.Add(new Estimate { CustomerId = id, CompanyId = CompanyA, EstimateNumber = "EST-1", Status = "DRAFT", TaxPerItem = "NO", DiscountPerItem = "NO" });
            await db.SaveChangesAsync();
        });
        var locked = await Client.PutAsJsonAsync($"/api/v1/customers/{id}", new { name = "Client", currency_id = 2 });
        Assert.Equal("you_cannot_edit_currency", (await Json(locked)).GetProperty("errors").GetProperty("currency_id")[0].GetString());
    }

    [Fact]
    public async Task Delete_takes_the_customers_documents_along()
    {
        await SignIn(company: CompanyA);
        var id = (await Create(new { name = "Client", billing = new { city = "Paris" } })).GetProperty("id").GetInt64();
        await WithDb(async db =>
        {
            db.Estimates.Add(new Estimate { CustomerId = id, CompanyId = CompanyA, EstimateNumber = "EST-1", Status = "DRAFT", TaxPerItem = "NO", DiscountPerItem = "NO" });
            await db.SaveChangesAsync();
        });

        var invalid = await Client.PostAsJsonAsync("/api/v1/customers/delete", new { ids = new[] { 9999 } });
        Assert.Equal("The selected ids.0 is invalid.", (await Json(invalid)).GetProperty("errors").GetProperty("ids.0")[0].GetString());

        var response = await Client.PostAsJsonAsync("/api/v1/customers/delete", new { ids = new[] { id } });

        Assert.True((await Json(response)).GetProperty("success").GetBoolean());
        await WithDb(async db =>
        {
            Assert.False(await db.Customers.AnyAsync());
            Assert.False(await db.Estimates.AnyAsync());
            Assert.False(await db.Addresses.AnyAsync(a => a.CustomerId == id));
        });
    }
}
