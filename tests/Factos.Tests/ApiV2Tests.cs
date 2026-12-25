using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Factos.Api.V2;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// Factos-only /api/v2: client_credentials tokens, company isolation, scope AND Bouncer.
public partial class ApiV2Tests : ApiTestBase
{
    private int _invoiceA, _invoiceB;

    private async Task SeedInvoices() => await WithDb(async db =>
    {
        Invoice New(int company, string number) => new()
        {
            CompanyId = company, InvoiceNumber = number, InvoiceDate = new DateTime(2026, 2, 1),
            Status = "SENT", PaidStatus = "UNPAID", UniqueHash = "secret-" + number, Total = 1200,
        };
        var a = New(CompanyA, "INV-A");
        var b = New(CompanyB, "INV-B");
        db.Invoices.AddRange(a, b);
        await db.SaveChangesAsync();
        db.InvoiceItems.Add(new InvoiceItem { InvoiceId = a.Id, CompanyId = CompanyA, Name = "Line", Price = 1200, Quantity = 1, Total = 1200, DiscountType = "fixed" });
        db.EmailLogs.Add(new EmailLog { From = "a@x", To = "b@x", Subject = "s", Body = "b", MailableType = "invoice", MailableId = a.Id.ToString(), Token = "track-me" });
        await db.SaveChangesAsync();
        (_invoiceA, _invoiceB) = (a.Id, b.Id);
    });

    [Fact]
    public async Task Lists_filter_validate_and_keep_their_query_in_page_links()
    {
        long acme = 0, other = 0;
        await WithDb(async db =>
        {
            var c1 = new Customer { CompanyId = CompanyA, Name = "One" };
            var c2 = new Customer { CompanyId = CompanyA, Name = "Two" };
            db.Customers.AddRange(c1, c2);
            await db.SaveChangesAsync();
            (acme, other) = (c1.Id, c2.Id);
            Invoice New(string number, long customer, string status, int day, int updatedDay) => new()
            {
                CompanyId = CompanyA, CustomerId = customer, InvoiceNumber = number, Status = status, PaidStatus = "UNPAID",
                InvoiceDate = new DateTime(2026, 3, day, 15, 0, 0), UpdatedAt = new DateTime(2026, 4, updatedDay, 8, 0, 0),
            };
            db.Invoices.AddRange(
                New("A", acme, "SENT", 1, 1), New("B", acme, "DRAFT", 10, 2), New("C", other, "SENT", 20, 3), New("D", acme, "SENT", 31, 4));
            await db.SaveChangesAsync();
        });
        var (client, secret) = await NewClient(Jane, CompanyA, "view-invoice", "view-customer");
        var token = await Token(client, secret);

        async Task<string[]> Numbers(string query)
        {
            var response = await Get($"/api/v2/invoices?{query}", token);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{query}: {response.StatusCode}");
            return (await Json(response)).GetProperty("data").EnumerateArray().Select(i => i.GetProperty("invoice_number").GetString()!).ToArray();
        }

        Assert.Equal(["A", "B", "D"], await Numbers($"customer_id={acme}"));
        Assert.Equal(["A", "D"], await Numbers($"customer_id={acme}&status=SENT"));
        // Bounds are inclusive days, whatever the time of day.
        Assert.Equal(["B", "C"], await Numbers("from=2026-03-10&to=2026-03-20"));
        Assert.Equal(["C", "D"], await Numbers("updated_since=2026-04-03T08:00:00Z"));
        Assert.Empty(await Numbers("status=PAID"));

        var paged = await Json(await Get($"/api/v2/invoices?customer_id={acme}&limit=1", token));
        Assert.Equal(3, paged.GetProperty("meta").GetProperty("total").GetInt32());
        var next = paged.GetProperty("links").GetProperty("next").GetString()!;
        Assert.Contains("page=2", next);
        Assert.Contains($"customer_id={acme}", next);
        Assert.Contains("limit=1", next);

        async Task Invalid(string url, string key)
        {
            var response = await Get(url, token);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.True((await Json(response)).GetProperty("errors").TryGetProperty(key, out _), url);
        }
        await Invalid("/api/v2/invoices?customer_id=abc", "customer_id");
        await Invalid("/api/v2/invoices?customer_id=-1", "customer_id");
        await Invalid("/api/v2/invoices?from=03/01/2026", "from");
        await Invalid("/api/v2/invoices?from=2026-03-10&to=2026-03-01", "to");
        await Invalid("/api/v2/invoices?updated_since=yesterday", "updated_since");
        await Invalid($"/api/v2/invoices?status={new string('x', 51)}", "status");
        // Not silently ignored: a sync client would take an unfiltered list for a filtered one.
        await Invalid("/api/v2/invoices?supplier_id=1", "supplier_id");
        await Invalid("/api/v2/customers?status=SENT", "status");
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/v2/customers?updated_since=2026-01-01", token)).StatusCode);

        // Filters never reach outside the client's company.
        Assert.Equal(HttpStatusCode.OK, (await Get($"/api/v2/invoices?customer_id={acme}", token)).StatusCode);
        await WithDb(db => db.Customers.Where(c => c.Id == other).ExecuteUpdateAsync(s => s.SetProperty(c => c.CompanyId, CompanyB)));
        await WithDb(db => db.Invoices.Where(i => i.CustomerId == other).ExecuteUpdateAsync(s => s.SetProperty(i => i.CompanyId, CompanyB)));
        Assert.Empty(await Numbers($"customer_id={other}"));
    }

    private async Task<(ApiClient Client, string Secret)> NewClient(int user, int company, params string[] scopes)
    {
        var created = ApiClients.Create(company, user, "erp", scopes, null);
        await WithDb(async db => { db.ApiClients.Add(created.Client); await db.SaveChangesAsync(); });
        return created;
    }

    private Task<HttpResponseMessage> RequestToken(string clientId, string secret, string? scope = null, string grant = "client_credentials")
    {
        var form = new Dictionary<string, string> { ["grant_type"] = grant, ["client_id"] = clientId, ["client_secret"] = secret };
        if (scope is not null)
            form["scope"] = scope;
        return Client.PostAsync("/api/v2/oauth/token", new FormUrlEncodedContent(form));
    }

