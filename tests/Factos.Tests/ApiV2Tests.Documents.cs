using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Factos.Api.V2;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// /api/v2 beyond plain records: document actions, recurring invoices, purchases, files.
public partial class ApiV2Tests
{
    private static async Task<JsonElement> Data(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await Json(response)).GetProperty("data");
    }

    [Fact]
    public async Task Every_action_checks_scope_record_and_bouncer()
    {
        List<(string Route, string Ability, long Id)> mine = await SeedEverything(CompanyA), theirs = await SeedEverything(CompanyB);
        (ApiClient all, string secret) = await NewClient(Jane, CompanyA, ApiClients.Scopes);
        string token = await Token(all, secret);
        (ApiClient bob, string bobSecret) = await NewClient(Bob, CompanyA, ApiClients.Scopes);
        string bobToken = await Token(bob, bobSecret);
        IDataProtectionProvider protection = Service<IDataProtectionProvider>();

        // (method, resource, what follows the id, abilities it takes)
        (HttpMethod, string, string, string[])[] actions =
        [
            (HttpMethod.Post, "invoices", "/send", ["send-invoice"]), (HttpMethod.Post, "estimates", "/send", ["send-estimate"]),
            (HttpMethod.Post, "payments", "/send", ["send-payment"]), (HttpMethod.Post, "invoices", "/mark-sent", ["send-invoice"]),
            (HttpMethod.Post, "estimates", "/status", ["send-estimate"]), (HttpMethod.Post, "estimates", "/convert", ["edit-estimate", "create-invoice"]),
            (HttpMethod.Post, "invoices", "/credit-notes", ["edit-invoice", "create-invoice"]), (HttpMethod.Post, "payments", "/apply", ["edit-payment"]),
            (HttpMethod.Patch, "recurring-invoices", "", ["edit-recurring-invoice"]), (HttpMethod.Delete, "recurring-invoices", "", ["delete-recurring-invoice"]),
            (HttpMethod.Patch, "suppliers", "", ["edit-supplier"]), (HttpMethod.Delete, "suppliers", "", ["delete-supplier"]),
            (HttpMethod.Patch, "bills", "", ["edit-bill"]), (HttpMethod.Post, "bills", "/open", ["edit-bill"]), (HttpMethod.Post, "bills", "/void", ["delete-bill"]),
            (HttpMethod.Patch, "supplier-payments", "", ["edit-supplier-payment"]), (HttpMethod.Post, "supplier-payments", "/void", ["delete-supplier-payment"]),
            (HttpMethod.Patch, "supplier-credits", "", ["edit-supplier-credit"]), (HttpMethod.Post, "supplier-credits", "/void", ["delete-supplier-credit"]),
            (HttpMethod.Post, "supplier-refunds", "/void", ["delete-supplier-refund"]),
            (HttpMethod.Post, "expenses", "/files", ["edit-expense"]), (HttpMethod.Delete, "expenses", "/files/x.pdf", ["edit-expense"]),
            (HttpMethod.Get, "expenses", "/files", ["view-expense"]), (HttpMethod.Get, "expenses", "/files/x.pdf", ["view-expense"]),
        ];
        foreach ((HttpMethod method, string resource, string suffix, string[] abilities) in actions)
        {
            string own = $"/api/v2/{resource}/{mine.Single(m => m.Route == resource).Id}{suffix}";
            string other = $"/api/v2/{resource}/{theirs.Single(m => m.Route == resource).Id}{suffix}";
            foreach (string ability in abilities)
            {
                string narrowed = ApiClients.IssueToken(protection, all, ApiClients.Scopes.Where(s => s != ability));
                HttpResponseMessage unscoped = await Send(method, own, narrowed);
                Assert.True(unscoped.StatusCode == HttpStatusCode.Forbidden, $"{method} {own} without {ability}: {unscoped.StatusCode}");
            }
            HttpResponseMessage foreign = await Send(method, other, token);
            Assert.True(foreign.StatusCode == HttpStatusCode.NotFound, $"{method} {other}: {foreign.StatusCode}");
            HttpResponseMessage unauthorized = await Send(method, own, bobToken);
            Assert.True(unauthorized.StatusCode == HttpStatusCode.Forbidden, $"{method} {own} as bob: {unauthorized.StatusCode}");
        }

        foreach (string resource in (string[])["recurring-invoice", "supplier", "bill", "supplier-credit", "supplier-payment", "supplier-refund"])
        {
            string narrowed = ApiClients.IssueToken(protection, all, ApiClients.Scopes.Where(s => s != $"create-{resource}"));
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v2/{resource}s", narrowed, new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/v2/{resource}s", bobToken, new { })).StatusCode);
        }
        // Every scope at once fits the column (SQLite would not say so).
        Assert.True(string.Join(' ', ApiClients.Scopes).Length <= 1000);
    }

    [Fact]
    public async Task Documents_are_sent_converted_credited_and_settled()
    {
        (long customer, int tax, string token) = await SalesSetup();
        await WithDb(async db =>
        {
            db.CompanySettings.Add(new CompanySetting { CompanyId = CompanyA, Option = "credit_note_number_format", Value = "{{SERIES:CN}}{{DELIMITER:-}}{{SEQUENCE:6}}" });
            await db.SaveChangesAsync();
        });
        JsonElement estimate = await Data(await Send(HttpMethod.Post, "/api/v2/estimates", token, new
        {
            customer_id = customer, date = "2026-03-01", items = new[] { new { name = "Conseil", price = 10000, quantity = 2 } },
            taxes = new[] { new { tax_type_id = tax } },
        }), HttpStatusCode.Created);
        int estimateId = estimate.GetProperty("id").GetInt32();
        await AssertInvalid(await Send(HttpMethod.Post, $"/api/v2/estimates/{estimateId}/status", token, new { status = "VIEWED" }), "status");
        Assert.Equal("REJECTED", (await Data(await Send(HttpMethod.Post, $"/api/v2/estimates/{estimateId}/status", token, new { status = "REJECTED" }))).GetProperty("status").GetString());

        // A retried conversion answers the same invoice.
        JsonElement invoice = await Data(await Send(HttpMethod.Post, $"/api/v2/estimates/{estimateId}/convert", token, key: "conv"), HttpStatusCode.Created);
        int id = invoice.GetProperty("id").GetInt32();
        Assert.Equal(24000, invoice.GetProperty("total").GetInt64());
        Assert.Equal(id, (await Data(await Send(HttpMethod.Post, $"/api/v2/estimates/{estimateId}/convert", token, key: "conv"), HttpStatusCode.Created)).GetProperty("id").GetInt32());
        await WithDb(async db =>
        {
            Assert.Equal(1, await db.Invoices.CountAsync());
            Assert.Equal("ACCEPTED", (await db.Estimates.SingleAsync()).Status);
        });

        // Sending: refused without a recipient, a server or a valid address, and nothing logged.
        string send = $"/api/v2/invoices/{id}/send";
        await AssertInvalid(await Send(HttpMethod.Post, send, token, new { }), "request");
        using SmtpSink sink = new();
        await Service<Mailer>().SaveAsync(CompanyA, new SmtpSettings { Host = "127.0.0.1", Port = sink.Port, Encryption = "none", FromName = "Acme", FromMail = "acme@acme.test" }, enabled: true);
        await AssertInvalid(await Send(HttpMethod.Post, send, token, new { to = "client@client.test, nobody" }), "request");
        await AssertInvalid(await Send(HttpMethod.Post, send, token, new { to = "client@client.test", from = "boss@acme.test" }), "from");
        await WithDb(async db => Assert.False(await db.EmailLogs.AnyAsync()));
        Assert.Empty(sink.Messages);
        JsonElement sent = await Data(await Send(HttpMethod.Post, send, token, new { to = "client@client.test", bcc = "hidden@client.test", subject = "Facture {INVOICE_NUMBER}" }, key: "mail"));
        Assert.Equal("SENT", sent.GetProperty("status").GetString());
        await Send(HttpMethod.Post, send, token, new { to = "client@client.test", bcc = "hidden@client.test", subject = "Facture {INVOICE_NUMBER}" }, key: "mail");
        Assert.DoesNotContain("hidden@client.test", Assert.Single(sink.Messages));   // Bcc: envelope only
        MimeKit.MimeMessage mail = MimeKit.MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(sink.Messages))));
        Assert.Equal($"Facture {invoice.GetProperty("invoice_number").GetString()}", mail.Subject);

        // Credit one of the two units, then the rest.
        int line = invoice.GetProperty("items")[0].GetProperty("id").GetInt32();
        string credit = $"/api/v2/invoices/{id}/credit-notes";
        await AssertInvalid(await Send(HttpMethod.Post, credit, token, new { items = new[] { new { invoice_item_id = line + 999, quantity = 1 } } }), "items.0.invoice_item_id");
        await AssertInvalid(await Send(HttpMethod.Post, credit, token, new { items = new[] { new { invoice_item_id = line, quantity = 3 } } }), "request");
        JsonElement note = await Data(await Send(HttpMethod.Post, credit, token, new { reason = "Geste", items = new[] { new { invoice_item_id = line, quantity = 1 } } }), HttpStatusCode.Created);
        Assert.Equal(-12000, note.GetProperty("total").GetInt64());
        Assert.Equal("CREDIT_NOTE", note.GetProperty("type").GetString());
        Assert.Equal("CN-000001", note.GetProperty("invoice_number").GetString());

        // An advance settles what is left, not more.
        JsonElement payment = await Data(await Send(HttpMethod.Post, "/api/v2/payments", token, new { customer_id = customer, payment_date = "2026-03-10", amount = 15000 }), HttpStatusCode.Created);
        string apply = $"/api/v2/payments/{payment.GetProperty("id").GetInt64()}/apply";
        await AssertInvalid(await Send(HttpMethod.Post, apply, token, new { invoice_id = id, amount = 12001 }), "request");
        JsonElement applied = await Data(await Send(HttpMethod.Post, apply, token, new { invoice_id = id, amount = 12000 }));
        Assert.Equal(12000, Assert.Single(applied.GetProperty("allocations").EnumerateArray()).GetProperty("amount").GetInt64());
        await AssertInvalid(await Send(HttpMethod.Post, credit, token, new { }), "request");
        await WithDb(async db => Assert.Equal((0L, "PAID"), await db.Invoices.Where(i => i.Id == id).Select(i => new ValueTuple<long, string>(i.DueAmount, i.PaidStatus)).SingleAsync()));
    }

    [Fact]
    public async Task Recurring_invoices_round_trip_and_mailing_needs_the_send_scope()
    {
        (long customer, int tax, string token) = await SalesSetup();
        object Body(string frequency, bool send = false) => new
        {
            customer_id = customer, starts_at = "2026-01-01", frequency, send_automatically = send,
            items = new[] { new { name = "Abonnement", price = 5000 } }, taxes = new[] { new { tax_type_id = tax } },
        };
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/recurring-invoices", token, Body("monthly")), "frequency");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/recurring-invoices", token, Body("0 0 30 2 *")), "frequency");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/recurring-invoices", token, new { next_invoice_at = "2026-01-01" }), "next_invoice_at");

        JsonElement created = await Data(await Send(HttpMethod.Post, "/api/v2/recurring-invoices", token, Body("0 0 1 * *")), HttpStatusCode.Created);
        string url = $"/api/v2/recurring-invoices/{created.GetProperty("id").GetInt64()}";
        Assert.Equal(6000, created.GetProperty("total").GetInt64());
        Assert.Equal("ACTIVE", created.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, created.GetProperty("next_invoice_at").ValueKind);

        // What is not sent stays, lines and taxes included.
        JsonElement patched = await Data(await Send(HttpMethod.Patch, url, token, new { status = "ON_HOLD", limit_by = "COUNT", limit_count = 12 }));
        Assert.Equal(("ON_HOLD", 12, 6000L), (patched.GetProperty("status").GetString(), patched.GetProperty("limit_count").GetInt32(), patched.GetProperty("total").GetInt64()));
        Assert.Single(patched.GetProperty("items").EnumerateArray());
        await AssertInvalid(await Send(HttpMethod.Patch, url, token, new { limit_by = "DATE" }), "request");
        await AssertInvalid(await Send(HttpMethod.Patch, url, token, new { frequency = (string?)null }), "frequency");

        ApiClient client = null!;
        await WithDb(async db => client = await db.ApiClients.SingleAsync());
        string silent = ApiClients.IssueToken(Service<IDataProtectionProvider>(), client, ApiClients.Scopes.Where(s => s != "send-invoice"));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v2/recurring-invoices", silent, Body("0 0 1 * *", send: true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Patch, url, silent, new { send_automatically = true })).StatusCode);
        Assert.True((await Data(await Send(HttpMethod.Patch, url, token, new { send_automatically = true }))).GetProperty("send_automatically").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, url, token)).StatusCode);
        await WithDb(async db => Assert.False(await db.RecurringInvoices.AnyAsync() || await db.InvoiceItems.AnyAsync()));
    }

    [Fact]
    public async Task Purchases_go_from_supplier_to_refund()
    {
        (_, int salesTax, string token) = await SalesSetup();
        int currency = await Currency(), foreign = await WithCurrencies(), category = 0, theirCategory = 0, tax = 0;
        await WithDb(async db =>
        {
            ExpenseCategory a = new() { CompanyId = CompanyA, Name = "Office" }, b = new() { CompanyId = CompanyB, Name = "Theirs" };
            TaxType t = new() { CompanyId = CompanyA, Name = "TVA", Percent = 20, Type = "GENERAL", TransactionType = "purchases" };
            db.AddRange(a, b, t);
            await db.SaveChangesAsync();
            (category, theirCategory, tax) = (a.Id, b.Id, t.Id);
        });

        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/suppliers", token, new { name = "Paper", currency_id = currency, website = "javascript:alert(1)" }), "website");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/suppliers", token, new { name = "Paper", currency_id = currency, expense_category_id = theirCategory }), "expense_category_id");
        JsonElement supplier = await Data(await Send(HttpMethod.Post, "/api/v2/suppliers", token, new { name = "Paper", currency_id = currency, payment_terms = 10 }), HttpStatusCode.Created);
        long supplierId = supplier.GetProperty("id").GetInt64();
        JsonElement renamed = await Data(await Send(HttpMethod.Patch, $"/api/v2/suppliers/{supplierId}", token, new { name = "Paper Co" }));
        Assert.Equal(("Paper Co", 10), (renamed.GetProperty("name").GetString(), renamed.GetProperty("payment_terms").GetInt32()));

        object Bill(int taxId, int categoryId) => new
        {
            supplier_id = supplierId, document_date = "2026-03-01", reference = "F-1",
            items = new[] { new { description = "Papier", expense_category_id = categoryId, quantity = 4, price = 2500, taxes = new[] { new { tax_type_id = taxId } } } },
        };
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/bills", token, Bill(salesTax, category)), "items.0.taxes.0.tax_type_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/bills", token, Bill(tax, theirCategory)), "items.0.expense_category_id");
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/bills", token, new { supplier_id = supplierId, document_date = "2026-03-01", total = 1 }), "total");
        // A foreign currency is never recorded at a rate of 1 by default.
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/bills", token, new
            { supplier_id = supplierId, document_date = "2026-03-01", currency_id = foreign, items = new[] { new { description = "X", expense_category_id = category, price = 1 } } }), "request");
        JsonElement bill = await Data(await Send(HttpMethod.Post, "/api/v2/bills", token, Bill(tax, category)), HttpStatusCode.Created);
        long billId = bill.GetProperty("id").GetInt64();
        Assert.Equal(("DRAFT", 12000L, "2026-03-11"), (bill.GetProperty("status").GetString(), bill.GetProperty("total").GetInt64(), bill.GetProperty("due_date").GetString()![..10]));
        Assert.Equal("OPEN", (await Data(await Send(HttpMethod.Post, $"/api/v2/bills/{billId}/open", token))).GetProperty("status").GetString());

        // Credit one ream out of four, pay the rest with an advance on top.
        long line = bill.GetProperty("items")[0].GetProperty("id").GetInt64();
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/supplier-credits", token, new { source_bill_id = billId, supplier_id = supplierId, document_date = "2026-03-02", items = new[] { new { bill_item_id = line, quantity = 1 } } }), "supplier_id");
        JsonElement credit = await Data(await Send(HttpMethod.Post, "/api/v2/supplier-credits", token, new { source_bill_id = billId, document_date = "2026-03-02", items = new[] { new { bill_item_id = line, quantity = 1 } } }), HttpStatusCode.Created);
        string creditUrl = $"/api/v2/supplier-credits/{credit.GetProperty("id").GetInt64()}";
        Assert.Equal(3000, credit.GetProperty("total").GetInt64());
        await AssertInvalid(await Send(HttpMethod.Patch, creditUrl, token, new { }), "allocations");
        await Data(await Send(HttpMethod.Patch, creditUrl, token, new { allocations = new[] { new { bill_id = billId, amount = 3000 } } }));
        JsonElement payment = await Data(await Send(HttpMethod.Post, "/api/v2/supplier-payments", token, new
            { supplier_id = supplierId, payment_date = "2026-03-05", amount = 10000, allocations = new[] { new { bill_id = billId, amount = 9000 } } }), HttpStatusCode.Created);
        long paymentId = payment.GetProperty("id").GetInt64();
        Assert.Equal(0, (await Data(await Get($"/api/v2/bills/{billId}", token))).GetProperty("due_amount").GetInt64());

        // The unallocated part comes back, not more; then everything unwinds in order.
        await AssertInvalid(await Send(HttpMethod.Post, "/api/v2/supplier-refunds", token, new { supplier_payment_id = paymentId, payment_date = "2026-03-06", amount = 1001 }), "request");
        JsonElement refund = await Data(await Send(HttpMethod.Post, "/api/v2/supplier-refunds", token, new { supplier_payment_id = paymentId, payment_date = "2026-03-06", amount = 1000 }), HttpStatusCode.Created);
        await AssertInvalid(await Send(HttpMethod.Post, $"/api/v2/bills/{billId}/void", token, new { }), "reason");
        await AssertInvalid(await Send(HttpMethod.Post, $"/api/v2/bills/{billId}/void", token, new { reason = "Erreur" }), "request");
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, $"/api/v2/suppliers/{supplierId}", token)).StatusCode);
        // Financially locked: the reference still changes, the amounts do not.
        Assert.Equal("F-2", (await Data(await Send(HttpMethod.Patch, $"/api/v2/bills/{billId}", token, new { reference = "F-2" }))).GetProperty("reference").GetString());
        await AssertInvalid(await Send(HttpMethod.Patch, $"/api/v2/bills/{billId}", token, new { document_date = "2026-02-01" }), "request");
        await Data(await Send(HttpMethod.Post, $"/api/v2/supplier-refunds/{refund.GetProperty("id").GetInt64()}/void", token, new { reason = "Erreur" }));
        await Data(await Send(HttpMethod.Patch, $"/api/v2/supplier-payments/{paymentId}", token, new { allocations = Array.Empty<object>() }));
        await Data(await Send(HttpMethod.Post, $"/api/v2/supplier-payments/{paymentId}/void", token, new { reason = "Erreur" }));
        await Data(await Send(HttpMethod.Patch, creditUrl, token, new { allocations = Array.Empty<object>() }));
        await Data(await Send(HttpMethod.Post, creditUrl + "/void", token, new { reason = "Erreur" }));
        Assert.Equal("VOID", (await Data(await Send(HttpMethod.Post, $"/api/v2/bills/{billId}/void", token, new { reason = "Erreur" }))).GetProperty("status").GetString());

        JsonElement unused = await Data(await Send(HttpMethod.Post, "/api/v2/suppliers", token, new { name = "Unused", currency_id = currency }), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/v2/suppliers/{unused.GetProperty("id").GetInt64()}", token)).StatusCode);
    }

    [Fact]
    public async Task Expense_files_are_uploaded_listed_downloaded_and_removed()
    {
        long id = (await SeedEverything(CompanyA)).Single(m => m.Route == "expenses").Id;
        (ApiClient client, string secret) = await NewClient(Jane, CompanyA, "view-expense", "edit-expense");
        string token = await Token(client, secret), url = $"/api/v2/expenses/{id}/files";
        async Task<HttpResponseMessage> Upload(string name, byte[] content, string field = "file")
        {
            using MultipartFormDataContent form = new() { { new ByteArrayContent(content), field, name } };
            using HttpRequestMessage request = new(HttpMethod.Post, url) { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await Client.SendAsync(request);
        }

        byte[] receipt = new byte[100_000];   // more than a JSON body may weigh
        Random.Shared.NextBytes(receipt);
        Assert.Equal("reçu.pdf", Assert.Single((await Data(await Upload("reçu.pdf", receipt), HttpStatusCode.Created)).EnumerateArray()).GetProperty("name").GetString());
        // A path sent as a name never leaves the expense's folder.
        JsonElement files = await Data(await Upload("../../../evil.txt", [1]), HttpStatusCode.Created);
        Assert.Equal(["evil.txt", "reçu.pdf"], files.EnumerateArray().Select(f => f.GetProperty("name").GetString()!).Order());
        await Data(await Upload("..", [1]), HttpStatusCode.Created);
        Assert.Equal(3, (await Data(await Get(url, token))).GetArrayLength());

        HttpResponseMessage download = await Get($"{url}/{Uri.EscapeDataString("reçu.pdf")}", token);
        Assert.Equal(receipt, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(("application/octet-stream", "attachment"), (download.Content.Headers.ContentType?.MediaType, download.Content.Headers.ContentDisposition?.DispositionType));
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"{url}/..%2F..%2Fapp.db", token)).StatusCode);

        await AssertInvalid(await Upload("vide.pdf", []), "file");
        await AssertInvalid(await Upload("x.pdf", [1], field: "other"), "file");
        await AssertInvalid(await Upload(new string('x', 201), [1]), "file");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Send(HttpMethod.Post, url, token, new { file = "x" })).StatusCode);
        HttpResponseMessage tooBig = await Upload("gros.bin", new byte[ExpenseFiles.MaxBytes + 1]);
        Assert.True(tooBig.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge, tooBig.StatusCode.ToString());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"{url}/evil.txt", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"{url}/evil.txt", token)).StatusCode);
        Assert.Equal(2, (await Data(await Get(url, token))).GetArrayLength());
    }
}
