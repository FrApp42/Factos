using Factos.Data;
using Factos.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.Resources;

/// Ports of the Contacts domain's JsonResource classes, same rules as AccountResources.
public class ContactResources(ApplicationDbContext db, AccountResources accounts)
{
    /// CustomerStatementQuery::hydrateAccountSummaries(): what the customer owes on
    /// non-draft invoices, minus the unallocated part of their payments.
    public async Task<Dictionary<long, Summary>> SummariesAsync(IReadOnlyCollection<long> customerIds)
    {
        var ids = customerIds.Select(id => (long?)id).ToList();
        var invoices = await db.Invoices
            .Where(i => ids.Contains(i.CustomerId) && i.Type == "INVOICE" && i.Status != "DRAFT")
            .GroupBy(i => i.CustomerId!.Value)
            .Select(g => new { g.Key, Due = g.Sum(i => i.DueAmount), BaseDue = g.Sum(i => i.BaseDueAmount ?? 0) })
            .ToDictionaryAsync(x => x.Key);
        var payments = await db.Payments
            .Where(p => ids.Contains(p.CustomerId))
            .Select(p => new
            {
                p.CustomerId,
                p.Amount,
                BaseAmount = p.BaseAmount ?? 0,
                Allocated = db.PaymentAllocations.Where(a => a.PaymentId == p.Id).Sum(a => (long?)a.Amount) ?? 0,
                BaseAllocated = db.PaymentAllocations.Where(a => a.PaymentId == p.Id).Sum(a => (long?)a.BaseAmount) ?? 0,
            })
            .GroupBy(p => p.CustomerId!.Value)
            .Select(g => new
            {
                g.Key,
                Amount = g.Sum(p => p.Amount), BaseAmount = g.Sum(p => p.BaseAmount),
                Allocated = g.Sum(p => p.Allocated), BaseAllocated = g.Sum(p => p.BaseAllocated),
            })
            .ToDictionaryAsync(x => x.Key);

        return customerIds.ToDictionary(id => id, id =>
        {
            var invoice = invoices.GetValueOrDefault(id);
            var payment = payments.GetValueOrDefault(id);
            var due = invoice?.Due ?? 0;
            var baseDue = invoice?.BaseDue ?? 0;
            var credit = Math.Max(0, (payment?.Amount ?? 0) - (payment?.Allocated ?? 0));
            var baseCredit = Math.Max(0, (payment?.BaseAmount ?? 0) - (payment?.BaseAllocated ?? 0));
            return new Summary(due, baseDue, credit, baseCredit);
        });
    }

    public record Summary(long InvoiceDue, long BaseInvoiceDue, long Credit, long BaseCredit);

    // CustomerResource
    public async Task<Dictionary<string, object?>> CustomerAsync(Customer customer, Summary summary)
    {
        // ponytail: `reminders_paused` (no column before invoice reminders) and `fields` (custom
        // fields API) wait for their domains; `avatar` lives in media, not modelled.
        var format = await db.CompanySettings
            .Where(s => s.CompanyId == customer.CompanyId && s.Option == "carbon_date_format")
            .Select(s => s.Value)
            .FirstOrDefaultAsync() ?? "";
        var json = new Dictionary<string, object?>
        {
            ["id"] = customer.Id,
            ["name"] = customer.Name,
            ["email"] = customer.Email,
            ["phone"] = customer.Phone,
            ["contact_name"] = customer.ContactName,
            ["company_name"] = customer.CompanyName,
            ["website"] = customer.Website,
            ["enable_portal"] = customer.EnablePortal,
            ["reminders_paused"] = false,
            ["password_added"] = !string.IsNullOrEmpty(customer.Password),
            ["currency_id"] = customer.CurrencyId,
            ["company_id"] = customer.CompanyId,
            ["facebook_id"] = customer.FacebookId,
            ["google_id"] = customer.GoogleId,
            ["github_id"] = customer.GithubId,
            ["created_at"] = customer.CreatedAt,
            ["formatted_created_at"] = PhpDate.Format(customer.CreatedAt ?? Timestamp.Now(), format),
            ["updated_at"] = customer.UpdatedAt,
            ["avatar"] = 0,
            ["due_amount"] = summary.InvoiceDue,
            ["base_due_amount"] = summary.BaseInvoiceDue,
            ["invoice_due_amount"] = summary.InvoiceDue,
            ["base_invoice_due_amount"] = summary.BaseInvoiceDue,
            ["available_credit"] = summary.Credit,
            ["base_available_credit"] = summary.BaseCredit,
            ["account_balance"] = summary.InvoiceDue - summary.Credit,
            ["base_account_balance"] = summary.BaseInvoiceDue - summary.BaseCredit,
            ["prefix"] = customer.Prefix,
            ["tax_id"] = customer.TaxId,
        };

        foreach (var type in new[] { "billing", "shipping" })
            if (await db.Addresses.Where(a => a.CustomerId == customer.Id && a.Type == type).OrderBy(a => a.Id).FirstOrDefaultAsync() is { } address)
                json[type] = await accounts.AddressAsync(address);
        if (customer.CompanyId is { } companyId && await db.Companies.FindAsync(companyId) is { } company)
            json["company"] = await accounts.CompanyAsync(company);
        if (customer.CurrencyId is { } currencyId && await db.Currencies.FindAsync(currencyId) is { } currency)
            json["currency"] = AccountResources.Currency(currency);
        return json;
    }
}