    private async Task<string> Token(ApiClient client, string secret, string? scope = null)
    {
        var response = await RequestToken(client.ClientId, secret, scope);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await Json(response)).GetProperty("access_token").GetString()!;
    }

    private async Task<HttpResponseMessage> Get(string url, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Client.SendAsync(request);
    }

    private static async Task<string?> Error(HttpResponseMessage response)
        => (await Json(response)).GetProperty("error").GetString();

    [Fact]
    public async Task Token_endpoint_follows_rfc6749()
    {
        var (client, secret) = await NewClient(Jane, CompanyA, "view-invoice", "view-estimate");

        var ok = await RequestToken(client.ClientId, secret);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("no-store", ok.Headers.CacheControl?.ToString());
        var json = await Json(ok);
        Assert.Equal("Bearer", json.GetProperty("token_type").GetString());
        Assert.Equal(900, json.GetProperty("expires_in").GetInt32());
        Assert.Equal("view-invoice view-estimate", json.GetProperty("scope").GetString());

        // HTTP Basic client authentication.
        var basic = new HttpRequestMessage(HttpMethod.Post, "/api/v2/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["scope"] = "view-invoice" }),
        };
        basic.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{client.ClientId}:{secret}")));
        var viaBasic = await Client.SendAsync(basic);
        Assert.Equal(HttpStatusCode.OK, viaBasic.StatusCode);
        Assert.Equal("view-invoice", (await Json(viaBasic)).GetProperty("scope").GetString());

        var wrong = await RequestToken(client.ClientId, secret + "x");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("invalid_client", await Error(wrong));
        Assert.Equal("invalid_client", await Error(await RequestToken("fac_unknown", secret)));
        Assert.Equal("unsupported_grant_type", await Error(await RequestToken(client.ClientId, secret, grant: "password")));
        Assert.Equal("invalid_scope", await Error(await RequestToken(client.ClientId, secret, "view-invoice view-payment")));
        Assert.Equal("invalid_scope", await Error(await RequestToken(client.ClientId, secret, "*")));

        var asJson = await Client.PostAsync("/api/v2/oauth/token", new StringContent(
            JsonSerializer.Serialize(new { grant_type = "client_credentials", client_id = client.ClientId, client_secret = secret }), Encoding.UTF8, "application/json"));
        Assert.Equal("invalid_request", await Error(asJson));
    }

    [Fact]
    public async Task Client_only_sees_its_company_and_never_secret_columns()
    {
        await SeedInvoices();
        var (client, secret) = await NewClient(Jane, CompanyA, "view-invoice");
        var token = await Token(client, secret);

        var list = await Get("/api/v2/invoices", token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal("nosniff", list.Headers.GetValues("X-Content-Type-Options").Single());
        var data = (await Json(list)).GetProperty("data");
        Assert.Equal("INV-A", Assert.Single(data.EnumerateArray()).GetProperty("invoice_number").GetString());
        Assert.False(data[0].TryGetProperty("unique_hash", out _));

        var one = await Json(await Get($"/api/v2/invoices/{_invoiceA}", token));
        Assert.Equal("Line", Assert.Single(one.GetProperty("data").GetProperty("items").EnumerateArray()).GetProperty("name").GetString());

        var mails = await Json(await Get($"/api/v2/invoices/{_invoiceA}/email-logs", token));
        Assert.False(Assert.Single(mails.GetProperty("data").EnumerateArray()).TryGetProperty("token", out _));

        // Jane belongs to Beta too: the client is still bound to Acme, header or not.
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v2/invoices/{_invoiceB}", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v2/invoices/{_invoiceB}/email-logs", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/api/v2/invoices/999999", token)).StatusCode);
        Client.DefaultRequestHeaders.Add("company", CompanyB.ToString());
        var withHeader = await Json(await Get("/api/v2/invoices", token));
        Assert.Equal("INV-A", Assert.Single(withHeader.GetProperty("data").EnumerateArray()).GetProperty("invoice_number").GetString());
    }

    [Fact]
    public async Task Scope_and_bouncer_must_both_allow()
    {
        await SeedInvoices();
        var (jane, janeSecret) = await NewClient(Jane, CompanyA, "view-invoice");
        var janeToken = await Token(jane, janeSecret);
        // Not in the client's scopes, though jane may view estimates.
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v2/estimates", janeToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v2/suppliers", janeToken)).StatusCode);

        // Bob has no role: the scope alone opens nothing.
        var (bob, bobSecret) = await NewClient(Bob, CompanyA, "view-invoice");
        var bobToken = await Token(bob, bobSecret);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v2/invoices", bobToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/invoices/{_invoiceA}", bobToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/invoices/{_invoiceA}/email-logs", bobToken)).StatusCode);
    }

    [Fact]
    public async Task Tokens_do_not_cross_api_versions()
    {
        var (client, secret) = await NewClient(Jane, CompanyA, "view-invoice");
        var v2 = await Token(client, secret);
        var sanctum = await Login();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", sanctum)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v1/me", v2)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", v2[..^2] + "AA")).StatusCode);
    }

    [Fact]
    public async Task Revoking_rotating_narrowing_or_leaving_take_effect_at_once()
    {
        var (client, secret) = await NewClient(Jane, CompanyA, "view-invoice", "view-estimate");
        var token = await Token(client, secret);
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/v2/estimates", token)).StatusCode);

        // Narrowed scopes apply to tokens already issued.
        await WithDb(db => db.ApiClients.Where(c => c.Id == client.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Scopes, "view-invoice")));
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v2/estimates", token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/v2/invoices", token)).StatusCode);

        // A new secret kills the old secret and its tokens.
        string newSecret = "";
        await WithDb(async db =>
        {
            var stored = await db.ApiClients.SingleAsync(c => c.Id == client.Id);
            newSecret = ApiClients.RotateSecret(stored);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RequestToken(client.ClientId, secret)).StatusCode);
        token = await Token(client, newSecret);

        // Expired, then revoked.
        await WithDb(db => db.ApiClients.Where(c => c.Id == client.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", token)).StatusCode);
        Assert.Equal("invalid_client", await Error(await RequestToken(client.ClientId, newSecret)));
        await WithDb(db => db.ApiClients.Where(c => c.Id == client.Id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.ExpiresAt, (DateTime?)null).SetProperty(c => c.RevokedAt, DateTime.UtcNow)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", token)).StatusCode);

        // The user leaves the company.
        var (bobs, bobSecret) = await NewClient(Bob, CompanyA, "view-invoice");
        var bobToken = await Token(bobs, bobSecret);
        await WithDb(db => db.UserCompanies.Where(uc => uc.UserId == Bob).ExecuteDeleteAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/invoices", bobToken)).StatusCode);
        Assert.Equal("invalid_client", await Error(await RequestToken(bobs.ClientId, bobSecret)));
    }

    /// One record of every v2 resource in `company`: (list route, ability, id).
    private async Task<List<(string Route, string Ability, long Id)>> SeedEverything(int company)
    {
        List<(string, string, long)> seeded = [];
        await WithDb(async db =>
        {
        var currency = await db.Currencies.Select(c => c.Id).FirstAsync();
        var category = new ExpenseCategory { Name = "Office", CompanyId = company };
        var invoice = new Invoice { CompanyId = company, InvoiceNumber = "INV", InvoiceDate = new DateTime(2026, 2, 1), Status = "SENT", PaidStatus = "UNPAID" };
        var estimate = new Estimate { CompanyId = company, EstimateNumber = "EST", EstimateDate = new DateOnly(2026, 2, 1), Status = "DRAFT" };
        var payment = new Payment { CompanyId = company, PaymentNumber = "PAY", PaymentDate = new DateOnly(2026, 2, 2), Amount = 100 };
        var field = new CustomField { CompanyId = company, Name = "ref", Slug = "CUSTOM_INVOICE_REF", Label = "Ref", ModelType = "Invoice", Type = "Input" };
        var supplier = new Supplier { CompanyId = company, Name = "Paper Co", CurrencyId = currency };
        var customer = new Customer { CompanyId = company, Name = "Client", Password = "$2y$10$hash", RememberToken = "remember", GoogleId = "g-1" };
        var item = new Item { CompanyId = company, Name = "Widget", Price = 500 };
        var recurring = new RecurringInvoice { CompanyId = company, StartsAt = new DateTime(2026, 1, 1), Status = "ACTIVE", Frequency = "0 0 1 * *", LimitBy = "NONE", TaxPerItem = "NO", DiscountPerItem = "NO" };
        var taxType = new TaxType { CompanyId = company, Name = "VAT", Percent = 20 };
        db.AddRange(category, invoice, estimate, payment, field, supplier, customer, item, recurring, taxType);
        await db.SaveChangesAsync();
        var expense = new Expense { CompanyId = company, ExpenseCategoryId = category.Id, ExpenseDate = new DateOnly(2026, 2, 7), Amount = 300 };
        db.Add(expense);
        db.Add(new InvoiceItem { CompanyId = company, RecurringInvoiceId = recurring.Id, Name = "Monthly", Price = 100, Quantity = 1, DiscountType = "fixed" });
        var bill = new Bill { CompanyId = company, SupplierId = supplier.Id, CurrencyId = currency, DocumentDate = new DateOnly(2026, 2, 3), Status = "OPEN" };
        var credit = new SupplierCredit { CompanyId = company, SupplierId = supplier.Id, CurrencyId = currency, DocumentDate = new DateOnly(2026, 2, 4), Status = "OPEN" };
        var paid = new SupplierPayment { CompanyId = company, SupplierId = supplier.Id, CurrencyId = currency, PaymentDate = new DateOnly(2026, 2, 5), Status = "OPEN", Amount = 50 };
        db.AddRange(bill, credit, paid);
        await db.SaveChangesAsync();
        var refund = new SupplierRefund { CompanyId = company, SupplierId = supplier.Id, CurrencyId = currency, PaymentDate = new DateOnly(2026, 2, 6), Status = "OPEN", Amount = 10, SupplierPaymentId = paid.Id };
        db.Add(refund);
        db.Add(new BillItem { CompanyId = company, BillId = bill.Id, ExpenseCategoryId = category.Id, Description = "Paper", Quantity = 1 });
        db.Add(new Address { CompanyId = company, CustomerId = customer.Id, Type = "billing", City = "Lyon" });
        db.Add(new PaymentAllocation { PaymentId = payment.Id, InvoiceId = invoice.Id, Amount = 100 });
        await db.SaveChangesAsync();
        seeded =
        [
            ("customers", "view-customer", customer.Id), ("items", "view-item", item.Id),
            ("invoices", "view-invoice", invoice.Id), ("estimates", "view-estimate", estimate.Id), ("payments", "view-payment", payment.Id),
            ("custom-fields", "view-custom-field", field.Id), ("suppliers", "view-supplier", supplier.Id), ("bills", "view-bill", bill.Id),
            ("supplier-payments", "view-supplier-payment", paid.Id), ("supplier-credits", "view-supplier-credit", credit.Id),
            ("supplier-refunds", "view-supplier-refund", refund.Id), ("expenses", "view-expense", expense.Id),
            ("recurring-invoices", "view-recurring-invoice", recurring.Id), ("tax-types", "view-tax-type", taxType.Id),
        ];
        });
        return seeded;
    }

    [Fact]
    public async Task Every_route_is_isolated_scoped_and_checked_by_bouncer()
    {
        var mine = await SeedEverything(CompanyA);
        var theirs = await SeedEverything(CompanyB);
        var (all, allSecret) = await NewClient(Jane, CompanyA, ApiClients.Scopes);
        var token = await Token(all, allSecret);
        var (bob, bobSecret) = await NewClient(Bob, CompanyA, ApiClients.Scopes);
        var bobToken = await Token(bob, bobSecret);

        foreach (var ((route, ability, id), other) in mine.Zip(theirs.Select(t => t.Id)))
        {
            var list = await Get($"/api/v2/{route}", token);
            Assert.True(list.StatusCode == HttpStatusCode.OK, $"{route}: {list.StatusCode}");
            var rows = (await Json(list)).GetProperty("data").EnumerateArray().ToList();
            Assert.Equal(id, Assert.Single(rows).GetProperty("id").GetInt64());

            var single = route is "custom-fields" or "tax-types" ? null : await Get($"/api/v2/{route}/{id}", token);
            if (single is not null)
            {
                Assert.True(single.StatusCode == HttpStatusCode.OK, $"{route}/{id}: {single.StatusCode}");
                Assert.Equal(id, (await Json(single)).GetProperty("data").GetProperty("id").GetInt64());
                Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v2/{route}/{other}", token)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/{route}/{id}", bobToken)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/{route}", bobToken)).StatusCode);

            // Every scope but this one.
            // Minted directly: the token endpoint allows 10 requests a minute.
            var narrowed = ApiClients.IssueToken(Service<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), all, ApiClients.Scopes.Where(s => s != ability));
            Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/{route}", narrowed)).StatusCode);
            if (single is not null)
                Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/{route}/{id}", narrowed)).StatusCode);
        }

        var customer = (await Json(await Get($"/api/v2/customers/{mine.Single(m => m.Route == "customers").Id}", token))).GetProperty("data");
        Assert.Equal("Lyon", Assert.Single(customer.GetProperty("addresses").EnumerateArray()).GetProperty("city").GetString());
        foreach (var secret in (string[])["password", "remember_token", "google_id"])
            Assert.False(customer.TryGetProperty(secret, out _), secret);
        var recurringRow = await Json(await Get($"/api/v2/recurring-invoices/{mine.Single(m => m.Route == "recurring-invoices").Id}", token));
        Assert.Equal("Monthly", Assert.Single(recurringRow.GetProperty("data").GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        var bill = await Json(await Get($"/api/v2/bills/{mine.Single(m => m.Route == "bills").Id}", token));
        Assert.Equal("Paper", Assert.Single(bill.GetProperty("data").GetProperty("items").EnumerateArray()).GetProperty("description").GetString());
        var payment = await Json(await Get($"/api/v2/payments/{mine.Single(m => m.Route == "payments").Id}", token));
        Assert.Equal(100, Assert.Single(payment.GetProperty("data").GetProperty("allocations").EnumerateArray()).GetProperty("amount").GetInt64());
        foreach (var kind in (string[])["invoices", "estimates", "payments"])
        {
            var id = mine.Single(m => m.Route == kind).Id;
            Assert.Equal(HttpStatusCode.OK, (await Get($"/api/v2/{kind}/{id}/email-logs", token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v2/{kind}/{theirs.Single(m => m.Route == kind).Id}/email-logs", token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/{kind}/{id}/email-logs", bobToken)).StatusCode);
        }
    }

    // Writes

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, object? body = null, string? key = null, string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        if (body is not null)
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, contentType);
        return await Client.SendAsync(request);
    }

    private async Task<int> Currency()
    {
        var id = 0;
        await WithDb(async db => id = await db.Currencies.Select(c => c.Id).FirstAsync());
        return id;
    }

    private static async Task AssertInvalid(HttpResponseMessage response, string key)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = (await Json(response)).GetProperty("errors");
        Assert.True(errors.TryGetProperty(key, out _), $"{key} not in {errors}");
    }

    [Fact]
    public async Task Customers_are_written_through_an_allow_list()
    {
        var currency = await Currency();
        var (client, secret) = await NewClient(Jane, CompanyA, "view-customer", "create-customer", "edit-customer", "delete-customer");
        var token = await Token(client, secret);

        var created = await Send(HttpMethod.Post, "/api/v2/customers", token, new
        {
            name = " Globex ", email = "ops@globex.test", currency_id = currency,
            billing = new { city = "Lyon", zip = "69001" },
        });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var data = (await Json(created)).GetProperty("data");
        var id = data.GetProperty("id").GetInt64();
        Assert.Equal("Globex", data.GetProperty("name").GetString());
        Assert.Equal("Lyon", Assert.Single(data.GetProperty("addresses").EnumerateArray()).GetProperty("city").GetString());
        Assert.False(data.TryGetProperty("password", out _));
        await WithDb(async db =>
        {
            var stored = await db.Customers.SingleAsync(c => c.Id == id);
            Assert.Equal(CompanyA, stored.CompanyId);
            Assert.Equal(Jane, stored.CreatorId);
        });

        // Anything outside the allow-list is refused, portal credentials and ownership first.
        foreach (var field in (string[])["password", "enable_portal", "company_id", "creator_id", "id"])
            await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token,
                new Dictionary<string, object?> { ["name"] = "X", ["currency_id"] = currency, [field] = "1" }), field);
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = "X", currency_id = currency, billing = new { user_id = 1 } }), "billing.user_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { currency_id = currency }), "name");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = "X" }), "currency_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = "X", currency_id = "1" }), "currency_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = "X", currency_id = 999999 }), "currency_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = 42, currency_id = currency }), "name");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = new string('x', 256), currency_id = currency }), "name");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = "Y", email = "OPS@globex.test".ToLowerInvariant(), currency_id = currency }), "email");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, new { name = "Y", email = "not-an-email", currency_id = currency }), "email");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, "[1]"), "body");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/customers", token, "{\"name\":"), "body");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await Send(HttpMethod.Post, "/api/v2/customers", token, "name=X", contentType: "application/x-www-form-urlencoded")).StatusCode);

        // PATCH writes only what it is given.
        var patched = await Send(HttpMethod.Patch, $"/api/v2/customers/{id}", token, new { phone = "0102", billing = (object?)null });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var after = (await Json(patched)).GetProperty("data");
        Assert.Equal("0102", after.GetProperty("phone").GetString());
        Assert.Equal("ops@globex.test", after.GetProperty("email").GetString());
        Assert.Empty(after.GetProperty("addresses").EnumerateArray());
        await AssertInvalid(await Send(HttpMethod.Patch, $"/api/v2/customers/{id}", token, new { name = "" }), "name");

        // Documents lock the currency and forbid deletion.
        var other = await WithCurrencies();
        await WithDb(async db =>
        {
            db.Invoices.Add(new Invoice { CompanyId = CompanyA, CustomerId = id, InvoiceNumber = "INV-L", InvoiceDate = new DateTime(2026, 1, 1), Status = "SENT", PaidStatus = "UNPAID" });
            await db.SaveChangesAsync();
        });
        await AssertInvalid(await Send(HttpMethod.Patch, $"/api/v2/customers/{id}", token, new { currency_id = other }), "currency_id");
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, $"/api/v2/customers/{id}", token)).StatusCode);
        await WithDb(db => db.Invoices.Where(i => i.CustomerId == id).ExecuteDeleteAsync());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/v2/customers/{id}", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v2/customers/{id}", token)).StatusCode);
        await WithDb(async db => Assert.False(await db.Addresses.AnyAsync(a => a.CustomerId == id)));
    }

    private async Task<int> WithCurrencies()
    {
        var id = 0;
        await WithDb(async db => id = await db.Currencies.OrderBy(c => c.Id).Select(c => c.Id).Skip(1).FirstAsync());
        return id;
    }

    [Fact]
    public async Task Writes_need_the_write_scope_bouncer_and_the_clients_company()
    {
        var currency = await Currency();
        long beta = 0;
        await WithDb(async db =>
        {
            var c = new Customer { CompanyId = CompanyB, Name = "Beta's" };
            db.Customers.Add(c);
            await db.SaveChangesAsync();
            beta = c.Id;
        });
        var (reader, readerSecret) = await NewClient(Jane, CompanyA, "view-customer");
        var readOnly = await Token(reader, readerSecret);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v2/customers", readOnly, new { name = "X", currency_id = currency })).StatusCode);

        var (bob, bobSecret) = await NewClient(Bob, CompanyA, ApiClients.Scopes);
        var bobToken = await Token(bob, bobSecret);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v2/customers", bobToken, new { name = "X", currency_id = currency })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v2/items", bobToken, new { name = "X", price = 1 })).StatusCode);

        // Jane may edit Beta's customers, but this client is bound to Acme.
        var (jane, janeSecret) = await NewClient(Jane, CompanyA, ApiClients.Scopes);
        var token = await Token(jane, janeSecret);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, $"/api/v2/customers/{beta}", token, new { name = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"/api/v2/customers/{beta}", token)).StatusCode);
        await WithDb(async db => Assert.Equal("Beta's", (await db.Customers.SingleAsync(c => c.Id == beta)).Name));

        // Every attempt is audited, refusals included, against the client and its company.
        await WithDb(async db =>
        {
            var logs = await db.ApiAuditLogs.OrderBy(a => a.Id).ToListAsync();
            Assert.Equal([403, 403, 403, 404, 404], logs.Select(a => a.Status));
            Assert.Equal([reader.Id, bob.Id, bob.Id, jane.Id, jane.Id], logs.Select(a => a.ApiClientId));
            Assert.All(logs, a => Assert.Equal(CompanyA, a.CompanyId));
            Assert.All(logs, a => Assert.Null(a.Response));
        });
    }

    [Fact]
    public async Task Idempotency_key_replays_a_creation_instead_of_repeating_it()
    {
        var (client, secret) = await NewClient(Jane, CompanyA, "create-item", "view-item");
        var token = await Token(client, secret);
        var body = new { name = "Widget", price = 1250 };

        var first = await Send(HttpMethod.Post, "/api/v2/items", token, body, key: "order-42");
        Assert.True(first.StatusCode == HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        var replay = await Send(HttpMethod.Post, "/api/v2/items", token, body, key: "order-42");
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal((await Json(first)).GetProperty("data").GetProperty("id").GetInt32(),
            (await Json(replay)).GetProperty("data").GetProperty("id").GetInt32());
        await WithDb(async db => Assert.Equal(1, await db.Items.CountAsync(i => i.CompanyId == CompanyA)));

        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "Other", price = 1 }, key: "order-42"), "idempotency_key");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, body, key: "bad key"), "idempotency_key");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, body, key: new string('k', 256)), "idempotency_key");

        // A failed request does not burn its key; keys belong to one client.
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { price = 1 }, key: "retry-me"), "name");
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/api/v2/items", token, body, key: "retry-me")).StatusCode);
        var (second, secondSecret) = await NewClient(Jane, CompanyA, "create-item");
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/api/v2/items", await Token(second, secondSecret), body, key: "order-42")).StatusCode);
        await WithDb(async db => Assert.Equal(3, await db.Items.CountAsync(i => i.CompanyId == CompanyA)));
    }

    [Fact]
    public async Task Items_validate_price_unit_and_custom_fields()
    {
        int unitA = 0, unitB = 0;
        await WithDb(async db =>
        {
            var a = new Unit { Name = "h", CompanyId = CompanyA };
            var b = new Unit { Name = "kg", CompanyId = CompanyB };
            db.Units.AddRange(a, b);
            db.CustomFields.Add(new CustomField { CompanyId = CompanyA, Name = "sku", Slug = "CUSTOM_ITEM_SKU", Label = "SKU", ModelType = "Item", Type = "Input", IsRequired = true });
            await db.SaveChangesAsync();
            (unitA, unitB) = (a.Id, b.Id);
        });
        var (client, secret) = await NewClient(Jane, CompanyA, "create-item", "edit-item", "delete-item", "view-item");
        var token = await Token(client, secret);

        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "X", price = 1 }), "custom_fields.CUSTOM_ITEM_SKU");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "X", price = -1, custom_fields = new { CUSTOM_ITEM_SKU = "A" } }), "price");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "X", price = 1.5, custom_fields = new { CUSTOM_ITEM_SKU = "A" } }), "price");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "X", price = 1, unit_id = unitB, custom_fields = new { CUSTOM_ITEM_SKU = "A" } }), "unit_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "X", price = 1, custom_fields = new { CUSTOM_ITEM_SKU = "A", CUSTOM_OTHER = "B" } }), "custom_fields.CUSTOM_OTHER");

        var created = await Send(HttpMethod.Post, "/api/v2/items", token, new { name = "Hour", price = 9000, unit_id = unitA, custom_fields = new { CUSTOM_ITEM_SKU = "H-1" } });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await Json(created)).GetProperty("data").GetProperty("id").GetInt32();
        var read = (await Json(await Get($"/api/v2/items/{id}", token))).GetProperty("data");
        Assert.Equal("H-1", read.GetProperty("custom_fields").GetProperty("CUSTOM_ITEM_SKU").GetString());
        Assert.Equal(9000, read.GetProperty("price").GetInt64());

        var patched = (await Json(await Send(HttpMethod.Patch, $"/api/v2/items/{id}", token, new { price = 9500 }))).GetProperty("data");
        Assert.Equal(9500, patched.GetProperty("price").GetInt64());
        Assert.Equal("H-1", patched.GetProperty("custom_fields").GetProperty("CUSTOM_ITEM_SKU").GetString());

        // Deleting an item keeps the document lines that used it.
        int line = 0;
        await WithDb(async db =>
        {
            var invoice = new Invoice { CompanyId = CompanyA, InvoiceNumber = "INV-I", InvoiceDate = new DateTime(2026, 1, 1), Status = "DRAFT", PaidStatus = "UNPAID" };
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
            var item = new InvoiceItem { InvoiceId = invoice.Id, CompanyId = CompanyA, ItemId = id, Name = "Hour", Price = 9500, Quantity = 1, DiscountType = "fixed" };
            db.InvoiceItems.Add(item);
            await db.SaveChangesAsync();
            line = item.Id;
        });
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/v2/items/{id}", token)).StatusCode);
        await WithDb(async db =>
        {
            Assert.False(await db.Items.AnyAsync(i => i.Id == id));
            Assert.Null((await db.InvoiceItems.SingleAsync(x => x.Id == line)).ItemId);
            Assert.False(await db.CustomFieldValues.AnyAsync(v => v.CustomFieldValuableId == id && v.CustomFieldValuableType == "item"));
        });
    }

    [Fact]
    public async Task Documents_download_as_pdf_with_the_view_ability()
    {
        long customer = 0;
        var currency = await Currency();
        await WithDb(async db =>
        {
            var c = new Customer { CompanyId = CompanyA, Name = "Client", CurrencyId = currency };
            db.Customers.Add(c);
            await db.SaveChangesAsync();
            customer = c.Id;
        });
        var sales = new Sales(Service<AppDbFactory>());
        var mine = await sales.SaveInvoiceAsync(CompanyA, Jane, new DocumentForm
        {
            CustomerId = customer, Number = "INV-PDF",
            Draft = new DocumentDraft { Items = [new DraftItem { Name = "Conseil", Price = 120000, Quantity = 1 }] },
        });
        int theirs = 0;
        await WithDb(async db =>
        {
            var i = new Invoice { CompanyId = CompanyB, InvoiceNumber = "INV-B", InvoiceDate = new DateTime(2026, 2, 1), Status = "SENT", PaidStatus = "UNPAID" };
            db.Invoices.Add(i);
            await db.SaveChangesAsync();
            theirs = i.Id;
        });

        var (client, secret) = await NewClient(Jane, CompanyA, "view-invoice");
        var token = await Token(client, secret);
        var pdf = await Get($"/api/v2/invoices/{mine}/pdf", token);
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("%PDF", Encoding.ASCII.GetString((await pdf.Content.ReadAsByteArrayAsync())[..4]));
        Assert.Equal("no-store", pdf.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v2/invoices/{theirs}/pdf", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/estimates/{mine}/pdf", token)).StatusCode);

        var (bob, bobSecret) = await NewClient(Bob, CompanyA, "view-invoice");
        Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/api/v2/invoices/{mine}/pdf", await Token(bob, bobSecret))).StatusCode);
    }

    [Fact]
    public async Task Reference_data_is_the_clients_company_and_hides_gateway_settings()
    {
        await WithDb(async db =>
        {
            db.PaymentMethods.AddRange(
                new PaymentMethod { CompanyId = CompanyA, Name = "Stripe", Settings = "{\"secret_key\":\"sk_live_x\"}" },
                new PaymentMethod { CompanyId = CompanyB, Name = "Beta cash" });
            db.Units.AddRange(new Unit { CompanyId = CompanyA, Name = "h" }, new Unit { CompanyId = CompanyB, Name = "kg" });
            db.CompanySettings.Add(new CompanySetting { CompanyId = CompanyA, Option = "currency", Value = "1" });
            await db.SaveChangesAsync();
        });
        // Reference data needs no scope beyond a valid client.
        var (client, secret) = await NewClient(Jane, CompanyA, "view-item");
        var token = await Token(client, secret);

        var methods = (await Json(await Get("/api/v2/payment-methods", token))).GetProperty("data");
        var stripe = Assert.Single(methods.EnumerateArray());
        Assert.Equal("Stripe", stripe.GetProperty("name").GetString());
        Assert.False(stripe.TryGetProperty("settings", out _));
        Assert.Equal("h", Assert.Single((await Json(await Get("/api/v2/units", token))).GetProperty("data").EnumerateArray()).GetProperty("name").GetString());
        Assert.NotEmpty((await Json(await Get("/api/v2/currencies", token))).GetProperty("data").EnumerateArray());
        Assert.NotEmpty((await Json(await Get("/api/v2/countries", token))).GetProperty("data").EnumerateArray());
        var company = (await Json(await Get("/api/v2/company", token))).GetProperty("data");
        Assert.Equal("Acme", company.GetProperty("name").GetString());
        Assert.Equal(1, company.GetProperty("currency_id").GetInt32());
        Assert.False(company.TryGetProperty("unique_hash", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v2/tax-types", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v2/company", null)).StatusCode);
    }

    /// A customer in Acme's currency, a 20 % sales tax and a token holding every scope.
    private async Task<(long Customer, int Tax, string Token)> SalesSetup()
    {
        var currency = await Currency();
        long customer = 0;
        var tax = 0;
        await WithDb(async db =>
        {
            db.CompanySettings.Add(new CompanySetting { CompanyId = CompanyA, Option = "currency", Value = currency.ToString() });
            foreach (var (kind, series) in new[] { ("invoice", "INV"), ("estimate", "EST"), ("payment", "PAY") })
                db.CompanySettings.Add(new CompanySetting { CompanyId = CompanyA, Option = $"{kind}_number_format", Value = $"{{{{SERIES:{series}}}}}{{{{DELIMITER:-}}}}{{{{SEQUENCE:6}}}}" });
            var c = new Customer { CompanyId = CompanyA, Name = "Client", CurrencyId = currency };
            var t = new TaxType { CompanyId = CompanyA, Name = "TVA", Percent = 20, TransactionType = "sales" };
            db.AddRange(c, t);
            await db.SaveChangesAsync();
            (customer, tax) = (c.Id, t.Id);
        });
        var (client, secret) = await NewClient(Jane, CompanyA, ApiClients.Scopes);
        return (customer, tax, await Token(client, secret));
    }

    [Fact]
    public async Task Invoices_are_computed_by_the_domain_from_lines_and_tax_types()
    {
        var (customer, tax, token) = await SalesSetup();
        int foreignItem = 0, foreignTax = 0;
        await WithDb(async db =>
        {
            var i = new Item { CompanyId = CompanyB, Name = "Theirs", Price = 1 };
            var t = new TaxType { CompanyId = CompanyB, Name = "Theirs", Percent = 1, TransactionType = "sales" };
            db.AddRange(i, t);
            await db.SaveChangesAsync();
            (foreignItem, foreignTax) = (i.Id, t.Id);
        });

        var created = await Send(HttpMethod.Post, "/api/v2/invoices", token, new
        {
            customer_id = customer, date = "2026-03-01", due_date = "2026-03-31",
            items = new[] { new { name = "Conseil", price = 10000, quantity = 2 } },
            taxes = new[] { new { tax_type_id = tax } },
        });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var invoice = (await Json(created)).GetProperty("data");
        var id = invoice.GetProperty("id").GetInt32();
        Assert.Equal(20000, invoice.GetProperty("sub_total").GetInt64());
        Assert.Equal(4000, invoice.GetProperty("tax").GetInt64());
        Assert.Equal(24000, invoice.GetProperty("total").GetInt64());
        Assert.Equal("DRAFT", invoice.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(invoice.GetProperty("invoice_number").GetString()));
        Assert.Equal("TVA", Assert.Single(invoice.GetProperty("taxes").EnumerateArray()).GetProperty("name").GetString());
        Assert.False(invoice.TryGetProperty("unique_hash", out _));

        // Amounts, rates and ownership are never the client's to say.
        foreach (var field in (string[])["total", "tax", "due_amount", "status", "company_id", "unique_hash"])
            await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new Dictionary<string, object?>
                { ["customer_id"] = customer, ["date"] = "2026-03-01", ["items"] = new[] { new { name = "X", price = 1 } }, [field] = 1 }), field);
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new
            { customer_id = customer, date = "2026-03-01", items = new[] { new { name = "X", price = 1, total = 999 } } }), "items.0.total");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new
            { customer_id = customer, date = "2026-03-01", items = new[] { new { name = "X", price = 1 } }, taxes = new[] { new { tax_type_id = tax, percent = 0 } } }), "taxes.0.percent");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new
            { customer_id = customer, date = "2026-03-01", items = new[] { new { name = "X", price = 1, item_id = foreignItem } } }), "items.0.item_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new
            { customer_id = customer, date = "2026-03-01", items = new[] { new { name = "X", price = 1 } }, taxes = new[] { new { tax_type_id = foreignTax } } }), "taxes.0.tax_type_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new { customer_id = customer, date = "2026-03-01", items = Array.Empty<object>() }), "items");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new
            { customer_id = customer, date = "2026-03-01", items = new[] { new { name = "X", price = 1, quantity = 0 } } }), "items.0.quantity");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/invoices", token, new
            { customer_id = customer, date = "2026-03-01", discount_type = "free", items = new[] { new { name = "X", price = 1 } } }), "discount_type");

        // PATCH keeps the lines it is not given and recomputes the totals.
        var patched = (await Json(await Send(HttpMethod.Patch, $"/api/v2/invoices/{id}", token, new { discount = 10, discount_type = "percentage" }))).GetProperty("data");
        Assert.Equal(20000, patched.GetProperty("sub_total").GetInt64());
        Assert.Equal(2000, patched.GetProperty("discount_val").GetInt64());
        Assert.Equal(21600, patched.GetProperty("total").GetInt64());
        Assert.Single(patched.GetProperty("items").EnumerateArray());

        // The PDF reflects it, and the domain's rules still hold: an invoice with payments stays.
        Assert.Equal(HttpStatusCode.OK, (await Get($"/api/v2/invoices/{id}/pdf", token)).StatusCode);
        await WithDb(db => db.Invoices.Where(i => i.Id == id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, "SENT")));
        var payment = await Send(HttpMethod.Post, "/api/v2/payments", token, new
            { customer_id = customer, payment_date = "2026-03-10", amount = 5000, allocations = new[] { new { invoice_id = id, amount = 5000 } } });
        Assert.True(payment.StatusCode == HttpStatusCode.Created, await payment.Content.ReadAsStringAsync());
        await AssertInvalid(await Send(HttpMethod.Delete, $"/api/v2/invoices/{id}", token), "request");
        await WithDb(async db => Assert.Equal("PARTIALLY_PAID", (await db.Invoices.SingleAsync(i => i.Id == id)).PaidStatus));
    }

    [Fact]
    public async Task Payments_are_allocated_by_the_domain_within_the_company()
    {
        var (customer, _, token) = await SalesSetup();
        var sales = new Sales(Service<AppDbFactory>());
        var invoice = await sales.SaveInvoiceAsync(CompanyA, Jane, new DocumentForm
        {
            CustomerId = customer, Number = "INV-P",
            Draft = new DocumentDraft { Items = [new DraftItem { Name = "Conseil", Price = 10000, Quantity = 1 }] },
        });
        await sales.MarkInvoiceSentAsync(CompanyA, invoice);
        var theirs = 0;
        await WithDb(async db =>
        {
            var i = new Invoice { CompanyId = CompanyB, InvoiceNumber = "INV-B", InvoiceDate = new DateTime(2026, 1, 1), Status = "SENT", PaidStatus = "UNPAID", Total = 100, DueAmount = 100 };
            db.Invoices.Add(i);
            await db.SaveChangesAsync();
            theirs = i.Id;
        });

        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/payments", token, new
            { customer_id = customer, payment_date = "2026-03-10", amount = 100, allocations = new[] { new { invoice_id = theirs, amount = 100 } } }), "allocations.0.invoice_id");
        // Over-allocation: the domain refuses, in French like the UI.
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/payments", token, new
            { customer_id = customer, payment_date = "2026-03-10", amount = 20000, allocations = new[] { new { invoice_id = invoice, amount = 20000 } } }), "request");
        await WithDb(async db => Assert.False(await db.Payments.AnyAsync()));

        var created = await Send(HttpMethod.Post, "/api/v2/payments", token, new
            { customer_id = customer, payment_date = "2026-03-10", amount = 15000, allocations = new[] { new { invoice_id = invoice, amount = 10000 } } });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var payment = (await Json(created)).GetProperty("data");
        var id = payment.GetProperty("id").GetInt64();
        Assert.Equal(10000, Assert.Single(payment.GetProperty("allocations").EnumerateArray()).GetProperty("amount").GetInt64());
        await WithDb(async db => Assert.Equal("PAID", (await db.Invoices.SingleAsync(i => i.Id == invoice)).PaidStatus));

        // Moving the money off the invoice reopens it; deleting the payment too.
        var patched = (await Json(await Send(HttpMethod.Patch, $"/api/v2/payments/{id}", token, new { allocations = Array.Empty<object>() }))).GetProperty("data");
        Assert.Empty(patched.GetProperty("allocations").EnumerateArray());
        Assert.Equal(15000, patched.GetProperty("amount").GetInt64());
        await WithDb(async db => Assert.Equal("UNPAID", (await db.Invoices.SingleAsync(i => i.Id == invoice)).PaidStatus));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/v2/payments/{id}", token)).StatusCode);
        await WithDb(async db => Assert.False(await db.Payments.AnyAsync(p => p.Id == id)));
    }

    [Fact]
    public async Task Estimates_and_expenses_round_trip()
    {
        var (customer, tax, token) = await SalesSetup();
        var estimate = await Send(HttpMethod.Post, "/api/v2/estimates", token, new
        {
            customer_id = customer, date = "2026-03-01", tax_per_item = true,
            items = new[] { new { name = "Audit", price = 5000, quantity = 1, taxes = new[] { new { tax_type_id = tax } } } },
        });
        Assert.True(estimate.StatusCode == HttpStatusCode.Created, await estimate.Content.ReadAsStringAsync());
        var e = (await Json(estimate)).GetProperty("data");
        Assert.Equal(6000, e.GetProperty("total").GetInt64());
        var estimateId = e.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/v2/estimates/{estimateId}", token)).StatusCode);
        await WithDb(async db => Assert.False(await db.Estimates.AnyAsync(x => x.Id == estimateId)));

        int category = 0, theirCategory = 0;
        await WithDb(async db =>
        {
            var a = new ExpenseCategory { CompanyId = CompanyA, Name = "Travel" };
            var b = new ExpenseCategory { CompanyId = CompanyB, Name = "Theirs" };
            db.AddRange(a, b);
            await db.SaveChangesAsync();
            (category, theirCategory) = (a.Id, b.Id);
        });
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/expenses", token, new { expense_category_id = theirCategory, expense_date = "2026-03-02", amount = 100 }), "expense_category_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/expenses", token, new { expense_category_id = category, expense_date = "02/03/2026", amount = 100 }), "expense_date");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/expenses", token, new { expense_category_id = category, expense_date = "2026-03-02", amount = 0 }), "amount");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/expenses", token, new { expense_category_id = category, expense_date = "2026-03-02", amount = 100, attachment_receipt = "../../etc/passwd" }), "attachment_receipt");

        var created = await Send(HttpMethod.Post, "/api/v2/expenses", token, new { expense_category_id = category, expense_date = "2026-03-02", amount = 4200, customer_id = customer, notes = "Train" });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var expense = (await Json(created)).GetProperty("data");
        var expenseId = expense.GetProperty("id").GetInt32();
        Assert.Equal(4200, expense.GetProperty("base_amount").GetInt64());
        var patched = (await Json(await Send(HttpMethod.Patch, $"/api/v2/expenses/{expenseId}", token, new { amount = 5000 }))).GetProperty("data");
        Assert.Equal(5000, patched.GetProperty("base_amount").GetInt64());
        Assert.Equal("Train", patched.GetProperty("notes").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/v2/expenses/{expenseId}", token)).StatusCode);
        await WithDb(async db => Assert.False(await db.Expenses.AnyAsync(x => x.Id == expenseId)));
    }

    [Fact]
    public async Task A_key_still_in_progress_is_not_run_twice()
    {
        var (customer, _, token) = await SalesSetup();
        // Without a number format and without a number, the client is told which field to send.
        await WithDb(db => db.CompanySettings.Where(x => x.Option == "payment_number_format").ExecuteDeleteAsync());
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/payments", token, new { customer_id = customer, payment_date = "2026-03-10", amount = 100 }), "payment_number");
        var client = 0;
        await WithDb(async db => client = await db.ApiClients.Select(c => c.Id).SingleAsync());
        var body = JsonSerializer.Serialize(new { customer_id = customer, payment_date = "2026-03-10", amount = 100, payment_number = "PAY-1" });
        // What a twin request leaves behind while its creation is running.
        await WithDb(async db =>
        {
            db.ApiAuditLogs.Add(new ApiAuditLog { ApiClientId = client, CompanyId = CompanyA, Method = "POST", Path = "/api/v2/payments", Status = 0, IdempotencyKey = "twin", RequestHash = PersonalAccessToken.Hash(body) });
            await db.SaveChangesAsync();
        });
        var response = await Send(HttpMethod.Post, "/api/v2/payments", token, body, key: "twin");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await WithDb(async db => Assert.False(await db.Payments.AnyAsync()));

        // Through the domain's own transaction, a replay still returns the first payment.
        var first = await Send(HttpMethod.Post, "/api/v2/payments", token, body, key: "once");
        var again = await Send(HttpMethod.Post, "/api/v2/payments", token, body, key: "once");
        Assert.True(first.StatusCode == HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        Assert.Equal("true", again.Headers.GetValues("Idempotent-Replayed").Single());
        await WithDb(async db => Assert.Equal(1, await db.Payments.CountAsync()));
    }

    [Fact]
    public void Clients_only_get_read_scopes_and_unguessable_secrets()
    {
        var (client, secret) = ApiClients.Create(1, 1, "x", ["view-invoice", "dashboard", "*"], null);
        Assert.Equal("view-invoice", client.Scopes);
        Assert.Equal(48, secret.Length);
        Assert.NotEqual(secret, client.SecretHash);
        Assert.Throws<ArgumentException>(() => ApiClients.Create(1, 1, "x", ["*"], null));
    }
}
