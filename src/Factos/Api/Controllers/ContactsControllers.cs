using System.Globalization;
using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Api.Resources;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using static Factos.Api.LaravelInput;

namespace Factos.Api.Controllers;

/// Contacts CountriesController (public) and Money CurrenciesController (company).
[ApiController]
[EnableRateLimiting(RateLimits.Api)]
public class CountriesController(ApplicationDbContext db) : ControllerBase
{
    [HttpGet("api/v1/countries")]
    public async Task<IActionResult> Index()
        => Ok(new Dictionary<string, object?>
        {
            ["data"] = (await db.Countries.OrderBy(c => c.Id).ToListAsync()).Select(AccountResources.Country).ToList(),
        });
}

public class CurrenciesController(ApplicationDbContext db) : CompanyApiController
{
    /// Currency::COMMON_CURRENCY_CODES, listed first in this order.
    private static readonly string[] Common = ["USD", "EUR", "GBP", "JPY", "CAD", "AUD", "CHF", "CNY", "INR", "BRL"];

    /// CurrencyService::getAllWithCommonFirst(): the common codes, then the rest by
    /// lower-cased name.
    [HttpGet("api/v1/currencies")]
    public async Task<IActionResult> Index()
    {
        var currencies = await db.Currencies.OrderBy(c => c.Id).ToListAsync();
        var ordered = currencies.Where(c => Common.Contains(c.Code)).OrderBy(c => Array.IndexOf(Common, c.Code))
            .Concat(currencies.Where(c => !Common.Contains(c.Code)).OrderBy(c => c.Name.ToLowerInvariant(), StringComparer.Ordinal));
        return Ok(new Dictionary<string, object?> { ["data"] = ordered.Select(AccountResources.Currency).ToList() });
    }
}

