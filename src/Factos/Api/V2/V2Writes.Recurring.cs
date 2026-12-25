using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.V2;

/// Recurring invoice templates: the amounts are read and computed like an invoice's.
public partial class V2WriteController
{
    private static readonly string[] RecurringFields =
    [
        "customer_id", "starts_at", "frequency", "limit_by", "limit_count", "limit_date", "send_automatically", "status", "notes", "exchange_rate",
        .. DraftFields,
    ];

    private Task<Owner?> RecurringOwner(long id)
        => db.RecurringInvoices.Where(r => r.Id == id && r.CompanyId == Company).Select(r => new Owner(r.CreatorId)).SingleOrDefaultAsync();

    [HttpPost("recurring-invoices")]
    public Task<IActionResult> CreateRecurring([FromServices] Recurring recurring)
        => Write("create-recurring-invoice", new BouncerModel("recurring_invoice"), creating: true,
            body => SaveRecurringAsync(recurring, new RecurringForm { ExchangeRate = 0 }, body, creating: true), transaction: false);

    [HttpPatch("recurring-invoices/{id:long}")]
    public async Task<IActionResult> UpdateRecurring(long id, [FromServices] Recurring recurring)
    {
        Owner? owner = await RecurringOwner(id);
        return await Write("edit-recurring-invoice", new BouncerModel("recurring_invoice", id, owner?.CreatorId), creating: false,
            async body => await SaveRecurringAsync(recurring, await recurring.LoadAsync(Company, id), body, creating: false),
            exists: owner is not null, transaction: false);
    }

    /// The invoices it generated stay.
    [HttpDelete("recurring-invoices/{id:long}")]
    public async Task<IActionResult> DeleteRecurring(long id, [FromServices] Recurring recurring)
    {
        Owner? owner = await RecurringOwner(id);
        return await Write("delete-recurring-invoice", new BouncerModel("recurring_invoice", id, owner?.CreatorId), creating: false, async _ =>
        {
            await recurring.DeleteAsync(Company, id);
            return (Success(), id);
        }, exists: owner is not null, body: false, transaction: false);
    }

    private async Task<(IActionResult, long?)> SaveRecurringAsync(Recurring recurring, RecurringForm form, JsonElement body, bool creating)
    {
        LaravelValidator v = new();
        Allowed(v, body, RecurringFields, "");
        long? customer = Int(v, body, "customer_id");
        DateOnly? startsAt = Date(v, body, "starts_at");
        string? frequency = Str(v, body, "frequency", 255);
        // Required on creation, and never emptied afterwards.
        foreach ((string key, bool missing) in new[] { ("customer_id", customer is null), ("starts_at", startsAt is null), ("frequency", frequency is null) })
            if (missing && (creating || Has(body, key)) && !v.Has(key))
                v.Required(key, null);
        if (creating && !Has(body, "items"))
            v.Required("items", null);
        if (customer is { } c && !await db.Customers.AnyAsync(x => x.Id == c && x.CompanyId == Company))
            v.Add("customer_id", "The selected customer_id is invalid.");
        if (frequency is not null && !Cadence.IsValid(frequency))
            v.Add("frequency", "The frequency field must be a cron expression that runs again.");
        string? limitBy = Choice(v, body, "limit_by", ["NONE", "COUNT", "DATE"]);
        long? limitCount = Int(v, body, "limit_count");
        if (limitCount is < 1 or > 1_000_000)
            v.Add("limit_count", "The limit_count field must be between 1 and 1000000.");
        DateOnly? limitDate = Date(v, body, "limit_date");
        bool? send = Bool(v, body, "send_automatically");
        string? status = Choice(v, body, "status", [Recurring.Active, Recurring.OnHold]);
        string? notes = Str(v, body, "notes", 65535);
        decimal? rate = Num(v, body, "exchange_rate", 0.000001m, 1_000_000m);
        Action<DocumentDraft> applyDraft = await ReadDraftAsync(v, body);
        if (v.Failed)
            return (v.Result(), form.Id);
        // It will mail customers on its own: that takes the right to send invoices.
        if (send == true && !form.SendAutomatically && !await bouncer.CanAsync("send-invoice", new BouncerModel("invoice")))
            return (LaravelResponse.Forbidden(), form.Id);

        form.CustomerId = customer ?? form.CustomerId;
        form.StartsAt = startsAt ?? form.StartsAt;
        form.Frequency = frequency ?? form.Frequency;
        form.LimitBy = limitBy ?? form.LimitBy;
        if (Has(body, "limit_count")) form.LimitCount = (int?)limitCount;
        if (Has(body, "limit_date")) form.LimitDate = limitDate;
        form.SendAutomatically = send ?? form.SendAutomatically;
        form.Status = status ?? form.Status;
        if (Has(body, "notes")) form.Notes = notes;
        form.ExchangeRate = rate ?? form.ExchangeRate;
        applyDraft(form.Draft);

        long id = await recurring.SaveAsync(Company, context.User.Id, form);
        Dictionary<string, object?> row = V2Controller.Row(await db.RecurringInvoices.AsNoTracking().SingleAsync(r => r.Id == id));
        row["items"] = V2Controller.Rows(await db.InvoiceItems.AsNoTracking().Where(x => x.RecurringInvoiceId == id && x.InvoiceId == null).OrderBy(x => x.Id).ToListAsync());
        row["taxes"] = V2Controller.Rows(await db.Taxes.AsNoTracking().Where(x => x.RecurringInvoiceId == id && x.InvoiceId == null).OrderBy(x => x.Id).ToListAsync());
        Dictionary<string, object?> data = new() { ["data"] = row };
        return (creating ? Created(data) : Ok(data), id);
    }
}
