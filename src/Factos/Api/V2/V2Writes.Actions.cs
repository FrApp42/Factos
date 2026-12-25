using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.V2;

/// What a sales document can go through besides being edited: sent, marked, converted,
/// credited, settled with a payment's unallocated money. All take an `Idempotency-Key`.
public partial class V2WriteController
{
    /// The creator of a record of the client's company (Bouncer's `only_owned`).
    private sealed record Owner(int? CreatorId);

    private Task<Owner?> InvoiceOwner(int id)
        => db.Invoices.Where(i => i.Id == id && i.CompanyId == Company).Select(i => new Owner(i.CreatorId)).SingleOrDefaultAsync();

    private Task<Owner?> EstimateOwner(int id)
        => db.Estimates.Where(e => e.Id == id && e.CompanyId == Company).Select(e => new Owner(e.CreatorId)).SingleOrDefaultAsync();

    private Task<Owner?> PaymentOwner(long id)
        => db.Payments.Where(p => p.Id == id && p.CompanyId == Company).Select(p => new Owner(p.CreatorId)).SingleOrDefaultAsync();

    // Sending by e-mail

    [HttpPost("invoices/{id:int}/send")]
    public async Task<IActionResult> SendInvoice(int id, [FromServices] DocumentMailer mailer)
        => await SendAsync("send-invoice", "invoice", DocumentData.Invoice, id, await InvoiceOwner(id), mailer,
            () => ReadBackDocument(DocumentData.Invoice, id));

    [HttpPost("estimates/{id:int}/send")]
    public async Task<IActionResult> SendEstimate(int id, [FromServices] DocumentMailer mailer)
        => await SendAsync("send-estimate", "estimate", DocumentData.Estimate, id, await EstimateOwner(id), mailer,
            () => ReadBackDocument(DocumentData.Estimate, id));

    [HttpPost("payments/{id:long}/send")]
    public async Task<IActionResult> SendPayment(long id, [FromServices] DocumentMailer mailer)
        => await SendAsync("send-payment", "customer_payment", DocumentData.Payment, id, await PaymentOwner(id), mailer,
            () => ReadBackPayment(id));

    /// Every field is optional: what is absent comes from the customer and the company's mail
    /// settings, as the UI prefills it.
    private Task<IActionResult> SendAsync(string ability, string type, string kind, long id, Owner? owner, DocumentMailer mailer,
        Func<Task<Dictionary<string, object?>>> readBack)
        => Write(ability, new BouncerModel(type, id, owner?.CreatorId), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["to", "cc", "bcc", "subject", "body"], "");
            string? to = Str(v, body, "to", 255), cc = Str(v, body, "cc", 1000), bcc = Str(v, body, "bcc", 1000),
                subject = Str(v, body, "subject", 255), message = Str(v, body, "body", MaxBody);
            if (v.Failed)
                return (v.Result(), id);

