using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace Factos.Components.Pages.Admin;

public sealed partial class CreditNotesList(AppDbFactory dbs, CurrentCompany current, CreditNotes credits, NavigationManager navigation)
{
    private record Row(Invoice Invoice, string Customer, Currency? Currency);

    private List<Row>? rows;
    private List<Row>? creditableRows;
    private bool creating;
    private int invoiceId;

    private CurrentCompany Current => current;

    protected override async Task OnInitializedAsync()
    {
        await current.EnsureLoadedAsync();
        await Load();
    }

    private async Task ToggleCreate()
    {
        creating = !creating;
        invoiceId = 0;
        if (creating)
        {
            creditableRows = null;
            await LoadCreditables();
        }
    }

    private async Task LoadCreditables()
    {
        List<Invoice> invoices = await credits.CreditableAsync(current.Id);
        await using ApplicationDbContext db = dbs.Create();
        creditableRows = await ToRowsAsync(db, invoices);
    }

    /// The credit note form is on the invoice's own page (CreditNotePanel).
    private void Continue() => navigation.NavigateTo($"admin/invoices/{invoiceId}/view?credit=true");

    private async Task Load()
    {
        await using ApplicationDbContext db = dbs.Create();
        List<Invoice> invoices = await db.Invoices
            .Where(i => i.CompanyId == current.Id && i.Type == CreditNotes.Type)
            .OrderByDescending(i => i.InvoiceDate)
            .ThenByDescending(i => i.Id)
            .ToListAsync();
        rows = await ToRowsAsync(db, invoices);
    }

    private async Task<List<Row>> ToRowsAsync(ApplicationDbContext db, List<Invoice> invoices)
    {
        Dictionary<long, string> customers = await db.Customers
            .Where(c => c.CompanyId == current.Id)
            .ToDictionaryAsync(c => c.Id, c => c.Name);
        Dictionary<int, Currency> currencies = await db.Currencies.ToDictionaryAsync(c => c.Id);
        return invoices.Select(i => new Row(i,
            i.CustomerId is { } c ? customers.GetValueOrDefault(c, "") : "",
            i.CurrencyId is { } cur ? currencies.GetValueOrDefault(cur) : current.Currency)).ToList();
    }
}
