using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.V2;

/// /api/v2 writes: customers, items, expenses, payments, invoices, estimates here; document
/// actions, recurring invoices, purchases and expense files in V2Writes.*.cs. On top of the read rules (scope AND Bouncer, the
/// client's company only): fields are allow-listed (anything else is 422), the body is
/// JSON and at most 64 KB, every attempt is audited, and a POST may carry an
/// `Idempotency-Key` so that a retried creation is answered without being run twice.
[ApiController]
[Authorize(AuthenticationSchemes = ApiClients.Scheme)]
[ServiceFilter(typeof(CompanyScopeFilter))]
[EnableRateLimiting(RateLimits.Api)]
[RequestSizeLimit(MaxBody)]
[Route("api/v2")]
public partial class V2WriteController(ApplicationDbContext db, CompanyContext context, Bouncer bouncer) : ControllerBase
{
    private const int MaxBody = 64 * 1024;
    private const long MaxPrice = 1_000_000_000_000;   // cents

    private int Company => context.CompanyId!.Value;
    private int ClientId => int.Parse(User.FindFirstValue(ApiClients.ClientClaim)!);

    private static readonly string[] CustomerFields =
        ["name", "email", "phone", "company_name", "contact_name", "website", "tax_id", "prefix", "currency_id", "billing", "shipping", "custom_fields"];
    private static readonly string[] AddressFields =
        ["name", "address_street_1", "address_street_2", "city", "state", "zip", "phone", "fax", "country_id"];
    private static readonly string[] ItemFields = ["name", "description", "price", "unit_id", "custom_fields"];

    // Customers

    [HttpPost("customers")]
    public Task<IActionResult> CreateCustomer() => Write("create-customer", new BouncerModel("customer"), creating: true, async body =>
    {
        var customer = new Customer { CompanyId = Company, CreatorId = context.User.Id, CreatedAt = Timestamp.Now() };
        if (await ApplyCustomerAsync(customer, body, creating: true) is { } invalid)
            return (invalid, null);
        return (Created(await ReadBackCustomer(customer.Id)), customer.Id);
    });

    [HttpPatch("customers/{id:long}")]
    public async Task<IActionResult> UpdateCustomer(long id)
    {
        var customer = await db.Customers.SingleOrDefaultAsync(c => c.Id == id && c.CompanyId == Company);
        return await Write("edit-customer", new BouncerModel("customer", id, customer?.CreatorId), creating: false, async body =>
        {
            if (await ApplyCustomerAsync(customer!, body, creating: false) is { } invalid)
                return (invalid, id);
            return (Ok(await ReadBackCustomer(id)), id);
        }, exists: customer is not null);
    }