            IServiceProvider services = HttpContext.RequestServices;
            DocumentData data = (await DocumentData.LoadAsync(
                services.GetRequiredService<AppDbFactory>(), services.GetRequiredService<Sales>(), kind, id, Company))!;
            SendForm form = DocumentMailer.Prepare(data);
            form.To = to ?? form.To;
            form.Cc = cc;
            form.Bcc = bcc;
            form.Subject = subject ?? form.Subject;
            form.Body = message ?? form.Body;
            // The configured address first: the Host header is the caller's to choose, and it ends up in the mail's link.
            string baseUrl = services.GetRequiredService<IConfiguration>()["App:Url"] is { Length: > 0 } url
                ? url : $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
            await mailer.SendAsync(data, form, baseUrl);
            return (Ok(await readBack()), id);
        }, exists: owner is not null, transaction: false);

    // Statuses

    /// A draft handed over outside Factos. Same ability as sending it, as upstream.
    [HttpPost("invoices/{id:int}/mark-sent")]
    public async Task<IActionResult> MarkInvoiceSent(int id, [FromServices] Sales sales)
    {
        Owner? owner = await InvoiceOwner(id);
        return await Write("send-invoice", new BouncerModel("invoice", id, owner?.CreatorId), creating: true, async _ =>
        {
            await sales.MarkInvoiceSentAsync(Company, id);
            return (Ok(await ReadBackDocument(DocumentData.Invoice, id)), id);
        }, exists: owner is not null, body: false, transaction: false);
    }

    [HttpPost("estimates/{id:int}/status")]
    public async Task<IActionResult> SetEstimateStatus(int id, [FromServices] Sales sales)
    {
        Owner? owner = await EstimateOwner(id);
        return await Write("send-estimate", new BouncerModel("estimate", id, owner?.CreatorId), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["status"], "");
            string? status = Choice(v, body, "status", [Sales.Sent, Sales.Accepted, Sales.Rejected]);
            if (status is null && !v.Has("status"))
                v.Required("status", null);
            if (v.Failed)
                return (v.Result(), id);
            await sales.SetEstimateStatusAsync(Company, id, status!);
            return (Ok(await ReadBackDocument(DocumentData.Estimate, id)), id);
        }, exists: owner is not null, transaction: false);
    }

    // New documents out of existing ones: the source changes too (accepted, balance), so
    // both abilities are needed.

    [HttpPost("estimates/{id:int}/convert")]
    public async Task<IActionResult> ConvertEstimate(int id, [FromServices] Sales sales)
    {
        Owner? owner = await EstimateOwner(id);
        return await Write("edit-estimate", new BouncerModel("estimate", id, owner?.CreatorId), creating: true, async _ =>
        {
            int invoice = await sales.ConvertEstimateAsync(Company, context.User.Id, id);
            return (Created(await ReadBackDocument(DocumentData.Invoice, invoice)), invoice);
        }, exists: owner is not null, body: false, transaction: false, also: ("create-invoice", new BouncerModel("invoice")));
    }

    /// `items`: [{invoice_item_id, quantity}]; absent = everything left to credit.
    [HttpPost("invoices/{id:int}/credit-notes")]
    public async Task<IActionResult> CreateCreditNote(int id, [FromServices] CreditNotes notes)
    {
        Owner? owner = await InvoiceOwner(id);
        return await Write("edit-invoice", new BouncerModel("invoice", id, owner?.CreatorId), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["reason", "items"], "");
            string? reason = Str(v, body, "reason", 255);
            Dictionary<int, decimal>? lines = null;
            if (Has(body, "items"))
            {
                List<int> own = await db.InvoiceItems.Where(i => i.InvoiceId == id).Select(i => i.Id).ToListAsync();
                lines = [];
                foreach ((JsonElement entry, string prefix) in Entries(v, body, "items"))
                {
                    Allowed(v, entry, ["invoice_item_id", "quantity"], prefix);
                    long? item = Int(v, entry, "invoice_item_id", prefix);
                    decimal? quantity = Num(v, entry, "quantity", 0.01m, 1_000_000_000m, prefix);
                    if (quantity is null && !v.Has(prefix + "quantity"))
                        v.Required(prefix + "quantity", null);
                    if (item is null || !own.Any(o => o == item) || !lines.TryAdd((int)item, quantity ?? 0))
                        v.Add(prefix + "invoice_item_id", $"The selected {prefix}invoice_item_id is invalid.");
                }
            }
            if (v.Failed)
                return (v.Result(), id);
            int note = await notes.CreateAsync(Company, context.User.Id, id, lines, reason);
            return (Created(await ReadBackDocument(DocumentData.Invoice, note)), note);
        }, exists: owner is not null, transaction: false, also: ("create-invoice", new BouncerModel("invoice")));
    }

    /// Puts unallocated money of a payment (a customer credit) on an invoice, on top of its
    /// other allocations; PATCH payments/{id} replaces them all.
    [HttpPost("payments/{id:long}/apply")]
    public async Task<IActionResult> ApplyPayment(long id, [FromServices] Sales sales)
    {
        Owner? owner = await PaymentOwner(id);
        return await Write("edit-payment", new BouncerModel("customer_payment", id, owner?.CreatorId), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["invoice_id", "amount"], "");
            long? invoice = Int(v, body, "invoice_id");
            long? amount = Int(v, body, "amount");
            if (invoice is null && !v.Has("invoice_id")) v.Required("invoice_id", null);
            if (amount is null && !v.Has("amount")) v.Required("amount", null);
            if (invoice is { } i && !await db.Invoices.AnyAsync(x => x.Id == i && x.CompanyId == Company))
                v.Add("invoice_id", "The selected invoice_id is invalid.");
            if (amount is <= 0 or > MaxPrice)
                v.Add("amount", $"The amount field must be between 1 and {MaxPrice}.");
            if (v.Failed)
                return (v.Result(), id);
            await sales.ApplyCreditAsync(Company, id, (int)invoice!.Value, amount!.Value);
            return (Ok(await ReadBackPayment(id)), id);
        }, exists: owner is not null, transaction: false);
    }

    /// The objects of a list of 1 to 200 entries, with their error prefix ("items.0.").
    private static List<(JsonElement Entry, string Prefix)> Entries(LaravelValidator v, JsonElement body, string key)
    {
        List<(JsonElement, string)> entries = [];
        if (!body.TryGetProperty(key, out JsonElement list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > 200)
        {
            v.Add(key, $"The {key} field must be an array of 1 to 200 lines.");
            return entries;
        }
        int index = 0;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            string at = $"{key}.{index++}";
            if (entry.ValueKind == JsonValueKind.Object)
                entries.Add((entry, at + "."));
            else
                v.Add(at, $"The {at} field must be an object.");
        }
        return entries;
    }
}
