using System.Globalization;
using System.Text;
using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.V2;

/// POST /api/v2/oauth/token, RFC 6749 §4.4 (client_credentials) with its error format
/// (§5.2): form-encoded body, client authenticated by HTTP Basic or by the body.
[ApiController]
[EnableRateLimiting(RateLimits.Login)]
public class OAuthTokenController(ApplicationDbContext db, IDataProtectionProvider protection) : ControllerBase
{
    [HttpPost("api/v2/oauth/token")]
    public async Task<IActionResult> Token()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        if (!Request.HasFormContentType)
            return Error(400, "invalid_request");
        var form = await Request.ReadFormAsync();
        if (form["grant_type"] != "client_credentials")
            return Error(400, form.ContainsKey("grant_type") ? "unsupported_grant_type" : "invalid_request");

        string? id = form["client_id"], secret = form["client_secret"];
        var basic = Request.Headers.Authorization.ToString();
        if (basic.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            if (id is not null)
                return Error(400, "invalid_request");   // one authentication method only (§2.3)
            try
            {
                var pair = Encoding.UTF8.GetString(Convert.FromBase64String(basic["Basic ".Length..].Trim())).Split(':', 2);
                (id, secret) = (Uri.UnescapeDataString(pair[0]), pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : null);
            }
            catch (FormatException) { return InvalidClient(); }
        }
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret) || id.Length > 64 || secret.Length > 256)
            return InvalidClient();

        var client = await db.ApiClients.SingleOrDefaultAsync(c => c.ClientId == id);
        if (!ApiClients.SecretMatches(client, secret) || !ApiClients.Usable(client!)
            || !await db.UserCompanies.AnyAsync(uc => uc.UserId == client!.UserId && uc.CompanyId == client.CompanyId))
            return InvalidClient();

        var granted = ApiClients.ScopeList(client!.Scopes);
        var requested = form.ContainsKey("scope") ? ApiClients.ScopeList(form["scope"].ToString()) : granted;
        if (requested.Length == 0 || requested.Any(s => !granted.Contains(s)))
            return Error(400, "invalid_scope");

        return Ok(new Dictionary<string, object?>
        {
            ["access_token"] = ApiClients.IssueToken(protection, client, requested.Distinct()),
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)ApiClients.TokenLifetime.TotalSeconds,
            ["scope"] = string.Join(' ', requested.Distinct()),
        });
    }

    private IActionResult InvalidClient()
    {
        Response.Headers.WWWAuthenticate = "Basic realm=\"factos\"";
        return Error(401, "invalid_client");
    }

    private static IActionResult Error(int status, string error)
        => new ObjectResult(new Dictionary<string, object?> { ["error"] = error }) { StatusCode = status };
}

/// Read-only /api/v2, Factos's own API. Every route needs the client's scope AND the
/// Bouncer ability of the user it acts for, and only sees the client's company. Another
/// company's record and a missing one answer the same 404.
[ApiController]
[Authorize(AuthenticationSchemes = ApiClients.Scheme)]
[ServiceFilter(typeof(CompanyScopeFilter))]
[EnableRateLimiting(RateLimits.Api)]
[Route("api/v2")]
public class V2Controller(ApplicationDbContext db, CompanyContext context, Bouncer bouncer) : ControllerBase
{
    private const int MaxPerPage = 100;

    private int Company => context.CompanyId!.Value;

    // Contacts and catalog

    [HttpGet("customers")]
    public Task<IActionResult> Customers() => List("view-customer", "customer", db.Customers.Where(c => c.CompanyId == Company).OrderBy(c => c.Id));

    [HttpGet("customers/{id:long}")]
    public Task<IActionResult> Customer(long id) => One("view-customer", "customer",
        db.Customers.Where(c => c.CompanyId == Company && c.Id == id), c => c.CreatorId, async (c, row) =>
        {
            row["addresses"] = Rows(await db.Addresses.Where(a => a.CustomerId == c.Id && a.CompanyId == Company).OrderBy(a => a.Id).ToListAsync());
            row["custom_fields"] = await CustomFieldValuesAsync(db, Company, "Customer", c.Id);
        });