    [HttpDelete("customers/{id:long}")]
    public async Task<IActionResult> DeleteCustomer(long id)
    {
        var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id && c.CompanyId == Company);
        return await Write("delete-customer", new BouncerModel("customer", id, customer?.CreatorId), creating: false, async _ =>
            await Deletions.DeleteCustomerAsync(db, Company, id)
                ? (Success(), id)
                : (LaravelResponse.Message(StatusCodes.Status409Conflict, "The customer has invoices, estimates or payments."), id),
            exists: customer is not null, body: false);
    }

    private async Task<IActionResult?> ApplyCustomerAsync(Customer customer, JsonElement body, bool creating)
    {
        var v = new LaravelValidator();
        Allowed(v, body, CustomerFields, "");
        var name = Str(v, body, "name", 255);
        if (creating || Has(body, "name"))
            v.Required("name", string.IsNullOrWhiteSpace(name) ? null : name);
        var email = Str(v, body, "email", 255);
        if (email is not null)
        {
            v.IdnEmail("email", email);
            v.Unique("email", await db.Customers.AnyAsync(c => c.CompanyId == Company && c.Email == email && c.Id != customer.Id));
        }
        string? phone = Str(v, body, "phone", 255), companyName = Str(v, body, "company_name", 255),
            contactName = Str(v, body, "contact_name", 255), website = Str(v, body, "website", 255),
            taxId = Str(v, body, "tax_id", 255), prefix = Str(v, body, "prefix", 255);

        var currency = Int(v, body, "currency_id");
        if (creating && currency is null && !v.Has("currency_id"))
            v.Required("currency_id", null);
        if (currency is { } cid && !await db.Currencies.AnyAsync(c => c.Id == cid))
            v.Add("currency_id", "The selected currency_id is invalid.");
        // The currency of a customer with documents is fixed, as in the UI and /api/v1.
        if (!creating && currency is not null && currency != customer.CurrencyId
            && (await db.Invoices.AnyAsync(i => i.CustomerId == customer.Id) || await db.Estimates.AnyAsync(e => e.CustomerId == customer.Id)
                || await db.Payments.AnyAsync(p => p.CustomerId == customer.Id)))
            v.Add("currency_id", "The currency cannot be changed once the customer has documents.");

        var addresses = new Dictionary<string, Address?>();
        foreach (var type in (string[])["billing", "shipping"])
            if (Has(body, type))
                addresses[type] = await ReadAddressAsync(v, body.GetProperty(type), type);

        var answers = await ReadCustomFieldsAsync(v, body, "Customer", creating ? null : customer.Id);
        if (v.Failed)
            return v.Result();

        if (Has(body, "name")) customer.Name = name!.Trim();
        if (Has(body, "email")) customer.Email = email;
        if (Has(body, "phone")) customer.Phone = phone;
        if (Has(body, "company_name")) customer.CompanyName = companyName;
        if (Has(body, "contact_name")) customer.ContactName = contactName;
        if (Has(body, "website")) customer.Website = website;
        if (Has(body, "tax_id")) customer.TaxId = taxId;
        if (Has(body, "prefix")) customer.Prefix = prefix;
        if (Has(body, "currency_id")) customer.CurrencyId = (int?)currency;
        customer.UpdatedAt = Timestamp.Now();
        if (creating)
            db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var now = Timestamp.Now();
        foreach (var (type, address) in addresses)
        {
            await db.Addresses.Where(a => a.CustomerId == customer.Id && a.Type == type).ExecuteDeleteAsync();
            if (address is null)
                continue;
            address.CustomerId = customer.Id;
            address.CompanyId = Company;
            address.CreatedAt = address.UpdatedAt = now;
            db.Addresses.Add(address);
        }
        await db.SaveChangesAsync();
        await CustomFields.SaveAsync(db, Company, "Customer", customer.Id, answers);
        return null;
    }

    private async Task<Address?> ReadAddressAsync(LaravelValidator v, JsonElement block, string type)
    {
        if (block.ValueKind == JsonValueKind.Null)
            return null;
        if (block.ValueKind != JsonValueKind.Object)
        {
            v.Add(type, $"The {type} field must be an object.");
            return null;
        }
        Allowed(v, block, AddressFields, type + ".");
        string? S(string f) => Str(v, block, f, 255, type + ".");
        var address = new Address
        {
            Type = type, Name = S("name"), AddressStreet1 = S("address_street_1"), AddressStreet2 = S("address_street_2"),
            City = S("city"), State = S("state"), Zip = S("zip"), Phone = S("phone"), Fax = S("fax"),
            CountryId = (int?)Int(v, block, "country_id", type + "."),
        };
        if (address.CountryId is { } country && !await db.Countries.AnyAsync(c => c.Id == country))
            v.Add($"{type}.country_id", $"The selected {type}.country_id is invalid.");
        return address;
    }

    private async Task<Dictionary<string, object?>> ReadBackCustomer(long id)
    {
        var customer = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == id);
        var row = V2Controller.Row(customer);
        row["addresses"] = V2Controller.Rows(await db.Addresses.AsNoTracking().Where(a => a.CustomerId == id).OrderBy(a => a.Id).ToListAsync());
        row["custom_fields"] = await V2Controller.CustomFieldValuesAsync(db, Company, "Customer", id);
        return new Dictionary<string, object?> { ["data"] = row };
    }

    // Items

    [HttpPost("items")]
    public Task<IActionResult> CreateItem() => Write("create-item", new BouncerModel("item"), creating: true, async body =>
    {
        var item = new Item { CompanyId = Company, CreatorId = context.User.Id, CurrencyId = await CompanyCurrencyAsync(), CreatedAt = Timestamp.Now() };
        if (await ApplyItemAsync(item, body, creating: true) is { } invalid)
            return (invalid, null);
        return (Created(await ReadBackItem(item.Id)), item.Id);
    });

    [HttpPatch("items/{id:int}")]
    public async Task<IActionResult> UpdateItem(int id)
    {
        var item = await db.Items.SingleOrDefaultAsync(i => i.Id == id && i.CompanyId == Company);
        return await Write("edit-item", new BouncerModel("item", id, item?.CreatorId), creating: false, async body =>
        {
            if (await ApplyItemAsync(item!, body, creating: false) is { } invalid)
                return (invalid, id);
            return (Ok(await ReadBackItem(id)), id);
        }, exists: item is not null);
    }

    [HttpDelete("items/{id:int}")]
    public async Task<IActionResult> DeleteItem(int id)
    {
        var item = await db.Items.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && i.CompanyId == Company);
        return await Write("delete-item", new BouncerModel("item", id, item?.CreatorId), creating: false, async _ =>
        {
            await Deletions.DeleteItemAsync(db, Company, id);
            return (Success(), id);
        }, exists: item is not null, body: false);
    }

    private async Task<IActionResult?> ApplyItemAsync(Item item, JsonElement body, bool creating)
    {
        var v = new LaravelValidator();
        Allowed(v, body, ItemFields, "");
        var name = Str(v, body, "name", 255);
        if (creating || Has(body, "name"))
            v.Required("name", string.IsNullOrWhiteSpace(name) ? null : name);
        var description = Str(v, body, "description", 65535);
        var price = Int(v, body, "price");
        if (creating && price is null && !v.Has("price"))
            v.Required("price", null);
        if (price is < 0 or > MaxPrice)
            v.Add("price", $"The price field must be between 0 and {MaxPrice}.");
        var unit = Int(v, body, "unit_id");
        if (unit is { } u && !await db.Units.AnyAsync(x => x.Id == u && x.CompanyId == Company))
            v.Add("unit_id", "The selected unit_id is invalid.");
        var answers = await ReadCustomFieldsAsync(v, body, "Item", creating ? null : item.Id);
        if (v.Failed)
            return v.Result();

        if (Has(body, "name")) item.Name = name!.Trim();
        if (Has(body, "description")) item.Description = description;
        if (Has(body, "price")) item.Price = price!.Value;
        if (Has(body, "unit_id")) item.UnitId = (int?)unit;
        item.UpdatedAt = Timestamp.Now();
        if (creating)
            db.Items.Add(item);
        await db.SaveChangesAsync();
        await CustomFields.SaveAsync(db, Company, "Item", item.Id, answers);
        return null;
    }

    private async Task<Dictionary<string, object?>> ReadBackItem(int id)
    {
        var row = V2Controller.Row(await db.Items.AsNoTracking().SingleAsync(i => i.Id == id));
        row["taxes"] = V2Controller.Rows(await db.Taxes.AsNoTracking().Where(t => t.ItemId == id).OrderBy(t => t.Id).ToListAsync());
        row["custom_fields"] = await V2Controller.CustomFieldValuesAsync(db, Company, "Item", id);
        return new Dictionary<string, object?> { ["data"] = row };
    }

    // Expenses, as the UI records them: in the company currency.

    private static readonly string[] ExpenseFields =
        ["expense_category_id", "expense_date", "amount", "customer_id", "payment_method_id", "notes", "custom_fields"];

    [HttpPost("expenses")]
    public Task<IActionResult> CreateExpense() => Write("create-expense", new BouncerModel("expense"), creating: true, async body =>
    {
        var expense = new Expense { CompanyId = Company, CreatorId = context.User.Id, CreatedAt = Timestamp.Now() };
        if (await ApplyExpenseAsync(expense, body, creating: true) is { } invalid)
            return (invalid, null);
        return (Created(await ReadBackExpense(expense.Id)), expense.Id);
    });

    [HttpPatch("expenses/{id:int}")]
    public async Task<IActionResult> UpdateExpense(int id)
    {
        var expense = await db.Expenses.SingleOrDefaultAsync(e => e.Id == id && e.CompanyId == Company);
        return await Write("edit-expense", new BouncerModel("expense", id, expense?.CreatorId), creating: false, async body =>
        {
            if (await ApplyExpenseAsync(expense!, body, creating: false) is { } invalid)
                return (invalid, id);
            return (Ok(await ReadBackExpense(id)), id);
        }, exists: expense is not null);
    }

    [HttpDelete("expenses/{id:int}")]
    public async Task<IActionResult> DeleteExpense(int id, [FromServices] ExpenseFiles files)
    {
        var expense = await db.Expenses.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id && e.CompanyId == Company);
        return await Write("delete-expense", new BouncerModel("expense", id, expense?.CreatorId), creating: false, async _ =>
        {
            await Deletions.DeleteExpenseAsync(db, files, Company, id);
            return (Success(), id);
        }, exists: expense is not null, body: false);
    }

    private async Task<IActionResult?> ApplyExpenseAsync(Expense expense, JsonElement body, bool creating)
    {
        var v = new LaravelValidator();
        Allowed(v, body, ExpenseFields, "");
        var category = Int(v, body, "expense_category_id");
        var date = Date(v, body, "expense_date");
        var amount = Int(v, body, "amount");
        if (creating)
        {
            if (category is null && !v.Has("expense_category_id")) v.Required("expense_category_id", null);
            if (date is null && !v.Has("expense_date")) v.Required("expense_date", null);
            if (amount is null && !v.Has("amount")) v.Required("amount", null);
        }
        if (category is { } c && !await db.ExpenseCategories.AnyAsync(x => x.Id == c && x.CompanyId == Company))
            v.Add("expense_category_id", "The selected expense_category_id is invalid.");
        if (amount is <= 0 or > MaxPrice)
            v.Add("amount", $"The amount field must be between 1 and {MaxPrice}.");
        var customer = Int(v, body, "customer_id");
        if (customer is { } cu && !await db.Customers.AnyAsync(x => x.Id == cu && x.CompanyId == Company))
            v.Add("customer_id", "The selected customer_id is invalid.");
        var method = Int(v, body, "payment_method_id");
        if (method is { } m && !await db.PaymentMethods.AnyAsync(x => x.Id == m && x.CompanyId == Company))
            v.Add("payment_method_id", "The selected payment_method_id is invalid.");
        var notes = Str(v, body, "notes", 65535);
        var answers = await ReadCustomFieldsAsync(v, body, "Expense", creating ? null : expense.Id);
        if (v.Failed)
            return v.Result();

        if (Has(body, "expense_category_id")) expense.ExpenseCategoryId = (int)category!.Value;
        if (Has(body, "expense_date")) expense.ExpenseDate = date!.Value;
        if (Has(body, "amount")) expense.Amount = amount!.Value;
        if (Has(body, "customer_id")) expense.CustomerId = customer;
        if (Has(body, "payment_method_id")) expense.PaymentMethodId = (int?)method;
        if (Has(body, "notes")) expense.Notes = notes;
        expense.CurrencyId = await CompanyCurrencyAsync();
        expense.ExchangeRate = 1;
        expense.BaseAmount = expense.Amount;
        expense.UpdatedAt = Timestamp.Now();
        if (creating)
            db.Expenses.Add(expense);
        await db.SaveChangesAsync();
        await CustomFields.SaveAsync(db, Company, "Expense", expense.Id, answers);
        return null;
    }

    private async Task<Dictionary<string, object?>> ReadBackExpense(int id)
    {
        var row = V2Controller.Row(await db.Expenses.AsNoTracking().SingleAsync(e => e.Id == id));
        row["taxes"] = V2Controller.Rows(await db.Taxes.AsNoTracking().Where(t => t.ExpenseId == id).OrderBy(t => t.Id).ToListAsync());
        row["custom_fields"] = await V2Controller.CustomFieldValuesAsync(db, Company, "Expense", id);
        return new Dictionary<string, object?> { ["data"] = row };
    }

    // Payments: Sales.SavePaymentAsync decides the rules (allocations, currency, balances);
    // this layer only checks shapes and that every id is the client's company's.

    private static readonly string[] PaymentFields =
        ["customer_id", "payment_date", "amount", "payment_number", "payment_method_id", "notes", "allocations", "custom_fields"];

    [HttpPost("payments")]
    public Task<IActionResult> CreatePayment([FromServices] Sales sales) => Write("create-payment", new BouncerModel("customer_payment"), creating: true,
        body => SavePaymentAsync(sales, new PaymentForm(), body, creating: true), transaction: false);

    [HttpPatch("payments/{id:long}")]
    public async Task<IActionResult> UpdatePayment(long id, [FromServices] Sales sales)
    {
        var creator = await db.Payments.Where(p => p.Id == id && p.CompanyId == Company).Select(p => new { p.CreatorId }).SingleOrDefaultAsync();
        return await Write("edit-payment", new BouncerModel("customer_payment", id, creator?.CreatorId), creating: false,
            async body => await SavePaymentAsync(sales, await sales.LoadPaymentAsync(Company, id), body, creating: false),
            exists: creator is not null, transaction: false);
    }

    [HttpDelete("payments/{id:long}")]
    public async Task<IActionResult> DeletePayment(long id, [FromServices] Sales sales)
    {
        var creator = await db.Payments.Where(p => p.Id == id && p.CompanyId == Company).Select(p => new { p.CreatorId }).SingleOrDefaultAsync();
        return await Write("delete-payment", new BouncerModel("customer_payment", id, creator?.CreatorId), creating: false, async _ =>
        {
            await sales.DeletePaymentAsync(Company, id);
            return (Success(), id);
        }, exists: creator is not null, body: false, transaction: false);
    }

    private async Task<(IActionResult, long?)> SavePaymentAsync(Sales sales, PaymentForm form, JsonElement body, bool creating)
    {
        var v = new LaravelValidator();
        Allowed(v, body, PaymentFields, "");
        var customer = Int(v, body, "customer_id");
        var date = Date(v, body, "payment_date");
        var amount = Int(v, body, "amount");
        if (creating)
        {
            if (customer is null && !v.Has("customer_id")) v.Required("customer_id", null);
            if (date is null && !v.Has("payment_date")) v.Required("payment_date", null);
            if (amount is null && !v.Has("amount")) v.Required("amount", null);
        }
        if (Has(body, "customer_id") && customer is null && !v.Has("customer_id"))
            v.Required("customer_id", null);
        if (customer is { } c && !await db.Customers.AnyAsync(x => x.Id == c && x.CompanyId == Company))
            v.Add("customer_id", "The selected customer_id is invalid.");
        if (amount is <= 0 or > MaxPrice)
            v.Add("amount", $"The amount field must be between 1 and {MaxPrice}.");
        var number = Str(v, body, "payment_number", 255);
        var method = Int(v, body, "payment_method_id");
        if (method is { } m && !await db.PaymentMethods.AnyAsync(x => x.Id == m && x.CompanyId == Company))
            v.Add("payment_method_id", "The selected payment_method_id is invalid.");
        var notes = Str(v, body, "notes", 65535);
        var allocations = await ReadAllocationsAsync(v, body);
        var answers = await ReadCustomFieldsAsync(v, body, "Payment", form.Id);
        if (v.Failed)
            return (v.Result(), form.Id);

        if (customer is not null) form.CustomerId = customer;
        if (date is not null) form.PaymentDate = date.Value;
        if (amount is not null) form.Amount = amount.Value;
        if (Has(body, "payment_method_id")) form.PaymentMethodId = (int?)method;
        if (Has(body, "notes")) form.Notes = notes;
        if (allocations is not null) form.Allocations = allocations;
        form.Number = number ?? (creating ? await sales.NextNumberAsync(Company, "payment", form.CustomerId) : form.Number);
        if (string.IsNullOrWhiteSpace(form.Number))
            return (NoNumber("payment_number"), form.Id);

        var id = await sales.SavePaymentAsync(Company, context.User.Id, form);
        await CustomFields.SaveAsync(db, Company, "Payment", id, answers);
        var data = await ReadBackPayment(id);
        return (creating ? Created(data) : Ok(data), id);
    }

    private async Task<Dictionary<string, object?>> ReadBackPayment(long id)
    {
        var row = V2Controller.Row(await db.Payments.AsNoTracking().SingleAsync(p => p.Id == id));
        row["allocations"] = V2Controller.Rows(await db.PaymentAllocations.AsNoTracking().Where(a => a.PaymentId == id).OrderBy(a => a.Id).ToListAsync());
        row["custom_fields"] = await V2Controller.CustomFieldValuesAsync(db, Company, "Payment", id);
        return new Dictionary<string, object?> { ["data"] = row };
    }

    private async Task<List<Allocation>?> ReadAllocationsAsync(LaravelValidator v, JsonElement body)
        => (await ReadSharesAsync(v, body, "invoice_id", id => db.Invoices.AnyAsync(x => x.Id == id && x.CompanyId == Company)))
            ?.Select(s => new Allocation { InvoiceId = (int)s.Id, Amount = s.Amount }).ToList();

    /// `allocations`: [{<idKey>, amount}], absent = unchanged. Documents of another company
    /// are refused here, before the domain sees them.
    private static async Task<List<(long Id, long Amount)>?> ReadSharesAsync(LaravelValidator v, JsonElement body, string idKey, Func<long, Task<bool>> exists)
    {
        if (!body.TryGetProperty("allocations", out var list) || list.ValueKind == JsonValueKind.Null)
            return null;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 100)
        {
            v.Add("allocations", "The allocations field must be an array of at most 100 entries.");
            return null;
        }
        var result = new List<(long, long)>();
        var index = 0;
        foreach (var entry in list.EnumerateArray())
        {
            var prefix = $"allocations.{index++}.";
            if (entry.ValueKind != JsonValueKind.Object)
            {
                v.Add(prefix.TrimEnd('.'), $"The {prefix.TrimEnd('.')} field must be an object.");
                continue;
            }
            Allowed(v, entry, [idKey, "amount"], prefix);
            var document = Int(v, entry, idKey, prefix);
            var amount = Int(v, entry, "amount", prefix);
            if (document is null && !v.Has(prefix + idKey)) v.Required(prefix + idKey, null);
            if (amount is null && !v.Has(prefix + "amount")) v.Required(prefix + "amount", null);
            if (document is { } d && !await exists(d))
                v.Add(prefix + idKey, $"The selected {prefix}{idKey} is invalid.");
            if (amount is <= 0 or > MaxPrice)
                v.Add(prefix + "amount", $"The {prefix}amount field must be between 1 and {MaxPrice}.");
            if (document is not null && amount is not null)
                result.Add((document.Value, amount.Value));
        }
        return result;
    }

    // Invoices and estimates: Sales recomputes every amount from prices, quantities,
    // discounts and the company's tax types. A client never sends an amount or a tax rate.

    private static readonly string[] DraftFields =
        ["discount", "discount_type", "discount_per_item", "tax_per_item", "tax_included", "items", "taxes"];
    private static readonly string[] DocumentFields =
    [
        "customer_id", "date", "due_date", "number", "reference_number", "notes", "exchange_rate", "template_name", "custom_fields",
        .. DraftFields,
    ];
    private static readonly string[] LineFields = ["item_id", "name", "description", "unit_name", "quantity", "price", "discount", "discount_type", "taxes"];

    [HttpPost("invoices")]
    public Task<IActionResult> CreateInvoice([FromServices] Sales sales) => Write("create-invoice", new BouncerModel("invoice"), creating: true,
        body => SaveDocumentAsync(sales, DocumentData.Invoice, new DocumentForm(), body, creating: true), transaction: false);

    [HttpPatch("invoices/{id:int}")]
    public async Task<IActionResult> UpdateInvoice(int id, [FromServices] Sales sales)
    {
        var creator = await db.Invoices.Where(i => i.Id == id && i.CompanyId == Company).Select(i => new { i.CreatorId }).SingleOrDefaultAsync();
        return await Write("edit-invoice", new BouncerModel("invoice", id, creator?.CreatorId), creating: false,
            async body => await SaveDocumentAsync(sales, DocumentData.Invoice, await sales.LoadAsync(Company, DocumentData.Invoice, id), body, creating: false),
            exists: creator is not null, transaction: false);
    }

    [HttpDelete("invoices/{id:int}")]
    public async Task<IActionResult> DeleteInvoice(int id, [FromServices] Sales sales)
    {
        var creator = await db.Invoices.Where(i => i.Id == id && i.CompanyId == Company).Select(i => new { i.CreatorId }).SingleOrDefaultAsync();
        return await Write("delete-invoice", new BouncerModel("invoice", id, creator?.CreatorId), creating: false, async _ =>
        {
            await sales.DeleteInvoiceAsync(Company, id);
            return (Success(), id);
        }, exists: creator is not null, body: false, transaction: false);
    }

    [HttpPost("estimates")]
    public Task<IActionResult> CreateEstimate([FromServices] Sales sales) => Write("create-estimate", new BouncerModel("estimate"), creating: true,
        body => SaveDocumentAsync(sales, DocumentData.Estimate, new DocumentForm(), body, creating: true), transaction: false);

    [HttpPatch("estimates/{id:int}")]
    public async Task<IActionResult> UpdateEstimate(int id, [FromServices] Sales sales)
    {
        var creator = await db.Estimates.Where(e => e.Id == id && e.CompanyId == Company).Select(e => new { e.CreatorId }).SingleOrDefaultAsync();
        return await Write("edit-estimate", new BouncerModel("estimate", id, creator?.CreatorId), creating: false,
            async body => await SaveDocumentAsync(sales, DocumentData.Estimate, await sales.LoadAsync(Company, DocumentData.Estimate, id), body, creating: false),
            exists: creator is not null, transaction: false);
    }

    [HttpDelete("estimates/{id:int}")]
    public async Task<IActionResult> DeleteEstimate(int id, [FromServices] Sales sales)
    {
        var creator = await db.Estimates.Where(e => e.Id == id && e.CompanyId == Company).Select(e => new { e.CreatorId }).SingleOrDefaultAsync();
        return await Write("delete-estimate", new BouncerModel("estimate", id, creator?.CreatorId), creating: false, async _ =>
        {
            await sales.DeleteEstimateAsync(Company, id);
            return (Success(), id);
        }, exists: creator is not null, body: false, transaction: false);
    }

    private async Task<(IActionResult, long?)> SaveDocumentAsync(Sales sales, string kind, DocumentForm form, JsonElement body, bool creating)
    {
        var model = kind == DocumentData.Invoice ? "Invoice" : "Estimate";
        var v = new LaravelValidator();
        Allowed(v, body, DocumentFields, "");
        var customer = Int(v, body, "customer_id");
        var date = Date(v, body, "date");
        if (creating)
        {
            if (customer is null && !v.Has("customer_id")) v.Required("customer_id", null);
            if (date is null && !v.Has("date")) v.Required("date", null);
            if (!Has(body, "items")) v.Required("items", null);
        }
        if (Has(body, "customer_id") && customer is null && !v.Has("customer_id"))
            v.Required("customer_id", null);
        if (customer is { } c && !await db.Customers.AnyAsync(x => x.Id == c && x.CompanyId == Company))
            v.Add("customer_id", "The selected customer_id is invalid.");
        var due = Date(v, body, "due_date");
        var number = Str(v, body, "number", 255);
        var reference = Str(v, body, "reference_number", 255);
        var notes = Str(v, body, "notes", 65535);
        var template = Str(v, body, "template_name", 255);
        var rate = Num(v, body, "exchange_rate", 0.000001m, 1_000_000m);
        var applyDraft = await ReadDraftAsync(v, body);
        var answers = await ReadCustomFieldsAsync(v, body, model, form.Id);
        if (v.Failed)
            return (v.Result(), form.Id);

        if (customer is not null) form.CustomerId = customer;
        if (date is not null) form.Date = date.Value;
        if (Has(body, "due_date")) form.DueDate = due;
        if (Has(body, "reference_number")) form.ReferenceNumber = reference;
        if (Has(body, "notes")) form.Notes = notes;
        if (template is not null) form.TemplateName = template;
        // 0 on a creation without a rate: the domain asks for one when the currency is foreign.
        if (rate is not null || creating) form.ExchangeRate = rate ?? 0;
        applyDraft(form.Draft);
        form.Number = number ?? (creating ? await sales.NextNumberAsync(Company, kind, form.CustomerId) : form.Number);
        if (string.IsNullOrWhiteSpace(form.Number))
            return (NoNumber("number"), form.Id);

        var id = kind == DocumentData.Invoice
            ? await sales.SaveInvoiceAsync(Company, context.User.Id, form)
            : await sales.SaveEstimateAsync(Company, context.User.Id, form);
        await CustomFields.SaveAsync(db, Company, model, id, answers);

        var data = await ReadBackDocument(kind, id);
        return (creating ? Created(data) : Ok(data), id);
    }

    /// The amounts part of a document: lines, discounts, taxes. Applied to the draft once
    /// everything is valid; only the fields that were sent change.
    private async Task<Action<DocumentDraft>> ReadDraftAsync(LaravelValidator v, JsonElement body)
    {
        var discount = Num(v, body, "discount", 0, MaxPrice);
        var discountType = DiscountType(v, body, "discount_type");
        bool? discountPerItem = Bool(v, body, "discount_per_item"), taxPerItem = Bool(v, body, "tax_per_item"), taxIncluded = Bool(v, body, "tax_included");
        var taxTypes = await db.TaxTypes.AsNoTracking().Where(t => t.CompanyId == Company && t.TransactionType == "sales").ToDictionaryAsync(t => t.Id);
        var taxes = Taxes(v, body, "taxes", taxTypes, "");
        var items = await LinesAsync(v, body, taxTypes);
        return draft =>
        {
            if (discount is not null) draft.Discount = discount.Value;
            if (discountType is not null) draft.DiscountType = discountType;
            if (discountPerItem is not null) draft.DiscountPerItem = discountPerItem.Value;
            if (taxPerItem is not null) draft.TaxPerItem = taxPerItem.Value;
            if (taxIncluded is not null) draft.TaxIncluded = taxIncluded.Value;
            if (taxes is not null) draft.Taxes = taxes;
            if (items is not null) draft.Items = items;
        };
    }

    private async Task<Dictionary<string, object?>> ReadBackDocument(string kind, int id)
    {
        Dictionary<string, object?> row;
        if (kind == DocumentData.Invoice)
        {
            row = V2Controller.Row(await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == id));
            row["items"] = V2Controller.Rows(await db.InvoiceItems.AsNoTracking().Where(x => x.InvoiceId == id).OrderBy(x => x.Id).ToListAsync());
            row["taxes"] = V2Controller.Rows(await db.Taxes.AsNoTracking().Where(x => x.InvoiceId == id).OrderBy(x => x.Id).ToListAsync());
        }
        else
        {
            row = V2Controller.Row(await db.Estimates.AsNoTracking().SingleAsync(e => e.Id == id));
            row["items"] = V2Controller.Rows(await db.EstimateItems.AsNoTracking().Where(x => x.EstimateId == id).OrderBy(x => x.Id).ToListAsync());
            row["taxes"] = V2Controller.Rows(await db.Taxes.AsNoTracking().Where(x => x.EstimateId == id).OrderBy(x => x.Id).ToListAsync());
        }
        row["custom_fields"] = await V2Controller.CustomFieldValuesAsync(db, Company, kind == DocumentData.Invoice ? "Invoice" : "Estimate", id);
        return new Dictionary<string, object?> { ["data"] = row };
    }

    /// `items`: 1 to 200 lines, each priced in cents; `item_id` must be the company's.
    private async Task<List<DraftItem>?> LinesAsync(LaravelValidator v, JsonElement body, Dictionary<int, TaxType> taxTypes)
    {
        if (!body.TryGetProperty("items", out var list))
            return null;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > 200)
        {
            v.Add("items", "The items field must be an array of 1 to 200 lines.");
            return null;
        }
        var lines = new List<DraftItem>();
        var index = 0;
        foreach (var entry in list.EnumerateArray())
        {
            var prefix = $"items.{index++}.";
            if (entry.ValueKind != JsonValueKind.Object)
            {
                v.Add(prefix.TrimEnd('.'), $"The {prefix.TrimEnd('.')} field must be an object.");
                continue;
            }
            Allowed(v, entry, LineFields, prefix);
            var name = Str(v, entry, "name", 255, prefix);
            v.Required(prefix + "name", string.IsNullOrWhiteSpace(name) ? null : name);
            var price = Int(v, entry, "price", prefix);
            if (price is null && !v.Has(prefix + "price")) v.Required(prefix + "price", null);
            if (price is < 0 or > MaxPrice)
                v.Add(prefix + "price", $"The {prefix}price field must be between 0 and {MaxPrice}.");
            var item = Int(v, entry, "item_id", prefix);
            if (item is { } i && !await db.Items.AnyAsync(x => x.Id == i && x.CompanyId == Company))
                v.Add(prefix + "item_id", $"The selected {prefix}item_id is invalid.");
            lines.Add(new DraftItem
            {
                ItemId = (int?)item, Name = name?.Trim() ?? "", Description = Str(v, entry, "description", 65535, prefix),
                UnitName = Str(v, entry, "unit_name", 255, prefix),
                Quantity = Num(v, entry, "quantity", 0.0001m, 1_000_000_000m, prefix) ?? 1,
                Price = price ?? 0,
                Discount = Num(v, entry, "discount", 0, MaxPrice, prefix) ?? 0,
                DiscountType = DiscountType(v, entry, "discount_type", prefix) ?? "fixed",
                Taxes = Taxes(v, entry, "taxes", taxTypes, prefix) ?? [],
            });
        }
        return lines;
    }

    /// `taxes`: [{tax_type_id}] of the company's sales tax types; name, rate and compounding
    /// come from the tax type, the amount from the computation.
    private static List<DraftTax>? Taxes(LaravelValidator v, JsonElement body, string key, Dictionary<int, TaxType> types, string prefix)
    {
        if (!body.TryGetProperty(key, out var list) || list.ValueKind == JsonValueKind.Null)
            return null;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 20)
        {
            v.Add(prefix + key, $"The {prefix}{key} field must be an array of at most 20 taxes.");
            return null;
        }
        var taxes = new List<DraftTax>();
        var index = 0;
        foreach (var entry in list.EnumerateArray())
        {
            var at = $"{prefix}{key}.{index++}.";
            if (entry.ValueKind != JsonValueKind.Object)
            {
                v.Add(at.TrimEnd('.'), $"The {at.TrimEnd('.')} field must be an object.");
                continue;
            }
            Allowed(v, entry, ["tax_type_id"], at);
            var id = Int(v, entry, "tax_type_id", at);
            if (id is null || !types.TryGetValue((int)id, out var type))
            {
                if (!v.Has(at + "tax_type_id")) v.Add(at + "tax_type_id", $"The selected {at}tax_type_id is invalid.");
                continue;
            }
            taxes.Add(new DraftTax
            {
                TaxTypeId = type.Id, Name = type.Name, Percent = type.Percent, CalculationType = type.CalculationType,
                FixedAmount = type.FixedAmount, Compound = type.CompoundTax != 0,
            });
        }
        if (taxes.Select(t => t.TaxTypeId).Distinct().Count() != taxes.Count)
            v.Add(prefix + key, $"The {prefix}{key} field has a duplicate tax type.");
        return taxes;
    }

    private static decimal? Num(LaravelValidator v, JsonElement body, string key, decimal min, decimal max, string prefix = "")
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var n) && n >= min && n <= max)
            return n;
        v.Add(prefix + key, $"The {prefix}{key} field must be a number between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}.");
        return null;
    }

    private static bool? Bool(LaravelValidator v, JsonElement body, string key)
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return value.GetBoolean();
        v.Add(key, $"The {key} field must be true or false.");
        return null;
    }

    private static string? DiscountType(LaravelValidator v, JsonElement body, string key, string prefix = "")
        => Choice(v, body, key, ["fixed", "percentage"], prefix);

    private static string? Choice(LaravelValidator v, JsonElement body, string key, string[] choices, string prefix = "")
    {
        var value = Str(v, body, key, 20, prefix);
        if (value is null || choices.Contains(value))
            return value;
        v.Add(prefix + key, $"The selected {prefix}{key} is invalid.");
        return null;
    }

    /// No number sent and none generated: the company has no `<kind>_number_format`.
    private static IActionResult NoNumber(string key) => LaravelResponse.ValidationError(new Dictionary<string, string[]>
        { [key] = [$"The {key} field is required when the company has no number format."] });

    private async Task<int?> CompanyCurrencyAsync()
        => int.TryParse(await db.CompanySettings.Where(s => s.CompanyId == Company && s.Option == "currency")
            .Select(s => s.Value).FirstOrDefaultAsync(), out var c) ? c : null;

    // Validation helpers: strict JSON types, no coercion.

    private static DateOnly? Date(LaravelValidator v, JsonElement body, string key, string prefix = "")
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        v.Add(prefix + key, $"The {prefix}{key} field must match the format Y-m-d.");
        return null;
    }

    private static bool Has(JsonElement body, string key) => body.TryGetProperty(key, out _);

    private static void Allowed(LaravelValidator v, JsonElement body, string[] allowed, string prefix)
    {
        foreach (var property in body.EnumerateObject().Where(p => !allowed.Contains(p.Name)))
            v.Add(prefix + property.Name, $"The {prefix}{property.Name} field is prohibited.");
    }

    private static string? Str(LaravelValidator v, JsonElement body, string key, int max, string prefix = "")
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
        {
            v.Add(prefix + key, $"The {prefix}{key} field must be a string.");
            return null;
        }
        var text = value.GetString()!;
        if (text.Length > max)
            v.Add(prefix + key, $"The {prefix}{key} field must not be greater than {max} characters.");
        return text.Length == 0 ? null : text;
    }

    private static long? Int(LaravelValidator v, JsonElement body, string key, string prefix = "")
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n))
            return n;
        v.Add(prefix + key, $"The {prefix}{key} field must be an integer.");
        return null;
    }

    private async Task<List<CustomFieldAnswer>> ReadCustomFieldsAsync(LaravelValidator v, JsonElement body, string model, long? recordId)
    {
        var answers = await CustomFields.LoadAsync(db, Company, model, recordId);
        if (body.TryGetProperty("custom_fields", out var given) && given.ValueKind != JsonValueKind.Null)
        {
            if (given.ValueKind != JsonValueKind.Object)
                v.Add("custom_fields", "The custom_fields field must be an object.");
            else
                foreach (var property in given.EnumerateObject())
                {
                    var key = $"custom_fields.{property.Name}";
                    if (answers.FirstOrDefault(a => a.Field.Slug == property.Name) is not { } answer)
                        v.Add(key, $"The selected {key} is invalid.");
                    else if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                        answer.Value = property.Value.GetString();
                    else if (property.Value.ValueKind == JsonValueKind.Number)
                        answer.Value = property.Value.GetRawText();
                    else if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        answer.Checked = property.Value.GetBoolean();
                    else
                        v.Add(key, $"The {key} field must be a string, a number or a boolean.");
                }
        }
        var zone = await db.CompanySettings.Where(s => s.CompanyId == Company && s.Option == "time_zone").Select(s => s.Value).FirstOrDefaultAsync();
        foreach (var answer in answers)
            if (CustomFields.Validate([answer], zone) is { } error)
                v.Add($"custom_fields.{answer.Field.Slug}", error);
        return answers;
    }

    // The write pipeline

    private delegate Task<(IActionResult Result, long? Id)> Action(JsonElement body);

    /// Order: scope (403), record (404), Bouncer (403), body (415/422), idempotency, then the
    /// action — in a transaction of the request's context, or (`transaction: false`) left to
    /// a domain service that opens its own. Every outcome after authentication is audited.
    ///
    /// An `Idempotency-Key` is reserved (audit row with status 0) before the action runs, so
    /// the unique index stops a concurrent twin even when the action commits on its own:
    /// success fills the reserved row in, failure deletes it so the key can be retried.
    /// `creating` marks the requests that take a key: creations, and the actions that must
    /// not run twice (sending, converting, crediting).
    ///
    /// `also` is a second ability for an action that touches two kinds of records.
    private async Task<IActionResult> Write(string ability, BouncerModel model, bool creating, Action action,
        bool exists = true, bool body = true, bool transaction = true, (string Ability, BouncerModel Model)? also = null)
    {
        string? key = creating ? Request.Headers["Idempotency-Key"].ToString() is { Length: > 0 } k ? k : null : null;
        string raw = "";

        async Task<IActionResult> Done(IActionResult result, long? id, bool keep = false)
        {
            db.ChangeTracker.Clear();
            db.ApiAuditLogs.Add(Audit(result, id, keep ? key : null, keep ? Hash(raw) : null, keep ? Serialize(result) : null));
            await db.SaveChangesAsync();
            return result;
        }

        if (!context.TokenCan(ability) || also is { } second && !context.TokenCan(second.Ability))
            return await Done(LaravelResponse.Forbidden(), model.Id);
        if (!exists)
            return await Done(LaravelResponse.Message(StatusCodes.Status404NotFound, "Not found."), model.Id);
        if (!await bouncer.CanAsync(ability, model) || also is { } other && !await bouncer.CanAsync(other.Ability, other.Model))
            return await Done(LaravelResponse.Forbidden(), model.Id);

        var json = default(JsonElement);
        if (body)
        {
            if (Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
                return await Done(LaravelResponse.Message(StatusCodes.Status415UnsupportedMediaType, "The body must be application/json."), model.Id);
            try
            {
                using var reader = new StreamReader(Request.Body, Encoding.UTF8);
                raw = await reader.ReadToEndAsync();
            }
            catch (BadHttpRequestException e)
            {
                return await Done(LaravelResponse.Message(e.StatusCode, "The body must not be greater than 64 KB."), model.Id);
            }
            try
            {
                json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 8 }).RootElement;
            }
            catch (JsonException)
            {
                return await Done(LaravelResponse.ValidationError(new Dictionary<string, string[]> { ["body"] = ["The body must be valid JSON."] }), model.Id);
            }
            if (json.ValueKind != JsonValueKind.Object)
                return await Done(LaravelResponse.ValidationError(new Dictionary<string, string[]> { ["body"] = ["The body must be a JSON object."] }), model.Id);
        }

        if (key is not null)
        {
            if (key.Length > 255 || key.Any(c => c is < '!' or > '~'))
                return await Done(LaravelResponse.ValidationError(new Dictionary<string, string[]>
                    { ["idempotency_key"] = ["The Idempotency-Key header must be 1 to 255 visible ASCII characters."] }), model.Id);
            if (await ReplayAsync(key, raw) is { } replay)
                return replay;
        }

        ApiAuditLog? reservation = null;
        if (key is not null)
        {
            reservation = Audit(new StatusCodeResult(0), null, key, Hash(raw), null);
            db.ApiAuditLogs.Add(reservation);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                // A twin reserved the key between our lookup and our insert.
                db.ChangeTracker.Clear();
                return await ReplayAsync(key, raw) ?? throw new InvalidOperationException("Idempotency-Key reserved without a row.");
            }
            db.ChangeTracker.Clear();
        }

        IActionResult result;
        long? id;
        var tx = transaction ? await db.Database.BeginTransactionAsync() : null;
        try
        {
            try { (result, id) = await action(json); }
            catch (SalesException e)
            {
                // The domain's last word (allocation rules…), in French like the UI.
                (result, id) = (LaravelResponse.ValidationError(new Dictionary<string, string[]> { ["request"] = [e.Message] }), model.Id);
            }
            var succeeded = result is ObjectResult { StatusCode: >= 200 and < 300 };
            if (tx is not null)
            {
                if (succeeded) await tx.CommitAsync(); else await tx.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            if (reservation is not null)
            {
                if (succeeded)
                {
                    reservation.Status = StatusOf(result);
                    reservation.ResourceId = id;
                    reservation.Response = Serialize(result);
                    db.ApiAuditLogs.Update(reservation);
                    await db.SaveChangesAsync();
                    return result;
                }
                db.ApiAuditLogs.Remove(reservation);
                await db.SaveChangesAsync();
            }
            return await Done(result, id);
        }
        finally
        {
            if (tx is not null)
                await tx.DisposeAsync();
        }
    }

    private async Task<IActionResult?> ReplayAsync(string key, string raw)
    {
        var stored = await db.ApiAuditLogs.AsNoTracking()
            .SingleOrDefaultAsync(a => a.ApiClientId == ClientId && a.IdempotencyKey == key);
        if (stored is null)
            return null;
        if (stored.Method != Request.Method || stored.Path != Request.Path.Value || stored.RequestHash != Hash(raw))
            return LaravelResponse.ValidationError(new Dictionary<string, string[]>
                { ["idempotency_key"] = ["The Idempotency-Key was already used with a different request."] });
        if (stored.Status == 0)
            return LaravelResponse.Message(StatusCodes.Status409Conflict, "A request with this Idempotency-Key is still in progress.");
        Response.Headers["Idempotent-Replayed"] = "true";
        return new ContentResult { StatusCode = stored.Status, Content = stored.Response, ContentType = "application/json" };
    }

    private ApiAuditLog Audit(IActionResult result, long? id, string? key, string? hash, string? response) => new()
    {
        ApiClientId = ClientId, CompanyId = Company, Method = Request.Method, Path = Truncate(Request.Path.Value ?? "", 255),
        Status = StatusOf(result), ResourceId = id, IdempotencyKey = key, RequestHash = hash, Response = response,
        CreatedAt = Timestamp.Now(),
    };

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        ContentResult c => c.StatusCode ?? 200,
        _ => 200,
    };

    private static string? Serialize(IActionResult result)
        => result is ObjectResult o ? JsonSerializer.Serialize(o.Value, V2Controller.Json) : null;

    private static string Hash(string raw) => PersonalAccessToken.Hash(raw);

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static IActionResult Created(Dictionary<string, object?> data) => new ObjectResult(data) { StatusCode = StatusCodes.Status201Created };

    private static IActionResult Success() => new OkObjectResult(new Dictionary<string, object?> { ["success"] = true });
}
