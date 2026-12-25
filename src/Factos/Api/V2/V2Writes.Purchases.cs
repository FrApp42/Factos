using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.V2;

/// Purchases: suppliers, bills, supplier payments, credits and refunds, through
/// Domain/Purchases. Nothing but a supplier is ever deleted: documents are voided, with a
/// reason, under the `delete-*` ability.
public partial class V2WriteController
{
    // Suppliers

    private static readonly string[] SupplierFields =
        ["name", "contact_name", "email", "phone", "website", "tax_id", "currency_id", "expense_category_id", "payment_terms", "notes", "enabled"];

    [HttpPost("suppliers")]
    public Task<IActionResult> CreateSupplier([FromServices] Purchases purchases) => Write("create-supplier", new BouncerModel("supplier"), creating: true,
        body => SaveSupplierAsync(purchases, new Supplier(), body, creating: true), transaction: false);

    [HttpPatch("suppliers/{id:long}")]
    public async Task<IActionResult> UpdateSupplier(long id, [FromServices] Purchases purchases)
    {
        Supplier? supplier = await db.Suppliers.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.CompanyId == Company);
        return await Write("edit-supplier", new BouncerModel("supplier", id, supplier?.CreatorId), creating: false,
            body => SaveSupplierAsync(purchases, supplier!, body, creating: false), exists: supplier is not null, transaction: false);
    }

    [HttpDelete("suppliers/{id:long}")]
    public async Task<IActionResult> DeleteSupplier(long id)
    {
        Supplier? supplier = await db.Suppliers.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.CompanyId == Company);
        return await Write("delete-supplier", new BouncerModel("supplier", id, supplier?.CreatorId), creating: false, async _ =>
            await Deletions.DeleteSupplierAsync(db, Company, id)
                ? (Success(), id)
                : (LaravelResponse.Message(StatusCodes.Status409Conflict, "The supplier has purchases or expenses: disable it instead."), id),
            exists: supplier is not null, body: false);
    }

    private async Task<(IActionResult, long?)> SaveSupplierAsync(Purchases purchases, Supplier form, JsonElement body, bool creating)
    {
        long? existing = creating ? null : form.Id;
        LaravelValidator v = new();
        Allowed(v, body, SupplierFields, "");
        string? name = Str(v, body, "name", 255);
        if (creating || Has(body, "name"))
            v.Required("name", string.IsNullOrWhiteSpace(name) ? null : name);
        string? contact = Str(v, body, "contact_name", 255), email = Str(v, body, "email", 255), phone = Str(v, body, "phone", 255),
            website = Str(v, body, "website", 255), taxId = Str(v, body, "tax_id", 255), notes = Str(v, body, "notes", 65535);
        if (email is not null)
            v.IdnEmail("email", email);
        if (website is not null && !(Uri.TryCreate(website, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https"))
            v.Add("website", "The website field must be a valid URL.");
        long? currency = Int(v, body, "currency_id");
        if (currency is null && (creating || Has(body, "currency_id")) && !v.Has("currency_id"))
            v.Required("currency_id", null);
        if (currency is { } cu && !await db.Currencies.AnyAsync(x => x.Id == cu))
            v.Add("currency_id", "The selected currency_id is invalid.");
        long? category = await CategoryAsync(v, body, "");
        long? terms = Int(v, body, "payment_terms");
        if (terms is < 0 or > 3650)
            v.Add("payment_terms", "The payment_terms field must be between 0 and 3650.");
        bool? enabled = Bool(v, body, "enabled");
        if (v.Failed)
            return (v.Result(), existing);

        form.Name = name ?? form.Name;
        if (Has(body, "contact_name")) form.ContactName = contact;
        if (Has(body, "email")) form.Email = email;
        if (Has(body, "phone")) form.Phone = phone;
        if (Has(body, "website")) form.Website = website;
        if (Has(body, "tax_id")) form.TaxId = taxId;
        if (Has(body, "notes")) form.Notes = notes;
        if (Has(body, "expense_category_id")) form.ExpenseCategoryId = (int?)category;
        form.CurrencyId = (int?)currency ?? form.CurrencyId;
        form.PaymentTerms = (int?)terms ?? form.PaymentTerms;
        form.Enabled = enabled ?? form.Enabled;
        long id = await purchases.SaveSupplierAsync(Company, context.User.Id, form);
        Dictionary<string, object?> data = new() { ["data"] = V2Controller.Row(await db.Suppliers.AsNoTracking().SingleAsync(s => s.Id == id)) };
        return (creating ? Created(data) : Ok(data), id);
    }

    // Bills

    private static readonly string[] BillFields =
        ["supplier_id", "document_date", "due_date", "reference", "notes", "currency_id", "exchange_rate", "tax_included", "items"];

    /// Born DRAFT; POST bills/{id}/open issues it.
    [HttpPost("bills")]
    public Task<IActionResult> CreateBill([FromServices] Purchases purchases) => Write("create-bill", new BouncerModel("bill"), creating: true,
        body => SaveBillAsync(purchases, null, body), transaction: false);

    [HttpPatch("bills/{id:long}")]
    public async Task<IActionResult> UpdateBill(long id, [FromServices] Purchases purchases)
    {
        Owner? owner = await OwnerOf(db.Bills, id);
        return await Write("edit-bill", new BouncerModel("bill", id, owner?.CreatorId), creating: false,
            body => SaveBillAsync(purchases, id, body), exists: owner is not null, transaction: false);
    }

    [HttpPost("bills/{id:long}/open")]
    public async Task<IActionResult> OpenBill(long id, [FromServices] Purchases purchases)
    {
        Owner? owner = await OwnerOf(db.Bills, id);
        return await Write("edit-bill", new BouncerModel("bill", id, owner?.CreatorId), creating: true, async _ =>
        {
            await purchases.OpenBillAsync(Company, id);
            return (Ok(await ReadBackBill(id)), id);
        }, exists: owner is not null, body: false, transaction: false);
    }

    [HttpPost("bills/{id:long}/void")]
    public Task<IActionResult> VoidBill(long id, [FromServices] Purchases purchases)
        => VoidAsync("bill", db.Bills, id, reason => purchases.VoidBillAsync(Company, id, reason), () => ReadBackBill(id));

    private async Task<(IActionResult, long?)> SaveBillAsync(Purchases purchases, long? id, JsonElement body)
    {
        PurchaseForm form = new() { ExchangeRate = 0 };
        if (id is { } existing)
        {
            Bill bill = await db.Bills.AsNoTracking().SingleAsync(b => b.Id == existing);
            form = new PurchaseForm
            {
                SupplierId = bill.SupplierId, CurrencyId = bill.CurrencyId, ExchangeRate = bill.ExchangeRate, Reference = bill.Reference,
                DocumentDate = bill.DocumentDate, DueDate = bill.DueDate, Notes = bill.Notes, TaxIncluded = bill.TaxIncluded,
                Items = (await db.BillItems.AsNoTracking().Where(i => i.BillId == existing).OrderBy(i => i.Id).ToListAsync()).Select(i => new PurchaseLine
                {
                    Description = i.Description, ExpenseCategoryId = i.ExpenseCategoryId, Quantity = i.Quantity, Price = i.Price,
                    Discount = i.Discount, TaxTypeIds = Purchases.TaxIds(i),
                }).ToList(),
            };
        }
        LaravelValidator v = new();
        Allowed(v, body, BillFields, "");
        DateOnly? due = Date(v, body, "due_date");
        Supplier? supplier = await ReadPurchaseAsync(v, body, form, creating: id is null);
        if (v.Failed)
            return (v.Result(), id);
        if (Has(body, "due_date"))
            form.DueDate = due;
        // The supplier's terms, as the form proposes them.
        if (id is null)
            form.DueDate ??= form.DocumentDate.AddDays(supplier!.PaymentTerms);

        long saved = await purchases.SaveBillAsync(Company, context.User.Id, id, form);
        Dictionary<string, object?> data = await ReadBackBill(saved);
        return (id is null ? Created(data) : Ok(data), saved);
    }

    /// What a bill and a credit on its own lines share. Returns the supplier that was sent.
    private async Task<Supplier?> ReadPurchaseAsync(LaravelValidator v, JsonElement body, PurchaseForm form, bool creating)
    {
        Supplier? supplier = await SupplierAsync(v, body, creating);
        DateOnly? date = Date(v, body, "document_date");
        if (date is null && (creating || Has(body, "document_date")) && !v.Has("document_date"))
            v.Required("document_date", null);
        string? reference = Str(v, body, "reference", 255), notes = Str(v, body, "notes", 65535);
        long? currency = await PurchaseCurrencyAsync(v, body);
        decimal? rate = Num(v, body, "exchange_rate", 0.000001m, 1_000_000m);
        bool? taxIncluded = Bool(v, body, "tax_included");
        List<PurchaseLine>? items = null;
        if (creating || Has(body, "items"))
            items = await PurchaseLinesAsync(v, body);
        if (v.Failed)
            return supplier;

        form.SupplierId = supplier?.Id ?? form.SupplierId;
        form.DocumentDate = date ?? form.DocumentDate;
        if (Has(body, "reference")) form.Reference = reference;
        if (Has(body, "notes")) form.Notes = notes;
        form.CurrencyId = (int?)currency ?? (creating ? supplier!.CurrencyId : form.CurrencyId);
        form.ExchangeRate = rate ?? form.ExchangeRate;
        form.TaxIncluded = taxIncluded ?? form.TaxIncluded;
        form.Items = items ?? form.Items;
        return supplier;
    }

    /// `items`: unit prices in cents, percentage discounts, `taxes` = [{tax_type_id}] of the
    /// company's purchase tax types.
    private async Task<List<PurchaseLine>> PurchaseLinesAsync(LaravelValidator v, JsonElement body)
    {
        Dictionary<int, TaxType> types = await db.TaxTypes.AsNoTracking()
            .Where(t => t.CompanyId == Company && t.Type == "GENERAL" && t.TransactionType == "purchases").ToDictionaryAsync(t => t.Id);
        List<PurchaseLine> lines = [];
        foreach ((JsonElement entry, string prefix) in Entries(v, body, "items"))
        {
            Allowed(v, entry, ["description", "expense_category_id", "quantity", "price", "discount", "taxes"], prefix);
            string? description = Str(v, entry, "description", 1000, prefix);
            v.Required(prefix + "description", string.IsNullOrWhiteSpace(description) ? null : description);
            long? price = Int(v, entry, "price", prefix);
            if (price is null && !v.Has(prefix + "price")) v.Required(prefix + "price", null);
            if (price is < 0 or > MaxPrice)
                v.Add(prefix + "price", $"The {prefix}price field must be between 0 and {MaxPrice}.");
            long? category = await CategoryAsync(v, entry, prefix);
            if (category is null && !v.Has(prefix + "expense_category_id")) v.Required(prefix + "expense_category_id", null);
            lines.Add(new PurchaseLine
            {
                Description = description ?? "", ExpenseCategoryId = (int)(category ?? 0), Price = price ?? 0,
                Quantity = Num(v, entry, "quantity", 0.01m, 1_000_000m, prefix) ?? 1,
                Discount = Num(v, entry, "discount", 0, 100, prefix) ?? 0,
                TaxTypeIds = (Taxes(v, entry, "taxes", types, prefix) ?? []).Select(t => t.TaxTypeId).ToList(),
            });
        }
        return lines;
    }

    // Supplier credits

    /// Either on its own lines (like a bill), or against a bill: `source_bill_id` and `items` =
    /// [{bill_item_id, quantity}], at the bill's supplier, currency, prices and taxes.
    [HttpPost("supplier-credits")]
    public Task<IActionResult> CreateSupplierCredit([FromServices] Purchases purchases)
        => Write("create-supplier-credit", new BouncerModel("supplier_credit"), creating: true, async body =>
        {
            LaravelValidator v = new();
            PurchaseForm form = new() { ExchangeRate = 0 };
            if (Has(body, "source_bill_id"))
            {
                Allowed(v, body, ["source_bill_id", "document_date", "reference", "notes", "items"], "");
                long? source = Int(v, body, "source_bill_id");
                Bill? bill = await db.Bills.AsNoTracking().SingleOrDefaultAsync(b => b.Id == source && b.CompanyId == Company);
                if (bill is null && !v.Has("source_bill_id"))
                    v.Add("source_bill_id", "The selected source_bill_id is invalid.");
                DateOnly? date = Date(v, body, "document_date");
                if (date is null && !v.Has("document_date")) v.Required("document_date", null);
                (form.Reference, form.Notes) = (Str(v, body, "reference", 255), Str(v, body, "notes", 65535));
                foreach ((JsonElement entry, string prefix) in Entries(v, body, "items"))
                {
                    Allowed(v, entry, ["bill_item_id", "quantity"], prefix);
                    long? item = Int(v, entry, "bill_item_id", prefix);
                    if (item is null || !await db.BillItems.AnyAsync(i => i.Id == item && i.BillId == source && i.CompanyId == Company))
                        v.Add(prefix + "bill_item_id", $"The selected {prefix}bill_item_id is invalid.");
                    decimal? quantity = Num(v, entry, "quantity", 0.01m, 1_000_000m, prefix);
                    if (quantity is null && !v.Has(prefix + "quantity")) v.Required(prefix + "quantity", null);
                    form.Items.Add(new PurchaseLine { SourceBillItemId = item, Quantity = quantity ?? 0 });
                }
                if (v.Failed)
                    return (v.Result(), null);
                (form.SourceBillId, form.SupplierId, form.CurrencyId, form.DocumentDate) = (bill!.Id, bill.SupplierId, bill.CurrencyId, date!.Value);
            }
            else
            {
                Allowed(v, body, ["supplier_id", "document_date", "reference", "notes", "currency_id", "exchange_rate", "tax_included", "items"], "");
                await ReadPurchaseAsync(v, body, form, creating: true);
                if (v.Failed)
                    return (v.Result(), null);
            }
            long id = await purchases.CreateCreditAsync(Company, context.User.Id, form);
            return (Created(await ReadBackCredit(id)), id);
        }, transaction: false);

    [HttpPatch("supplier-credits/{id:long}")]
    public Task<IActionResult> AllocateSupplierCredit(long id, [FromServices] Purchases purchases)
        => AllocateAsync("supplier_credit", db.SupplierCredits, id, shares => purchases.ReplaceAllocationsAsync(Company, "credit", id, shares), () => ReadBackCredit(id));

    [HttpPost("supplier-credits/{id:long}/void")]
    public Task<IActionResult> VoidSupplierCredit(long id, [FromServices] Purchases purchases)
        => VoidAsync("supplier_credit", db.SupplierCredits, id, reason => purchases.VoidCreditAsync(Company, id, reason), () => ReadBackCredit(id));

    // Supplier payments and refunds

    [HttpPost("supplier-payments")]
    public Task<IActionResult> CreateSupplierPayment([FromServices] Purchases purchases)
        => Write("create-supplier-payment", new BouncerModel("supplier_payment"), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["supplier_id", "payment_date", "amount", "payment_method_id", "reference", "notes", "currency_id", "exchange_rate", "allocations"], "");
            Supplier? supplier = await SupplierAsync(v, body, required: true);
            long? currency = await PurchaseCurrencyAsync(v, body);
            SupplierMoneyForm form = await ReadMoneyAsync(v, body);
            List<BillShare>? shares = await BillSharesAsync(v, body);
            if (v.Failed)
                return (v.Result(), null);
            (form.SupplierId, form.CurrencyId, form.Allocations) = (supplier!.Id, (int?)currency ?? supplier.CurrencyId, shares ?? []);
            long id = await purchases.RecordPaymentAsync(Company, context.User.Id, form);
            return (Created(await ReadBackSupplierPayment(id)), id);
        }, transaction: false);

    [HttpPatch("supplier-payments/{id:long}")]
    public Task<IActionResult> AllocateSupplierPayment(long id, [FromServices] Purchases purchases)
        => AllocateAsync("supplier_payment", db.SupplierPayments, id, shares => purchases.ReplaceAllocationsAsync(Company, "payment", id, shares), () => ReadBackSupplierPayment(id));

    [HttpPost("supplier-payments/{id:long}/void")]
    public Task<IActionResult> VoidSupplierPayment(long id, [FromServices] Purchases purchases)
        => VoidAsync("supplier_payment", db.SupplierPayments, id, reason => purchases.VoidPaymentAsync(Company, id, reason), () => ReadBackSupplierPayment(id));

    /// Out of what `supplier_payment_id` or `supplier_credit_id` (one of them) has left.
    [HttpPost("supplier-refunds")]
    public Task<IActionResult> CreateSupplierRefund([FromServices] Purchases purchases)
        => Write("create-supplier-refund", new BouncerModel("supplier_refund"), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["supplier_payment_id", "supplier_credit_id", "payment_date", "amount", "payment_method_id", "reference", "notes", "exchange_rate"], "");
            long? payment = Int(v, body, "supplier_payment_id"), credit = Int(v, body, "supplier_credit_id");
            if (payment is not null && !await db.SupplierPayments.AnyAsync(p => p.Id == payment && p.CompanyId == Company))
                v.Add("supplier_payment_id", "The selected supplier_payment_id is invalid.");
            if (credit is not null && !await db.SupplierCredits.AnyAsync(c => c.Id == credit && c.CompanyId == Company))
                v.Add("supplier_credit_id", "The selected supplier_credit_id is invalid.");
            SupplierMoneyForm form = await ReadMoneyAsync(v, body);
            if (v.Failed)
                return (v.Result(), null);
            (form.SupplierPaymentId, form.SupplierCreditId) = (payment, credit);
            long id = await purchases.RecordRefundAsync(Company, context.User.Id, form);
            return (Created(await ReadBackRefund(id)), id);
        }, transaction: false);

    [HttpPost("supplier-refunds/{id:long}/void")]
    public Task<IActionResult> VoidSupplierRefund(long id, [FromServices] Purchases purchases)
        => VoidAsync("supplier_refund", db.SupplierRefunds, id, reason => purchases.VoidRefundAsync(Company, id, reason), () => ReadBackRefund(id));

    // Shared

    private Task<Owner?> OwnerOf<T>(IQueryable<T> set, long id) where T : PurchaseRecord
        => set.Where(r => r.Id == id && r.CompanyId == Company).Select(r => new Owner(r.CreatorId)).SingleOrDefaultAsync();

    private async Task<IActionResult> VoidAsync<T>(string type, IQueryable<T> set, long id, Func<string, Task> act,
        Func<Task<Dictionary<string, object?>>> readBack) where T : PurchaseRecord
    {
        Owner? owner = await OwnerOf(set, id);
        return await Write("delete-" + type.Replace('_', '-'), new BouncerModel(type, id, owner?.CreatorId), creating: true, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["reason"], "");
            string? reason = Str(v, body, "reason", 255);
            if (!v.Has("reason"))
                v.Required("reason", string.IsNullOrWhiteSpace(reason) ? null : reason);
            if (v.Failed)
                return (v.Result(), id);
            await act(reason!);
            return (Ok(await readBack()), id);
        }, exists: owner is not null, transaction: false);
    }

    /// PATCH {allocations}: the whole new split; an empty list releases every bill.
    private async Task<IActionResult> AllocateAsync<T>(string type, IQueryable<T> set, long id, Func<List<BillShare>, Task> act,
        Func<Task<Dictionary<string, object?>>> readBack) where T : PurchaseRecord
    {
        Owner? owner = await OwnerOf(set, id);
        return await Write("edit-" + type.Replace('_', '-'), new BouncerModel(type, id, owner?.CreatorId), creating: false, async body =>
        {
            LaravelValidator v = new();
            Allowed(v, body, ["allocations"], "");
            List<BillShare>? shares = await BillSharesAsync(v, body);
            if (shares is null && !v.Has("allocations"))
                v.Required("allocations", null);
            if (v.Failed)
                return (v.Result(), id);
            await act(shares!);
            return (Ok(await readBack()), id);
        }, exists: owner is not null, transaction: false);
    }

    private async Task<List<BillShare>?> BillSharesAsync(LaravelValidator v, JsonElement body)
        => (await ReadSharesAsync(v, body, "bill_id", id => db.Bills.AnyAsync(b => b.Id == id && b.CompanyId == Company)))
            ?.Select(s => new BillShare(s.Id, s.Amount)).ToList();

    private async Task<SupplierMoneyForm> ReadMoneyAsync(LaravelValidator v, JsonElement body)
    {
        DateOnly? date = Date(v, body, "payment_date");
        if (date is null && !v.Has("payment_date")) v.Required("payment_date", null);
        long? amount = Int(v, body, "amount");
        if (amount is null && !v.Has("amount")) v.Required("amount", null);
        if (amount is <= 0 or > MaxPrice)
            v.Add("amount", $"The amount field must be between 1 and {MaxPrice}.");
        long? method = Int(v, body, "payment_method_id");
        if (method is { } m && !await db.PaymentMethods.AnyAsync(x => x.Id == m && x.CompanyId == Company))
            v.Add("payment_method_id", "The selected payment_method_id is invalid.");
        return new SupplierMoneyForm
        {
            PaymentDate = date ?? default, Amount = amount ?? 0, PaymentMethodId = (int?)method,
            Reference = Str(v, body, "reference", 255), Notes = Str(v, body, "notes", 65535),
            // 0 when absent: the domain asks for one unless the currency is the company's.
            ExchangeRate = Num(v, body, "exchange_rate", 0.000001m, 1_000_000m) ?? 0,
        };
    }

    private async Task<Supplier?> SupplierAsync(LaravelValidator v, JsonElement body, bool required)
    {
        long? id = Int(v, body, "supplier_id");
        if (id is null)
        {
            if ((required || Has(body, "supplier_id")) && !v.Has("supplier_id")) v.Required("supplier_id", null);
            return null;
        }
        Supplier? supplier = await db.Suppliers.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.CompanyId == Company);
        if (supplier is null)
            v.Add("supplier_id", "The selected supplier_id is invalid.");
        return supplier;
    }

    /// Absent on a creation = the supplier's currency.
    private async Task<long?> PurchaseCurrencyAsync(LaravelValidator v, JsonElement body)
    {
        long? currency = Int(v, body, "currency_id");
        if (currency is { } id && !await db.Currencies.AnyAsync(c => c.Id == id))
            v.Add("currency_id", "The selected currency_id is invalid.");
        return currency;
    }

    private async Task<long?> CategoryAsync(LaravelValidator v, JsonElement body, string prefix)
    {
        long? category = Int(v, body, "expense_category_id", prefix);
        if (category is { } id && !await db.ExpenseCategories.AnyAsync(c => c.Id == id && c.CompanyId == Company))
            v.Add(prefix + "expense_category_id", $"The selected {prefix}expense_category_id is invalid.");
        return category;
    }

    private async Task<Dictionary<string, object?>> ReadBackBill(long id)
    {
        Dictionary<string, object?> row = V2Controller.Row(await db.Bills.AsNoTracking().SingleAsync(b => b.Id == id));
        row["items"] = V2Controller.Rows(await db.BillItems.AsNoTracking().Where(i => i.BillId == id).OrderBy(i => i.Id).ToListAsync());
        return new Dictionary<string, object?> { ["data"] = row };
    }

    private async Task<Dictionary<string, object?>> ReadBackCredit(long id)
    {
        Dictionary<string, object?> row = V2Controller.Row(await db.SupplierCredits.AsNoTracking().SingleAsync(c => c.Id == id));
        row["items"] = V2Controller.Rows(await db.SupplierCreditItems.AsNoTracking().Where(i => i.SupplierCreditId == id).OrderBy(i => i.Id).ToListAsync());
        row["allocations"] = V2Controller.Rows(await db.SupplierCreditAllocations.AsNoTracking().Where(a => a.SupplierCreditId == id).OrderBy(a => a.Id).ToListAsync());
        return new Dictionary<string, object?> { ["data"] = row };
    }

    private async Task<Dictionary<string, object?>> ReadBackSupplierPayment(long id)
    {
        Dictionary<string, object?> row = V2Controller.Row(await db.SupplierPayments.AsNoTracking().SingleAsync(p => p.Id == id));
        row["allocations"] = V2Controller.Rows(await db.SupplierPaymentAllocations.AsNoTracking().Where(a => a.SupplierPaymentId == id).OrderBy(a => a.Id).ToListAsync());
        return new Dictionary<string, object?> { ["data"] = row };
    }

    private async Task<Dictionary<string, object?>> ReadBackRefund(long id)
        => new() { ["data"] = V2Controller.Row(await db.SupplierRefunds.AsNoTracking().SingleAsync(r => r.Id == id)) };
}
