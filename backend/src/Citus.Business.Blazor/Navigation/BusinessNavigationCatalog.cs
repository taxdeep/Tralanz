using Citus.Ui.Shared.Icons;
using Citus.Ui.Shared.Navigation;

namespace Citus.Business.Blazor.Navigation;

/// <summary>
/// Single source of truth for the business shell's navigation: sidebar rows
/// (modules), their flyouts and the secondary navigation bar are all rendered
/// from this list. Structure and rationale: TRALANZ_SECONDARY_NAVIGATION_DESIGN.md.
///
/// Rules:
/// - Every routable page belongs to exactly one item (or is explicitly
///   module-less); BusinessNavigationCatalogTests enforces this over all
///   @page routes, so a new page must be placed here.
/// - Routes are never renamed here: an item's Href is the existing list
///   route, and detail / alias routes outside that prefix go in AlsoMatches.
/// - Module keys are stable and must match ModuleManifestVocabulary.NavSections.
/// </summary>
public static class BusinessNavigationCatalog
{
    public static IReadOnlyList<NavModule> Modules { get; } =
    [
        new NavModule
        {
            Key = "dashboard",
            Title = "Dashboard",
            Icon = IconName.LayoutDashboard,
            Items = [new NavMenuItem { Title = "Dashboard", Href = "dashboard" }]
        },
        new NavModule
        {
            Key = "sales",
            Title = "Sales",
            Icon = IconName.FileInvoice,
            Items =
            [
                new NavMenuItem { Title = "Overview", Href = "sales-overview" },
                new NavMenuItem { Title = "Customers", Href = "customers" },
                new NavMenuItem { Title = "Quotes", Href = "quotes" },
                new NavMenuItem { Title = "Sales Orders", Href = "sales-orders" },
                new NavMenuItem { Title = "Invoices", Href = "invoices", AlsoMatches = ["documents/invoice"] },
                new NavMenuItem
                {
                    Title = "Receive Payment",
                    Href = "receive-payment",
                    AlsoMatches = ["documents/receive_payment", "documents/credit_application"]
                },
                new NavMenuItem { Title = "Sales Receipts", Href = "sales-receipts" },
                new NavMenuItem { Title = "Credit Memos", Href = "credit-memos", AlsoMatches = ["documents/credit_note"] },
                new NavMenuItem { Title = "Refund Receipts", Href = "refund-receipts" }
            ]
        },
        new NavModule
        {
            Key = "purchases",
            Title = "Purchases",
            Icon = IconName.Receipt,
            Items =
            [
                new NavMenuItem { Title = "Overview", Href = "expense-overview" },
                new NavMenuItem { Title = "Vendors", Href = "vendors" },
                new NavMenuItem { Title = "Purchase Orders", Href = "purchase-orders" },
                new NavMenuItem { Title = "Bills", Href = "bills", AlsoMatches = ["documents/bill"] },
                new NavMenuItem
                {
                    Title = "Pay Bills",
                    Href = "pay-bills",
                    AlsoMatches = ["documents/pay_bill", "documents/vendor_credit_application"]
                },
                new NavMenuItem { Title = "Expenses", Href = "expenses" },
                new NavMenuItem { Title = "Vendor Credits", Href = "vendor-credits", AlsoMatches = ["documents/vendor_credit"] }
            ]
        },
        new NavModule
        {
            Key = "banking",
            Title = "Banking",
            Icon = IconName.BuildingBank,
            Items =
            [
                new NavMenuItem { Title = "Bank Register", Href = "banking/register" },
                new NavMenuItem { Title = "Bank Deposits", Href = "bank-deposits" },
                new NavMenuItem { Title = "Account Transfers", Href = "bank-transfers" },
                new NavMenuItem
                {
                    Title = "Reconciliation",
                    Href = "reconciliation",
                    AlsoMatches = ["banking/register/*/reconcile", "banking/reconciliation"]
                }
            ]
        },
        new NavModule
        {
            Key = "accounting",
            Title = "Accounting",
            Icon = IconName.Book,
            Items =
            [
                new NavMenuItem { Title = "Chart of Accounts", Href = "chart-of-accounts", Group = "books" },
                new NavMenuItem
                {
                    Title = "Journal Entries",
                    Href = "journal-entry",
                    AlsoMatches = ["documents/manual_journal"],
                    Group = "books"
                },
                new NavMenuItem
                {
                    Title = "Tax Returns",
                    Href = "tax-returns",
                    AlsoMatches = ["tax-return", "settings/tax-return"],
                    Group = "tax"
                },
                new NavMenuItem { Title = "Accounting Periods", Href = "settings/accounting-periods", Group = "close" },
                new NavMenuItem { Title = "Year-end Close", Href = "settings/year-end-pre-close", Group = "close" }
            ]
        },
        new NavModule
        {
            Key = "reports",
            Title = "Reports",
            Icon = IconName.ReportAnalytics,
            Items = [new NavMenuItem { Title = "Reports", Href = "reports" }]
        },
        new NavModule
        {
            Key = "inventory",
            Title = "Products & Inventory",
            Icon = IconName.BuildingStore,
            Items =
            [
                new NavMenuItem { Title = "Products & Services", Href = "items", Group = "master" },
                new NavMenuItem
                {
                    Title = "Warehouses",
                    Href = "company/warehouses",
                    AlsoMatches = ["company/inventory/activate"],
                    Group = "master"
                },
                new NavMenuItem { Title = "COGS Postings", Href = "company/inventory/cogs-postings", Group = "controls" },
                new NavMenuItem { Title = "Drop-ship Clearing", Href = "company/inventory/drop-ship-clearing", Group = "controls" }
                // "Inventory Setup" intentionally not surfaced: /company/warehouses
                // exposes a Setup button once the module is active, and the
                // activation wizard is gated by
                // FeatureFlags.InventoryActivationEntryEnabled (commit b827c5d).
            ]
        },
        new NavModule
        {
            // Per-company opt-in module: hidden entirely unless "task" is enabled.
            Key = "tasks",
            Title = "Tasks",
            Icon = IconName.Activity,
            ModuleKey = "task",
            Items =
            [
                new NavMenuItem { Title = "Tasks", Href = "tasks", ModuleKey = "task" },
                new NavMenuItem { Title = "Margin Report", Href = "tasks/reports/margin", ModuleKey = "task" }
            ]
        },
        new NavModule
        {
            // Company's own settings domains (profile, currencies, tax rates,
            // numbering, templates ...) live as cards on /settings and resolve
            // to "Company" through the "settings" prefix.
            Key = "settings",
            Title = "Settings",
            Icon = IconName.Settings,
            Items =
            [
                new NavMenuItem { Title = "Company", Href = "settings" },
                new NavMenuItem { Title = "Users & Permissions", Href = "settings/permissions" },
                new NavMenuItem { Title = "Modules", Href = "settings/modules" },
                new NavMenuItem { Title = "Custom Fields", Href = "settings/custom-fields" },
                new NavMenuItem { Title = "Imports", Href = "settings/imports" },
                new NavMenuItem { Title = "API Keys", Href = "settings/api-keys" },
                new NavMenuItem { Title = "Webhooks", Href = "settings/webhooks" },
                new NavMenuItem { Title = "Background Jobs", Href = "settings/jobs" },
                new NavMenuItem { Title = "Audit Logs", Href = "settings/audit-logs" }
                // /session diagnostics stays reachable from the user menu only.
            ]
        }
    ];
}
