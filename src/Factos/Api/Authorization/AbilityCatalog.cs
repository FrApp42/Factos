using System.Text.Json;

namespace Factos.Api.Authorization;

/// InvoiceShelf's config/abilities.php as ModuleAwareAbilityCatalog::all() serves it
/// (optional keys filled in, no modules): Data/Seed/abilities.json, extracted from upstream.
public static class AbilityCatalog
{
    public static readonly JsonElement All = Load();

    /// Every `ability` key of the catalog.
    public static readonly HashSet<string> Names =
        All.EnumerateArray().Select(e => e.GetProperty("ability").GetString()!).ToHashSet();

    /// Every entry as (ability, morph alias of its model or null), in catalog order.
    public static readonly List<(string Ability, string? EntityType)> Entries = All.EnumerateArray()
        .Select(e => (e.GetProperty("ability").GetString()!,
            e.GetProperty("model").GetString() is { } model ? MorphAliases[model] : null))
        .ToList();

    /// ModelIdentityMap's aliases for the catalog's models: Bouncer stores getMorphClass().
    private static Dictionary<string, string> MorphAliases => new()
    {
        [@"App\Domains\Catalog\Models\Item"] = "item",
        [@"App\Domains\Contacts\Models\Customer"] = "customer",
        [@"App\Domains\Metadata\Models\CustomField"] = "custom_field",
        [@"App\Domains\Metadata\Models\Note"] = "note",
        [@"App\Domains\Money\Models\ExchangeRateProvider"] = "exchange_rate_provider",
        [@"App\Domains\Purchases\Models\Bill"] = "bill",
        [@"App\Domains\Purchases\Models\Expense"] = "expense",
        [@"App\Domains\Purchases\Models\RecurringCost"] = "recurring_cost",
        [@"App\Domains\Purchases\Models\Supplier"] = "supplier",
        [@"App\Domains\Purchases\Models\SupplierCredit"] = "supplier_credit",
        [@"App\Domains\Purchases\Models\SupplierPayment"] = "supplier_payment",
        [@"App\Domains\Purchases\Models\SupplierRefund"] = "supplier_refund",
        [@"App\Domains\Receivables\Models\Payment"] = "customer_payment",
        [@"App\Domains\Sales\Models\Estimate"] = "estimate",
        [@"App\Domains\Sales\Models\Invoice"] = "invoice",
        [@"App\Domains\Sales\Models\RecurringInvoice"] = "recurring_invoice",
        [@"App\Domains\Taxation\Models\TaxType"] = "tax_type",
    };

    private static JsonElement Load()
    {
        using var stream = typeof(AbilityCatalog).Assembly.GetManifestResourceStream("Factos.Data.Seed.abilities.json")!;
        return JsonDocument.Parse(stream).RootElement.Clone();
    }
}
