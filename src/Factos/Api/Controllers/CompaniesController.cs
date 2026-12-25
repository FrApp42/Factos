using System.Globalization;
using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Api.Resources;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Mvc;
using static Factos.Api.LaravelInput;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.Controllers;

/// Domains/Accounts CompaniesController (store, destroy) and CompanyController::updateCompany.
/// CompaniesRequest / CompanyRequest authorize nothing: validation (422) comes before the
/// gate (403).
public class CompaniesController(ApplicationDbContext db, CompanyContext context, Bouncer bouncer, AccountResources resources)
    : CompanyApiController
{
    /// The address columns a request may write: those CompaniesRequest validates. Upstream's
    /// PUT company hands the raw `address` object to updateOrCreate(), so any column
    /// (user_id, customer_id…) could be set; Factos keeps to these.
    private static readonly string[] AddressFields =
        ["name", "address_street_1", "address_street_2", "city", "state", "country_id", "zip", "phone", "fax"];

    [HttpPost("api/v1/companies")]
    public async Task<IActionResult> Store([FromBody] JsonElement body)
    {
        var validator = new LaravelValidator();
        var name = Text(body, "name");
        validator.Required("name", name);
        if (name is not null)
        {
            validator.Unique("name", await db.Companies.AnyAsync(c => c.Name == name));
            if (body.GetProperty("name").ValueKind != JsonValueKind.String)
                validator.Add("name", "The name field must be a string.");
        }
        validator.Required("currency", Text(body, "currency"));
        validator.Required("address.country_id", Text(Address(body), "country_id"));
        if (validator.Failed)
            return validator.Result();

        var owner = await context.IsOwnerAsync(context.User.Id);
        if (!await bouncer.AllowsAsync("create company", null, () => owner))
            return LaravelResponse.Forbidden();

        // (int) cast of the submitted currency, as upstream.
        var currency = decimal.TryParse(Text(body, "currency"), NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? (int)c : 0;
        var company = await Companies.CreateAsync(db, context.User, name!, currency);
        if (Address(body) is { } address && LaravelInput.Entries(address).Any())
            await UpsertAddressAsync(company.Id, address);

        return StatusCode(StatusCodes.Status201Created, new Dictionary<string, object?> { ["data"] = await resources.CompanyAsync(company) });
    }

    /// Posted with the company's exact name as confirmation; owner only.
    [HttpPost("api/v1/companies/delete")]
    public async Task<IActionResult> Destroy([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] JsonElement body)
    {
        var company = await db.Companies.FindAsync(context.CompanyId);
        // Upstream answers 500 when the header names no company (the policy takes a Company).
        if (company is null || !await bouncer.AllowsAsync("delete company", BouncerModel.Of(company), () => company.OwnerId == context.User.Id))
            return LaravelResponse.Forbidden();

        // Strict !==: the stored name, exactly (TrimStrings has already trimmed the input).
        if (company.Name != Text(body, "name") || body.GetProperty("name").ValueKind != JsonValueKind.String)
            return new ObjectResult(new Dictionary<string, object?>
            {
                ["error"] = "company_name_must_match_with_given_name",
                ["message"] = "Company name must match with given name",
            }) { StatusCode = StatusCodes.Status422UnprocessableEntity };

        await Companies.DeleteAsync(db, company.Id);
        return Ok(new Dictionary<string, object?> { ["success"] = true });
    }

    [HttpPut("api/v1/company")]
    public async Task<IActionResult> Update([FromBody] JsonElement body)
    {
        var validator = new LaravelValidator();
        var name = Text(body, "name");
        validator.Required("name", name);
        if (name is not null)
            validator.Unique("name", await db.Companies.AnyAsync(c => c.Name == name && c.Id != context.CompanyId));
        validator.Required("address.country_id", Text(Address(body), "country_id"));
        if (validator.Failed)
            return validator.Result();

        var company = await db.Companies.FindAsync(context.CompanyId);
        if (company is null || !await bouncer.AllowsAsync("manage company", BouncerModel.Of(company), () => company.OwnerId == context.User.Id))
            return LaravelResponse.Forbidden();

        company.Name = name!;
        company.Slug = await Companies.SlugAsync(db, name!, company.Id);
        if (Has(body, "vat_id"))
            company.VatId = Text(body, "vat_id");
        if (Has(body, "tax_id"))
            company.TaxId = Text(body, "tax_id");
        company.UpdatedAt = Timestamp.Now();
        await db.SaveChangesAsync();
        await UpsertAddressAsync(company.Id, Address(body)!.Value);
        // ponytail: `customFields` for companies wait for the custom-fields API.

        return Ok(new Dictionary<string, object?> { ["data"] = await resources.CompanyAsync(company) });
    }

    /// EloquentCompanyAddressWriter::upsert(): the company's address, created if missing,
    /// with the submitted fields only.
    private async Task UpsertAddressAsync(int companyId, JsonElement input)
    {
        var now = Timestamp.Now();
        var address = await db.Addresses.FirstOrDefaultAsync(a => a.CompanyId == companyId);
        if (address is null)
            db.Addresses.Add(address = new Address { CompanyId = companyId, CreatedAt = now });

        foreach (var field in AddressFields.Where(f => Has(input, f)))
        {
            var value = Text(input, field);
            switch (field)
            {
                case "name": address.Name = value; break;
                case "address_street_1": address.AddressStreet1 = value; break;
                case "address_street_2": address.AddressStreet2 = value; break;
                case "city": address.City = value; break;
                case "state": address.State = value; break;
                case "zip": address.Zip = value; break;
                case "phone": address.Phone = value; break;
                case "fax": address.Fax = value; break;
                case "country_id":
                    // A country that does not exist would break the foreign key (500 upstream).
                    address.CountryId = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                                        && await db.Countries.AnyAsync(x => x.Id == id) ? id : null;
                    break;
            }
        }
        address.UpdatedAt = now;
        await db.SaveChangesAsync();
    }

    private static JsonElement? Address(JsonElement body)
        => Has(body, "address") && body.GetProperty("address").ValueKind == JsonValueKind.Object ? body.GetProperty("address") : null;
}
