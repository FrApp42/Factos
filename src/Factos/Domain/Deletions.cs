using Factos.Data;
using Microsoft.EntityFrameworkCore;

namespace Factos.Domain;

/// Deleting a customer, a supplier, an item or an expense, shared by the UI and /api/v2.
public static class Deletions
{
    /// False (nothing deleted) while the customer has invoices, estimates or payments.
    public static async Task<bool> DeleteCustomerAsync(ApplicationDbContext db, int companyId, long id)
    {
        if (await db.Invoices.AnyAsync(i => i.CustomerId == id) || await db.Estimates.AnyAsync(e => e.CustomerId == id)
            || await db.Payments.AnyAsync(p => p.CustomerId == id))
            return false;
        // Joins the caller's transaction when there is one (/api/v2 writes run in their own).
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        if (!await db.Customers.AnyAsync(c => c.Id == id && c.CompanyId == companyId))
            return true;
        await db.Addresses.Where(a => a.CustomerId == id).ExecuteDeleteAsync();
        var mailOption = DocumentMailer.CustomerOption(id);
        await db.CompanySettings.Where(s => s.CompanyId == companyId && s.Option == mailOption).ExecuteDeleteAsync();
        await db.Customers.Where(c => c.Id == id && c.CompanyId == companyId).ExecuteDeleteAsync();
        await CustomFields.DeleteAsync(db, "Customer", id);
        if (tx is not null)
            await tx.CommitAsync();
        return true;
    }

    /// False (nothing deleted) while the supplier has purchases or expenses. The schema has no
    /// foreign key on `supplier_id`: these checks are the only protection.
    public static async Task<bool> DeleteSupplierAsync(ApplicationDbContext db, int companyId, long id)
    {
        if (await db.Bills.AnyAsync(b => b.SupplierId == id) || await db.SupplierCredits.AnyAsync(c => c.SupplierId == id)
            || await db.SupplierPayments.AnyAsync(p => p.SupplierId == id) || await db.SupplierRefunds.AnyAsync(r => r.SupplierId == id)
            || await db.Expenses.AnyAsync(e => e.SupplierId == id))
            return false;
        await db.Suppliers.Where(s => s.Id == id && s.CompanyId == companyId).ExecuteDeleteAsync();
        return true;
    }

    public static async Task DeleteItemAsync(ApplicationDbContext db, int companyId, int id)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        if (!await db.Items.AnyAsync(i => i.Id == id && i.CompanyId == companyId))
            return;
        // Document lines keep their own copy of name and price; they only lose the link.
        await db.InvoiceItems.Where(x => x.ItemId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ItemId, (int?)null));
        await db.EstimateItems.Where(x => x.ItemId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ItemId, (int?)null));
        await db.Taxes.Where(t => t.ItemId == id).ExecuteDeleteAsync();
        await db.Items.Where(i => i.Id == id && i.CompanyId == companyId).ExecuteDeleteAsync();
        await CustomFields.DeleteAsync(db, "Item", id);
        if (tx is not null)
            await tx.CommitAsync();
    }

    /// Its taxes, custom field answers and attached files go with it.
    public static async Task DeleteExpenseAsync(ApplicationDbContext db, ExpenseFiles files, int companyId, int id)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        if (!await db.Expenses.AnyAsync(e => e.Id == id && e.CompanyId == companyId))
            return;
        await db.Taxes.Where(t => t.ExpenseId == id).ExecuteDeleteAsync();
        await db.Expenses.Where(e => e.Id == id && e.CompanyId == companyId).ExecuteDeleteAsync();
        await CustomFields.DeleteAsync(db, "Expense", id);
        if (tx is not null)
            await tx.CommitAsync();
        // Files last: they cannot be rolled back.
        files.RemoveAll(id);
    }
}