/// Contacts CustomersController + CustomerService. CustomerPolicy asks Bouncer only
/// (view-/create-/edit-/delete-customer), plus membership of the customer's company.
public class CustomersController(
    ApplicationDbContext db, CompanyContext context, Bouncer bouncer, ContactResources resources) : CompanyApiController
{
    private const string CustomerModel = @"App\Domains\Contacts\Models\Customer";
    private static readonly string[] AddressFields =
        ["name", "address_street_1", "address_street_2", "city", "state", "country_id", "zip", "phone", "fax"];

    [HttpGet("api/v1/customers")]
    public async Task<IActionResult> Index()
    {
        if (!await bouncer.AllowsAsync("viewAny", Model(), () => bouncer.CanAsync("view-customer", Model())))
            return LaravelResponse.Forbidden();

        var company = InCompany();
        var query = company;
        string? Filled(string key) => Request.Query[key].ToString() is { Length: > 0 } v && v != "0" ? v : null;
        if (Filled("search") is { } search)
            foreach (var term in search.Split(' '))
            {
                var needle = $"%{term}%";
                query = query.Where(c => EF.Functions.Like(c.Name, needle) || EF.Functions.Like(c.Email!, needle) || EF.Functions.Like(c.Phone!, needle));
            }
        if (Filled("contact_name") is { } contact)
            query = query.Where(c => EF.Functions.Like(c.ContactName!, $"%{contact}%"));
        if (Filled("display_name") is { } display)
            query = query.Where(c => EF.Functions.Like(c.Name, $"%{display}%"));
        // Upstream's whereCustomer() is an orWhere() that escapes the company filter and
        // returns another company's customer; here it only widens within the company.
        if (Filled("customer_id") is { } customerId)
        {
            var id = long.TryParse(customerId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
            var filtered = query;
            query = company.Where(c => filtered.Any(f => f.Id == c.Id) || c.Id == id);
        }
        if (Filled("phone") is { } phone)
            query = query.Where(c => EF.Functions.Like(c.Phone!, $"%{phone}%"));

        // SafeOrderBy: the field (or `name`), `asc` or else `desc`.
        string? field = Filled("orderByField"), direction = Filled("orderBy");
        query = (field is null && direction is null
            ? null
            : OrderByColumn(query, db, field ?? "name", !string.Equals(direction ?? "asc", "asc", StringComparison.OrdinalIgnoreCase)))
            ?? query.OrderBy(c => c.Id);

        var total = new Dictionary<string, object?> { ["customer_total_count"] = await company.CountAsync() };
        var limit = Request.Query["limit"].ToString();
        if (limit == "all")
        {
            var all = await query.ToListAsync();
            var summaries = await resources.SummariesAsync(all.Select(c => c.Id).ToList());
            var data = new List<Dictionary<string, object?>>();
            foreach (var customer in all)
                data.Add(await resources.CustomerAsync(customer, summaries[customer.Id]));
            return Ok(new Dictionary<string, object?> { ["data"] = data, ["meta"] = total });
        }
        var perPage = Request.Query.ContainsKey("limit") ? (int.TryParse(limit, out var l) ? l : 0) : 10;
        return Ok(await LaravelResponse.PaginateAsync(query, Request, Render, perPage, total));
    }

    [HttpPost("api/v1/customers")]
    public async Task<IActionResult> Store([FromBody] JsonElement body)
    {
        if (await ValidateAsync(body, null) is { } invalid)
            return invalid;
        if (!await bouncer.AllowsAsync("create", Model(), () => bouncer.CanAsync("create-customer", Model())))
            return LaravelResponse.Forbidden();

        var now = Timestamp.Now();
        var customer = new Customer { CreatorId = context.User.Id, CompanyId = context.CompanyId, CreatedAt = now };
        await using var tx = await db.Database.BeginTransactionAsync();
        await WriteAsync(customer, body);
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        await ReplaceAddressesAsync(customer.Id, body);
        await tx.CommitAsync();

        // Read back with findOrFail(): not a fresh model, so 200 rather than 201.
        return Ok(new Dictionary<string, object?> { ["data"] = await Render(customer) });
    }

    [HttpGet("api/v1/customers/{id}")]
    public async Task<IActionResult> Show(string id)
    {
        if (await Find(id) is not { } customer)
            return LaravelResponse.ModelNotFound(CustomerModel, id);
        if (!await bouncer.AllowsAsync("view", Model(customer), () => May("view-customer", customer)))
            return LaravelResponse.Forbidden();
        return Ok(new Dictionary<string, object?> { ["data"] = await Render(customer) });
    }

    [HttpPut("api/v1/customers/{id}")]
    [HttpPatch("api/v1/customers/{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] JsonElement body)
    {
        if (await Find(id) is not { } customer)
            return LaravelResponse.ModelNotFound(CustomerModel, id);
        if (await ValidateAsync(body, customer) is { } invalid)
            return invalid;
        if (!await bouncer.AllowsAsync("update", Model(customer), () => May("edit-customer", customer)))
            return LaravelResponse.Forbidden();

        // The currency of a customer with documents is fixed. Upstream compares strictly
        // (`"1"` differs from 1); compared here as numbers.
        var currency = CurrencyId(body);
        if (customer.CurrencyId != currency && (await db.Estimates.AnyAsync(e => e.CustomerId == customer.Id)
            || await db.Invoices.AnyAsync(i => i.CustomerId == customer.Id) || await db.Payments.AnyAsync(p => p.CustomerId == customer.Id)
            || await db.RecurringInvoices.AnyAsync(r => r.CustomerId == customer.Id)))
            return new LaravelValidator().Add("currency_id", "you_cannot_edit_currency").Result();

        await using var tx = await db.Database.BeginTransactionAsync();
        await WriteAsync(customer, body);
        await db.SaveChangesAsync();
        await db.Addresses.Where(a => a.CustomerId == customer.Id).ExecuteDeleteAsync();
        await ReplaceAddressesAsync(customer.Id, body);
        await tx.CommitAsync();

        return Ok(new Dictionary<string, object?> { ["data"] = await Render(customer) });
    }

    /// Ids of other companies pass validation (exists:customers,id) and are skipped.
    [HttpPost("api/v1/customers/delete")]
    public async Task<IActionResult> Delete([FromBody] JsonElement body)
    {
        var validator = new LaravelValidator();
        var submitted = Has(body, "ids") ? body.GetProperty("ids") : default;
        if (!Has(body, "ids") || IsEmpty(submitted))
            return validator.Required("ids", null).Result();
        var wanted = new List<long>();
        foreach (var (key, value) in submitted.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? Entries(submitted).ToList() : [("0", submitted)])
        {
            if (IsEmpty(value))
                validator.Required($"ids.{key}", null);
            else if (long.TryParse(PhpString(value), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && await db.Customers.AnyAsync(c => c.Id == id))
                wanted.Add(id);
            else
                validator.Add($"ids.{key}", $"The selected ids.{key} is invalid.");
        }
        if (validator.Failed)
            return validator.Result();
        if (!await bouncer.AllowsAsync("delete multiple customers", null, () => bouncer.CanAsync("delete-customer", Model())))
            return LaravelResponse.Forbidden();

        var targets = await InCompany().Where(c => wanted.Contains(c.Id)).Select(c => c.Id).ToListAsync();
        if (targets.Count > 0)
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            // EloquentCustomerDataPurger: the customer's documents, payments and expenses go too.
            await Purge.DeleteAsync(db, (table, column) => table.ClrType == typeof(Customer)
                ? $"{column(table.FindPrimaryKey()!.Properties[0])} IN ({string.Join(",", targets)})"
                : null);
            foreach (var id in targets)
            {
                await CustomFields.DeleteAsync(db, "Customer", id);
                var option = DocumentMailer.CustomerOption(id);
                await db.CompanySettings.Where(s => s.Option == option).ExecuteDeleteAsync();
            }
            await tx.CommitAsync();
        }
        return Ok(new Dictionary<string, object?> { ["success"] = true });
    }

    private IQueryable<Customer> InCompany()
    {
        var companyId = context.CompanyId;
        return db.Customers.Where(c => c.CompanyId == companyId);
    }

    /// Implicit route binding: any customer, whatever its company (the policy decides).
    private async Task<Customer?> Find(string id)
        => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key) ? await db.Customers.FindAsync(key) : null;

    private static BouncerModel Model(Customer? customer = null) => new("customer", customer?.Id);

    /// CustomerPolicy: Bouncer's ability on this customer, and the user belongs to its company.
    private async Task<bool> May(string ability, Customer customer)
        => await bouncer.CanAsync(ability, Model(customer))
           && customer.CompanyId is { } companyId && (await context.UserCompanyIdsAsync(context.User.Id)).Contains(companyId);

    private async Task<Dictionary<string, object?>> Render(Customer customer)
        => await resources.CustomerAsync(customer, (await resources.SummariesAsync([customer.Id]))[customer.Id]);

    /// customerAttributes(): the validated fields present in the request.
    private async Task WriteAsync(Customer customer, JsonElement body)
    {
        customer.Name = Text(body, "name")!;
        if (Has(body, "email")) customer.Email = Text(body, "email");
        if (Has(body, "phone")) customer.Phone = Text(body, "phone");
        if (Has(body, "company_name")) customer.CompanyName = Text(body, "company_name");
        if (Has(body, "contact_name")) customer.ContactName = Text(body, "contact_name");
        if (Has(body, "website")) customer.Website = Text(body, "website");
        if (Has(body, "prefix")) customer.Prefix = Text(body, "prefix");
        if (Has(body, "tax_id")) customer.TaxId = Text(body, "tax_id");
        if (Has(body, "enable_portal")) customer.EnablePortal = Boolean(body.GetProperty("enable_portal"))!.Value;
        if (Has(body, "currency_id")) customer.CurrencyId = CurrencyId(body);
        // The mutator ignores an empty password; bcrypt, as upstream stores it.
        if (Text(body, "password") is { } password)
            customer.Password = BCrypt.Net.BCrypt.HashPassword(password, 12);
        customer.UpdatedAt = Timestamp.Now();
        await Task.CompletedTask;
    }

    /// A currency that does not exist would break the foreign key (500 upstream): null instead.
    private int? CurrencyId(JsonElement body)
        => int.TryParse(Text(body, "currency_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
           && db.Currencies.Any(c => c.Id == id) ? id : null;

    /// replaceAddresses(): a block with at least one value becomes an address of its type.
    /// Only the address fields are written (upstream passes the raw block to create()).
    private async Task ReplaceAddressesAsync(long customerId, JsonElement body)
    {
        var now = Timestamp.Now();
        foreach (var type in new[] { "shipping", "billing" })
        {
            if (!Has(body, type) || body.GetProperty(type) is not { ValueKind: JsonValueKind.Object or JsonValueKind.Array } block
                || !Entries(block).Any(e => e.Value.ValueKind != JsonValueKind.Null))
                continue;
            var countryId = int.TryParse(Text(block, "country_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var cid)
                && await db.Countries.AnyAsync(c => c.Id == cid) ? cid : (int?)null;
            db.Addresses.Add(new Address
            {
                CustomerId = customerId,
                Type = type,
                Name = Text(block, "name"),
                AddressStreet1 = Text(block, "address_street_1"),
                AddressStreet2 = Text(block, "address_street_2"),
                City = Text(block, "city"),
                State = Text(block, "state"),
                CountryId = countryId,
                Zip = Text(block, "zip"),
                Phone = Text(block, "phone"),
                Fax = Text(block, "fax"),
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        await db.SaveChangesAsync();
    }

    /// CustomerRequest.
    private async Task<IActionResult?> ValidateAsync(JsonElement body, Customer? customer)
    {
        var validator = new LaravelValidator().Required("name", Text(body, "name"));

        var email = Text(body, "email");
        validator.IdnEmail("email", email);
        if (email is not null)
        {
            var companyId = context.CompanyId;
            long? ignored = customer is not null && HttpMethods.IsPut(Request.Method) ? customer.Id : null;
            validator.Unique("email", await db.Customers.AnyAsync(c => c.Email == email && c.CompanyId == companyId && c.Id != ignored));
        }

        foreach (var field in new[] { "enable_portal", "reminders_paused" })
            if (Has(body, field) && Boolean(body.GetProperty(field)) is null)
                validator.Add(field, $"The {field.Replace('_', ' ')} field must be true or false.");

        return validator.Failed ? validator.Result() : null;
    }
}