    [HttpGet("items")]
    public Task<IActionResult> Items() => List("view-item", "item", db.Items.Where(i => i.CompanyId == Company).OrderBy(i => i.Id));

    [HttpGet("items/{id:int}")]
    public Task<IActionResult> Item(int id) => One("view-item", "item",
        db.Items.Where(i => i.CompanyId == Company && i.Id == id), i => i.CreatorId, async (i, row) =>
        {
            row["taxes"] = Rows(await db.Taxes.Where(t => t.ItemId == i.Id && t.CompanyId == Company).OrderBy(t => t.Id).ToListAsync());
            row["custom_fields"] = await CustomFieldValuesAsync(db, Company, "Item", i.Id);
        });

    // Sales

    [HttpGet("invoices")]
    public Task<IActionResult> Invoices() => List("view-invoice", "invoice", db.Invoices.Where(i => i.CompanyId == Company).OrderBy(i => i.Id),
        [CustomerId, Status, From, To], (q, f) => q
            .When(f.Customer is not null, i => i.CustomerId == f.Customer)
            .When(f.Status is not null, i => i.Status == f.Status)
            .When(f.From is not null, i => i.InvoiceDate >= f.From!.Value.ToDateTime(TimeOnly.MinValue))
            .When(f.To is not null, i => i.InvoiceDate < f.To!.Value.AddDays(1).ToDateTime(TimeOnly.MinValue)));

    [HttpGet("invoices/{id:int}")]
    public Task<IActionResult> Invoice(int id) => One("view-invoice", "invoice",
        db.Invoices.Where(i => i.CompanyId == Company && i.Id == id), i => i.CreatorId, async (i, row) =>
        {
            row["items"] = Rows(await db.InvoiceItems.Where(x => x.InvoiceId == i.Id && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
            row["taxes"] = Rows(await db.Taxes.Where(x => x.InvoiceId == i.Id && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
        });

    [HttpGet("invoices/{id:int}/email-logs")]
    public Task<IActionResult> InvoiceMails(int id) => Mails("view-invoice", "invoice", "invoice", id,
        db.Invoices.AnyAsync(i => i.CompanyId == Company && i.Id == id));

    [HttpGet("estimates")]
    public Task<IActionResult> Estimates() => List("view-estimate", "estimate", db.Estimates.Where(e => e.CompanyId == Company).OrderBy(e => e.Id),
        [CustomerId, Status, From, To], (q, f) => q
            .When(f.Customer is not null, e => e.CustomerId == f.Customer)
            .When(f.Status is not null, e => e.Status == f.Status)
            .When(f.From is not null, e => e.EstimateDate >= f.From!.Value)
            .When(f.To is not null, e => e.EstimateDate <= f.To!.Value));

    [HttpGet("estimates/{id:int}")]
    public Task<IActionResult> Estimate(int id) => One("view-estimate", "estimate",
        db.Estimates.Where(e => e.CompanyId == Company && e.Id == id), e => e.CreatorId, async (e, row) =>
        {
            row["items"] = Rows(await db.EstimateItems.Where(x => x.EstimateId == e.Id && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
            row["taxes"] = Rows(await db.Taxes.Where(x => x.EstimateId == e.Id && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
        });

    [HttpGet("estimates/{id:int}/email-logs")]
    public Task<IActionResult> EstimateMails(int id) => Mails("view-estimate", "estimate", "estimate", id,
        db.Estimates.AnyAsync(e => e.CompanyId == Company && e.Id == id));

    [HttpGet("payments")]
    public Task<IActionResult> Payments() => List("view-payment", "customer_payment", db.Payments.Where(p => p.CompanyId == Company).OrderBy(p => p.Id),
        [CustomerId, From, To], (q, f) => q
            .When(f.Customer is not null, p => p.CustomerId == f.Customer)
            .When(f.From is not null, p => p.PaymentDate >= f.From!.Value)
            .When(f.To is not null, p => p.PaymentDate <= f.To!.Value));

    [HttpGet("payments/{id:long}")]
    public Task<IActionResult> Payment(long id) => One("view-payment", "customer_payment",
        db.Payments.Where(p => p.CompanyId == Company && p.Id == id), p => p.CreatorId, async (p, row) =>
            row["allocations"] = Rows(await db.PaymentAllocations.Where(a => a.PaymentId == p.Id).OrderBy(a => a.Id).ToListAsync()));

    [HttpGet("payments/{id:long}/email-logs")]
    public Task<IActionResult> PaymentMails(long id) => Mails("view-payment", "customer_payment", "payment", id,
        db.Payments.AnyAsync(p => p.CompanyId == Company && p.Id == id));

    [HttpGet("custom-fields")]
    public Task<IActionResult> CustomFields() => List("view-custom-field", "custom_field", db.CustomFields.Where(f => f.CompanyId == Company).OrderBy(f => f.Order).ThenBy(f => f.Id));

    // Purchasing

    [HttpGet("suppliers")]
    public Task<IActionResult> Suppliers() => List("view-supplier", "supplier", db.Suppliers.Where(s => s.CompanyId == Company).OrderBy(s => s.Id));

    [HttpGet("suppliers/{id:long}")]
    public Task<IActionResult> Supplier(long id) => One("view-supplier", "supplier",
        db.Suppliers.Where(s => s.CompanyId == Company && s.Id == id), s => s.CreatorId);

    [HttpGet("bills")]
    public Task<IActionResult> Bills() => List("view-bill", "bill", db.Bills.Where(b => b.CompanyId == Company).OrderBy(b => b.Id),
        [SupplierId, Status, From, To], (q, f) => q
            .When(f.Supplier is not null, b => b.SupplierId == f.Supplier)
            .When(f.Status is not null, b => b.Status == f.Status)
            .When(f.From is not null, b => b.DocumentDate >= f.From!.Value)
            .When(f.To is not null, b => b.DocumentDate <= f.To!.Value));

    [HttpGet("bills/{id:long}")]
    public Task<IActionResult> Bill(long id) => One("view-bill", "bill",
        db.Bills.Where(b => b.CompanyId == Company && b.Id == id), b => b.CreatorId, async (b, row) =>
            row["items"] = Rows(await db.BillItems.Where(x => x.BillId == b.Id && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync()));

    [HttpGet("supplier-payments")]
    public Task<IActionResult> SupplierPayments() => List("view-supplier-payment", "supplier_payment", db.SupplierPayments.Where(p => p.CompanyId == Company).OrderBy(p => p.Id),
        [SupplierId, Status, From, To], (q, f) => q
            .When(f.Supplier is not null, p => p.SupplierId == f.Supplier)
            .When(f.Status is not null, p => p.Status == f.Status)
            .When(f.From is not null, p => p.PaymentDate >= f.From!.Value)
            .When(f.To is not null, p => p.PaymentDate <= f.To!.Value));

    [HttpGet("supplier-payments/{id:long}")]
    public Task<IActionResult> SupplierPayment(long id) => One("view-supplier-payment", "supplier_payment",
        db.SupplierPayments.Where(p => p.CompanyId == Company && p.Id == id), p => p.CreatorId, async (p, row) =>
            row["allocations"] = Rows(await db.SupplierPaymentAllocations.Where(a => a.SupplierPaymentId == p.Id && a.CompanyId == Company).OrderBy(a => a.Id).ToListAsync()));

    [HttpGet("supplier-credits")]
    public Task<IActionResult> SupplierCredits() => List("view-supplier-credit", "supplier_credit", db.SupplierCredits.Where(c => c.CompanyId == Company).OrderBy(c => c.Id),
        [SupplierId, Status, From, To], (q, f) => q
            .When(f.Supplier is not null, c => c.SupplierId == f.Supplier)
            .When(f.Status is not null, c => c.Status == f.Status)
            .When(f.From is not null, c => c.DocumentDate >= f.From!.Value)
            .When(f.To is not null, c => c.DocumentDate <= f.To!.Value));

    [HttpGet("supplier-credits/{id:long}")]
    public Task<IActionResult> SupplierCredit(long id) => One("view-supplier-credit", "supplier_credit",
        db.SupplierCredits.Where(c => c.CompanyId == Company && c.Id == id), c => c.CreatorId, async (c, row) =>
        {
            row["items"] = Rows(await db.SupplierCreditItems.Where(x => x.SupplierCreditId == c.Id && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
            row["allocations"] = Rows(await db.SupplierCreditAllocations.Where(a => a.SupplierCreditId == c.Id && a.CompanyId == Company).OrderBy(a => a.Id).ToListAsync());
        });

    [HttpGet("supplier-refunds")]
    public Task<IActionResult> SupplierRefunds() => List("view-supplier-refund", "supplier_refund", db.SupplierRefunds.Where(r => r.CompanyId == Company).OrderBy(r => r.Id),
        [SupplierId, Status, From, To], (q, f) => q
            .When(f.Supplier is not null, r => r.SupplierId == f.Supplier)
            .When(f.Status is not null, r => r.Status == f.Status)
            .When(f.From is not null, r => r.PaymentDate >= f.From!.Value)
            .When(f.To is not null, r => r.PaymentDate <= f.To!.Value));

    [HttpGet("supplier-refunds/{id:long}")]
    public Task<IActionResult> SupplierRefund(long id) => One("view-supplier-refund", "supplier_refund",
        db.SupplierRefunds.Where(r => r.CompanyId == Company && r.Id == id), r => r.CreatorId);

    [HttpGet("expenses")]
    public Task<IActionResult> Expenses() => List("view-expense", "expense", db.Expenses.Where(e => e.CompanyId == Company).OrderBy(e => e.Id),
        [CustomerId, SupplierId, From, To], (q, f) => q
            .When(f.Customer is not null, e => e.CustomerId == f.Customer)
            .When(f.Supplier is not null, e => e.SupplierId == f.Supplier)
            .When(f.From is not null, e => e.ExpenseDate >= f.From!.Value)
            .When(f.To is not null, e => e.ExpenseDate <= f.To!.Value));

    [HttpGet("expenses/{id:int}")]
    public Task<IActionResult> Expense(int id) => One("view-expense", "expense",
        db.Expenses.Where(e => e.CompanyId == Company && e.Id == id), e => e.CreatorId, async (e, row) =>
        {
            row["taxes"] = Rows(await db.Taxes.Where(t => t.ExpenseId == e.Id && t.CompanyId == Company).OrderBy(t => t.Id).ToListAsync());
            row["custom_fields"] = await CustomFieldValuesAsync(db, Company, "Expense", e.Id);
        });

    [HttpGet("expenses/{id:int}/files")]
    public async Task<IActionResult> ListExpenseFiles(int id, [FromServices] ExpenseFiles files)
        => await DenyExpenseAsync(id) ?? Ok(new Dictionary<string, object?> { ["data"] = FileRows(files, id) });

    [HttpGet("expenses/{id:int}/files/{name}")]
    public async Task<IActionResult> DownloadExpenseFile(int id, string name, [FromServices] ExpenseFiles files)
        => await DenyExpenseAsync(id)
           ?? (files.Find(id, name) is { } path ? File(System.IO.File.OpenRead(path), "application/octet-stream", name) : NotFound());

    /// Same order as One(): scope, record, Bouncer. Null when the expense may be read.
    private async Task<IActionResult?> DenyExpenseAsync(int id)
    {
        if (!context.TokenCan("view-expense"))
            return LaravelResponse.Forbidden();
        Expense? expense = await db.Expenses.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id && e.CompanyId == Company);
        if (expense is null)
            return NotFound();
        return await bouncer.CanAsync("view-expense", new BouncerModel("expense", id, expense.CreatorId)) ? null : LaravelResponse.Forbidden();
    }

    internal static List<Dictionary<string, object?>> FileRows(ExpenseFiles files, long expenseId)
        => files.List(expenseId).Select(f => new Dictionary<string, object?> { ["name"] = f.Name, ["size"] = f.Size }).ToList();

    // PDFs, as the UI prints them

    [HttpGet("invoices/{id:int}/pdf")]
    public Task<IActionResult> InvoicePdf(int id, [FromServices] AppDbFactory dbs, [FromServices] Sales sales, [FromServices] Logos logos)
        => Pdf("view-invoice", "invoice", DocumentData.Invoice, id,
            db.Invoices.Where(i => i.CompanyId == Company && i.Id == id).Select(i => i.CreatorId), dbs, sales, logos);

    [HttpGet("estimates/{id:int}/pdf")]
    public Task<IActionResult> EstimatePdf(int id, [FromServices] AppDbFactory dbs, [FromServices] Sales sales, [FromServices] Logos logos)
        => Pdf("view-estimate", "estimate", DocumentData.Estimate, id,
            db.Estimates.Where(e => e.CompanyId == Company && e.Id == id).Select(e => e.CreatorId), dbs, sales, logos);

    [HttpGet("payments/{id:long}/pdf")]
    public Task<IActionResult> PaymentPdf(long id, [FromServices] AppDbFactory dbs, [FromServices] Sales sales, [FromServices] Logos logos)
        => Pdf("view-payment", "customer_payment", DocumentData.Payment, id,
            db.Payments.Where(p => p.CompanyId == Company && p.Id == id).Select(p => p.CreatorId), dbs, sales, logos);

    private async Task<IActionResult> Pdf(string ability, string type, string kind, long id, IQueryable<int?> creator,
        AppDbFactory dbs, Sales sales, Logos logos)
    {
        if (!context.TokenCan(ability))
            return LaravelResponse.Forbidden();
        var found = await creator.Select(c => new { Creator = c }).SingleOrDefaultAsync();
        if (found is null)
            return NotFound();
        if (!await bouncer.CanAsync(ability, new BouncerModel(type, id, found.Creator)))
            return LaravelResponse.Forbidden();
        if (await DocumentData.LoadAsync(dbs, sales, kind, id, Company) is not { } data)
            return NotFound();
        return File(DocumentPdf.Render(data, logos.Read(data.Company.Logo)), "application/pdf", data.FileName);
    }

    // Recurring invoices

    [HttpGet("recurring-invoices")]
    public Task<IActionResult> RecurringInvoices() => List("view-recurring-invoice", "recurring_invoice",
        db.RecurringInvoices.Where(r => r.CompanyId == Company).OrderBy(r => r.Id),
        [CustomerId, Status], (q, f) => q
            .When(f.Customer is not null, r => r.CustomerId == f.Customer)
            .When(f.Status is not null, r => r.Status == f.Status));

    [HttpGet("recurring-invoices/{id:long}")]
    public Task<IActionResult> RecurringInvoice(long id) => One("view-recurring-invoice", "recurring_invoice",
        db.RecurringInvoices.Where(r => r.CompanyId == Company && r.Id == id), r => r.CreatorId, async (r, row) =>
        {
            row["items"] = Rows(await db.InvoiceItems.Where(x => x.RecurringInvoiceId == r.Id && x.InvoiceId == null && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
            row["taxes"] = Rows(await db.Taxes.Where(x => x.RecurringInvoiceId == r.Id && x.InvoiceId == null && x.CompanyId == Company).OrderBy(x => x.Id).ToListAsync());
        });

    // Reference data: what a client needs to fill ids in. Tax types follow their ability;
    // the rest (company configuration, global lists) only needs a valid client.

    [HttpGet("tax-types")]
    public Task<IActionResult> TaxTypes() => List("view-tax-type", "tax_type", db.TaxTypes.Where(t => t.CompanyId == Company).OrderBy(t => t.Id));

    [HttpGet("units")]
    public async Task<IActionResult> Units() => All(await db.Units.AsNoTracking().Where(u => u.CompanyId == Company).OrderBy(u => u.Id).ToListAsync());

    [HttpGet("payment-methods")]
    public async Task<IActionResult> PaymentMethods() => All(await db.PaymentMethods.AsNoTracking().Where(m => m.CompanyId == Company).OrderBy(m => m.Id).ToListAsync());

    [HttpGet("expense-categories")]
    public async Task<IActionResult> ExpenseCategories() => All(await db.ExpenseCategories.AsNoTracking().Where(c => c.CompanyId == Company).OrderBy(c => c.Id).ToListAsync());

    [HttpGet("currencies")]
    public async Task<IActionResult> Currencies() => All(await db.Currencies.AsNoTracking().OrderBy(c => c.Id).ToListAsync());

    [HttpGet("countries")]
    public async Task<IActionResult> Countries() => All(await db.Countries.AsNoTracking().OrderBy(c => c.Id).ToListAsync());

    /// The client's company, with its default currency.
    [HttpGet("company")]
    public async Task<IActionResult> CompanyInfo()
    {
        var row = Row(await db.Companies.AsNoTracking().SingleAsync(c => c.Id == Company));
        row["currency_id"] = int.TryParse(await db.CompanySettings.Where(s => s.CompanyId == Company && s.Option == "currency")
            .Select(s => s.Value).FirstOrDefaultAsync(), out var currency) ? currency : null;
        return Ok(new Dictionary<string, object?> { ["data"] = row });
    }

    private IActionResult All<T>(IEnumerable<T> rows) => Ok(new Dictionary<string, object?> { ["data"] = Rows(rows) });

    // Plumbing

    // List filters. `updated_since` works on every list, the others only where declared;
    // an unsupported or malformed one answers 422 rather than being silently ignored.
    private const string CustomerId = "customer_id", SupplierId = "supplier_id", Status = "status", From = "from", To = "to",
        UpdatedSince = "updated_since";
    private static readonly string[] AllFilters = [CustomerId, SupplierId, Status, From, To, UpdatedSince];

    private sealed record Filters(long? Customer, long? Supplier, string? Status, DateOnly? From, DateOnly? To, DateTime? UpdatedSince);

    private Task<IActionResult> List<T>(string ability, string type, IQueryable<T> query) where T : class
        => List(ability, type, query, [], (q, _) => q);

    /// Paginated list; `limit` is capped at 100. Abilities limited to owned records
    /// (`only_owned`) do not open a list: the caller gets 403 rather than a partial one.
    private async Task<IActionResult> List<T>(string ability, string type, IQueryable<T> query,
        string[] supported, Func<IQueryable<T>, Filters, IQueryable<T>> filter) where T : class
    {
        if (!await bouncer.CanAsync(ability, new BouncerModel(type)))
            return LaravelResponse.Forbidden();
        if (ReadFilters([.. supported, UpdatedSince], out var invalid) is not { } filters)
            return invalid!;
        query = filter(query, filters);
        if (filters.UpdatedSince is { } since)
            query = query.Where(x => EF.Property<DateTime?>(x, "UpdatedAt") >= since);
        var perPage = int.TryParse(Request.Query["limit"], out var l) ? Math.Clamp(l, 1, MaxPerPage) : 15;
        return Ok(await LaravelResponse.PaginateAsync(query.AsNoTracking(), Request, x => Task.FromResult(Row(x)), perPage, keepQuery: true));
    }

    private Filters? ReadFilters(string[] supported, out IActionResult? invalid)
    {
        var errors = new Dictionary<string, string[]>();
        string? Value(string key) => Request.Query[key].ToString() is { Length: > 0 } v ? v : null;
        void Fail(string key, string message) => errors[key] = [message];

        foreach (var key in AllFilters.Where(k => Request.Query.ContainsKey(k) && !supported.Contains(k)))
            Fail(key, $"The {key} filter is not supported on this route.");

        long? Id(string key)
        {
            if (Value(key) is not { } v) return null;
            if (long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return id;
            Fail(key, $"The {key} field must be an integer.");
            return null;
        }
        DateOnly? Date(string key)
        {
            if (Value(key) is not { } v) return null;
            if (DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
            Fail(key, $"The {key} field must match the format Y-m-d.");
            return null;
        }

        var status = Value(Status);
        if (status?.Length > 50)
            Fail(Status, "The status field must not be greater than 50 characters.");
        DateTime? updatedSince = null;
        if (Value(UpdatedSince) is { } since)
        {
            if (DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                updatedSince = t;
            else
                Fail(UpdatedSince, "The updated_since field must be a valid date.");
        }
        var filters = new Filters(Id(CustomerId), Id(SupplierId), status, Date(From), Date(To), updatedSince);
        if (filters is { From: { } from, To: { } to } && to < from)
            Fail(To, "The to field must be a date after or equal to from.");

        invalid = errors.Count > 0 ? LaravelResponse.ValidationError(errors) : null;
        return invalid is null ? filters : null;
    }

    private async Task<IActionResult> One<T>(string ability, string type, IQueryable<T> query, Func<T, int?> creator,
        Func<T, Dictionary<string, object?>, Task>? extend = null) where T : class
    {
        // Scope first: a client without it learns nothing about ids.
        if (!context.TokenCan(ability))
            return LaravelResponse.Forbidden();
        if (await query.AsNoTracking().SingleOrDefaultAsync() is not { } entity)
            return NotFound();
        if (!await bouncer.CanAsync(ability, new BouncerModel(type, IdOf(entity), creator(entity))))
            return LaravelResponse.Forbidden();
        var row = Row(entity);
        if (extend is not null)
            await extend(entity, row);
        return Ok(new Dictionary<string, object?> { ["data"] = row });
    }

    private async Task<IActionResult> Mails(string ability, string type, string kind, long id, Task<bool> exists)
    {
        if (!context.TokenCan(ability))
            return LaravelResponse.Forbidden();
        if (!await exists)
            return NotFound();
        if (!await bouncer.CanAsync(ability, new BouncerModel(type, id)))
            return LaravelResponse.Forbidden();
        var key = id.ToString();
        var logs = await db.EmailLogs.AsNoTracking().Where(l => l.MailableType == kind && l.MailableId == key).OrderBy(l => l.Id).ToListAsync();
        return Ok(new Dictionary<string, object?> { ["data"] = Rows(logs) });
    }

    private new IActionResult NotFound() => LaravelResponse.Message(StatusCodes.Status404NotFound, "Not found.");

    private static long IdOf(object entity) => Convert.ToInt64(entity.GetType().GetProperty("Id")!.GetValue(entity));

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new LaravelDateTimeConverter() },
    };

    /// Columns that grant access on their own (public links, mail tracking, the customer
    /// portal's credentials and social logins, payment gateway settings) never leave the server.
    private static readonly HashSet<string> Secret =
        ["unique_hash", "token", "password", "remember_token", "facebook_id", "google_id", "github_id", "settings"];

    /// A row as its snake_case columns, minus the secret ones.
    internal static Dictionary<string, object?> Row<T>(T entity)
        => JsonSerializer.SerializeToElement(entity, Json).EnumerateObject()
            .Where(p => !Secret.Contains(p.Name))
            .ToDictionary(p => p.Name, p => (object?)p.Value);

    internal static List<Dictionary<string, object?>> Rows<T>(IEnumerable<T> entities) => entities.Select(Row).ToList();

    /// The record's custom field answers by slug (null when unanswered), definitions in order.
    internal static async Task<Dictionary<string, object?>> CustomFieldValuesAsync(ApplicationDbContext db, int company, string model, long id)
        => (await Domain.CustomFields.LoadAsync(db, company, model, id)).ToDictionary(a => a.Field.Slug, a => (object?)a.Value);
}

file static class QueryableExtensions
{
    public static IQueryable<T> When<T>(this IQueryable<T> query, bool condition, System.Linq.Expressions.Expression<Func<T, bool>> predicate)
        => condition ? query.Where(predicate) : query;
}
