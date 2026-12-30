using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Icons;
using Citus.Ui.Shared.Navigation;
using Citus.Ui.Shared.Shell;

namespace Citus.Business.Blazor.State;

/// <summary>
/// Categories of shell-state mutations (P1.6). Subscribers can opt in to
/// only the classes of change they render from instead of refreshing on
/// every unrelated mutation. Values are flags so one mutation can belong
/// to more than one category (for example a session swap replaces the
/// active company, the module flags and the visible navigation at once).
/// </summary>
[Flags]
public enum ShellChangeKind
{
    None = 0,
    CompanyChanged = 1 << 0,
    ModuleFlagsChanged = 1 << 1,
    NavChanged = 1 << 2,
    /// <summary>Reserved for theme changes surfaced through the shell state.</summary>
    ThemeChanged = 1 << 3,
    /// <summary>Identity / session-token changes (sign-in, sign-out, display name).</summary>
    SessionChanged = 1 << 4
}

public sealed class BusinessShellState
{
    public BusinessShellState()
    {
        User = BuildSignedOutUser();
        ActiveCompany = BuildSignedOutCompany();
        AvailableCompanies = Array.Empty<BusinessCompanySummary>();
    }

    public BusinessUserSummary User { get; private set; }

    public BusinessCompanySummary ActiveCompany { get; private set; }

    public IReadOnlyList<BusinessCompanySummary> AvailableCompanies { get; private set; }

    public string SessionToken { get; private set; } = string.Empty;

    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(SessionToken);

    public MaintenanceStateSummary MaintenanceState { get; private set; } = new()
    {
        Enabled = false,
        Message = "Platform runtime is accepting interactive changes."
    };

    public bool IsCompanyReadOnly => ActiveCompany.IsReadOnly;

    public bool AreWritesBlocked => MaintenanceState.Enabled || ActiveCompany.IsReadOnly;

    public string WriteBlockMessage =>
        MaintenanceState.Enabled
            ? MaintenanceState.Message
            : ActiveCompany.IsReadOnly
                ? $"Company {ActiveCompany.CompanyName} is {NormalizeStatus(ActiveCompany.Status)} and currently read-only."
                : "Business writes are available.";

    public IReadOnlyDictionary<string, bool> ModuleFlags { get; private set; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>
    /// Raised after any state mutation that affects derived UI surfaces
    /// (BusinessNavMenu, CreateNewButton, etc.). Components that render
    /// from ShellState should subscribe in OnInitialized and call
    /// StateHasChanged in the handler so toggling a module flag, switching
    /// companies, or applying a new session updates the sidebar without
    /// a page refresh.
    /// </summary>
    /// <summary>
    /// Legacy untyped notification. Raised after every mutation so existing
    /// subscribers keep working; new subscribers should prefer
    /// <see cref="Changed"/> and filter by <see cref="ShellChangeKind"/>.
    /// </summary>
    public event Action? OnChanged;

    /// <summary>
    /// Typed change notification (P1.6). Subscribers receive the categories
    /// affected by the mutation and can refresh only for the ones they render.
    /// </summary>
    public event Action<ShellChangeKind>? Changed;

    /// <summary>
    /// True when the named per-company module flag is on. Drives the
    /// nav menu and any in-page "Send to {module}" affordances.
    /// Defaults to false (fail-closed) for unknown keys so a missed
    /// module-flag fetch never silently exposes a hidden module.
    /// </summary>
    public bool IsModuleEnabled(string moduleKey)
    {
        if (string.IsNullOrWhiteSpace(moduleKey)) return true;
        return ModuleFlags.TryGetValue(moduleKey.Trim().ToLowerInvariant(), out var enabled) && enabled;
    }

    public void ApplyModuleFlags(IReadOnlyDictionary<string, bool> flags)
    {
        ModuleFlags = flags;
        Notify(ShellChangeKind.ModuleFlagsChanged | ShellChangeKind.NavChanged);
    }

    /// <summary>
    /// Money decimal places for the active company (2 default, or 3). Read by
    /// the central money formatter. Falls back to 2 for any out-of-range value
    /// so a bad persisted value never breaks rendering.
    /// </summary>
    public int MoneyDecimals => ActiveCompany.MoneyDecimals is 2 or 3 ? ActiveCompany.MoneyDecimals : 2;

    /// <summary>
    /// Update the active company's money decimals in-place after a successful
    /// settings save, so the central formatter reflects the new precision
    /// immediately without a full session reload.
    /// </summary>
    public void ApplyMoneyDecimals(int moneyDecimals)
    {
        var normalized = moneyDecimals is 2 or 3 ? moneyDecimals : 2;
        ActiveCompany = ActiveCompany with { MoneyDecimals = normalized };
        Notify(ShellChangeKind.CompanyChanged);
    }

    /// <summary>
    /// Date display format for the active company ("yyyymmdd" default, or
    /// "mmddyyyy"). Read by the central date formatter. Falls back to
    /// "yyyymmdd" for any unrecognized value so a bad persisted value never
    /// breaks rendering.
    /// </summary>
    public string DateFormat => Citus.Ui.Shared.Business.DateFormat.Normalize(ActiveCompany.DateFormat);

    /// <summary>
    /// Update the active company's date format in-place after a successful
    /// settings save, so the central formatter reflects the new format
    /// immediately without a full session reload.
    /// </summary>
    public void ApplyDateFormat(string dateFormat)
    {
        var normalized = Citus.Ui.Shared.Business.DateFormat.Normalize(dateFormat);
        ActiveCompany = ActiveCompany with { DateFormat = normalized };
        Notify(ShellChangeKind.CompanyChanged);
    }

    public void ApplyCompanyName(CompanyId companyId, string name)
    {
        AvailableCompanies = AvailableCompanies.Select(company => company.Id == companyId
            ? company with { CompanyName = name } : company).ToArray();
        if (ActiveCompany.Id == companyId) ActiveCompany = ActiveCompany with { CompanyName = name };
        Notify(ShellChangeKind.CompanyChanged | ShellChangeKind.NavChanged);
    }

    public IReadOnlyList<NavSection> NavigationSections { get; } =
    [
        new NavSection
        {
            Title = "Core",
            Items =
            [
                new NavMenuItem { Title = "Dashboard", Href = "dashboard", Icon = IconName.LayoutDashboard },
                new NavMenuItem { Title = "Invoices", Href = "invoices", Icon = IconName.FileInvoice },
                new NavMenuItem { Title = "Bills", Href = "bills", Icon = IconName.Receipt }
            ]
        },
        new NavSection
        {
            // Per-company opt-in module. Every item below carries
            // ModuleKey="task"; BusinessNavMenu hides items whose
            // ModuleKey is set but not enabled. The whole section
            // disappears when none of its items survive the filter.
            Title = "Tasks",
            Items =
            [
                new NavMenuItem { Title = "Tasks", Href = "tasks", Icon = IconName.Activity, ModuleKey = "task" },
                new NavMenuItem { Title = "Margin Report", Href = "tasks/reports/margin", Icon = IconName.ReportAnalytics, ModuleKey = "task" }
            ]
        },
        new NavSection
        {
            Title = "Sales & Get Paid",
            Items =
            [
                new NavMenuItem { Title = "Overview", Href = "sales-overview", Icon = IconName.LayoutDashboard },
                new NavMenuItem { Title = "Customers", Href = "customers", Icon = IconName.Users },
                new NavMenuItem { Title = "Quotes", Href = "quotes", Icon = IconName.FileText },
                new NavMenuItem { Title = "Sales Orders", Href = "sales-orders", Icon = IconName.Receipt },
                new NavMenuItem { Title = "Sales Receipts", Href = "sales-receipts", Icon = IconName.Cash },
                new NavMenuItem { Title = "Receive Payment", Href = "receive-payment", Icon = IconName.Cash },
                new NavMenuItem { Title = "Credit Memos", Href = "credit-memos", Icon = IconName.FileText },
                new NavMenuItem { Title = "Refund Receipts", Href = "refund-receipts", Icon = IconName.ArrowLeft }
            ]
        },
        new NavSection
        {
            Title = "Expense & Bills",
            Items =
            [
                new NavMenuItem { Title = "Overview", Href = "expense-overview", Icon = IconName.LayoutDashboard },
                new NavMenuItem { Title = "Vendors", Href = "vendors", Icon = IconName.BuildingStore },
                new NavMenuItem { Title = "Purchase Orders", Href = "purchase-orders", Icon = IconName.FileText },
                new NavMenuItem { Title = "Bills", Href = "bills", Icon = IconName.Receipt },
                new NavMenuItem { Title = "Expenses", Href = "expenses", Icon = IconName.Wallet },
                new NavMenuItem { Title = "Pay Bills", Href = "pay-bills", Icon = IconName.Wallet },
                new NavMenuItem { Title = "Vendor Credits", Href = "vendor-credits", Icon = IconName.FileText }
            ]
        },
        new NavSection
        {
            Title = "Warehouse",
            Items =
            [
                new NavMenuItem { Title = "Products & Services", Href = "items", Icon = IconName.Puzzle },
                new NavMenuItem { Title = "Warehouses", Href = "company/warehouses", Icon = IconName.BuildingStore },
                new NavMenuItem { Title = "Sales Issue COGS", Href = "company/inventory/cogs-postings", Icon = IconName.Receipt },
                new NavMenuItem { Title = "Drop-ship Clearing", Href = "company/inventory/drop-ship-clearing", Icon = IconName.Truck }
                // "Inventory Setup" intentionally not surfaced in the
                // sidebar — the /company/warehouses page exposes a
                // Setup button to operators whose company has already
                // activated the module, and the activation wizard for
                // a fresh company is gated by
                // FeatureFlags.InventoryActivationEntryEnabled. See
                // commit b827c5d (Stage 1.1).
            ]
        },
        new NavSection
        {
            Title = "Banking",
            Items =
            [
                new NavMenuItem { Title = "Bank Register", Href = "banking/register", Icon = IconName.BuildingBank },
                new NavMenuItem { Title = "Reconciliation", Href = "reconciliation", Icon = IconName.CircleCheck },
                new NavMenuItem { Title = "Account Transfers", Href = "bank-transfers", Icon = IconName.ArrowLeft },
                new NavMenuItem { Title = "Bank Deposits", Href = "bank-deposits", Icon = IconName.Cash }
            ]
        },
        new NavSection
        {
            Title = "Accounting",
            Items =
            [
                new NavMenuItem { Title = "Chart of Accounts", Href = "chart-of-accounts", Icon = IconName.BuildingBank },
                new NavMenuItem { Title = "Journal Entry", Href = "journal-entry", Icon = IconName.FileText },
                new NavMenuItem { Title = "Reports", Href = "reports", Icon = IconName.ReportAnalytics }
            ]
        },
        new NavSection
        {
            // Items already surfaced as Live "domain cards" on
            // /settings (CompanySettingsPage) are intentionally NOT
            // duplicated here — Profile / Currencies / Fiscal Year /
            // Tax Rates / Payment Terms / Numbering / Invoice
            // Templates all live behind the Company Settings entry.
            // The nav keeps only items that don't have a card OR
            // (Tax Returns) live outside /settings entirely.
            Title = "Settings",
            Items =
            [
                new NavMenuItem { Title = "Company Settings", Href = "settings", Icon = IconName.Settings },
                new NavMenuItem { Title = "Modules", Href = "settings/modules", Icon = IconName.Puzzle },
                new NavMenuItem { Title = "Accounting Periods", Href = "settings/accounting-periods", Icon = IconName.Clock },
                new NavMenuItem { Title = "Year-end Pre-close", Href = "settings/year-end-pre-close", Icon = IconName.AlertCircle },
                new NavMenuItem { Title = "Member Permissions", Href = "settings/permissions", Icon = IconName.ShieldLock },
                new NavMenuItem { Title = "Custom Fields", Href = "settings/custom-fields", Icon = IconName.Tool },
                new NavMenuItem { Title = "Background Jobs", Href = "settings/jobs", Icon = IconName.Activity },
                new NavMenuItem { Title = "API Keys", Href = "settings/api-keys", Icon = IconName.ShieldLock },
                new NavMenuItem { Title = "Webhooks", Href = "settings/webhooks", Icon = IconName.World },
                new NavMenuItem { Title = "Imports", Href = "settings/imports", Icon = IconName.Download },
                new NavMenuItem { Title = "Audit Logs", Href = "settings/audit-logs", Icon = IconName.Eye },
                new NavMenuItem { Title = "Tax Returns", Href = "tax-returns", Icon = IconName.ReportAnalytics }
                // /session diagnostics page stays reachable by direct
                // URL but is no longer surfaced in the sidebar — it's a
                // debug-style identity dump, not a routine action.
            ]
        }
    ];

    public UserId CurrentUserId => User.Id;

    public bool TrySetActiveCompany(CompanyId companyId)
    {
        var company = AvailableCompanies.FirstOrDefault(candidate => candidate.Id == companyId);
        if (company is null)
        {
            return false;
        }

        ActiveCompany = company;
        return true;
    }

    public void ApplySessionContext(BusinessSessionContextSummary context)
    {
        User = context.User;
        ActiveCompany = context.ActiveCompany;
        AvailableCompanies = context.AvailableCompanies;
        MaintenanceState = context.MaintenanceState;
        Notify(ShellChangeKind.CompanyChanged | ShellChangeKind.SessionChanged);
    }

    public void ApplyAuthenticatedSession(
        string sessionToken,
        BusinessAuthSessionSummary session)
    {
        SessionToken = sessionToken.Trim();
        User = session.User;
        ActiveCompany = session.ActiveCompany;
        AvailableCompanies = session.AvailableCompanies.Count > 0
            ? session.AvailableCompanies
            : new[] { session.ActiveCompany };
        Notify(ShellChangeKind.CompanyChanged | ShellChangeKind.ModuleFlagsChanged | ShellChangeKind.NavChanged | ShellChangeKind.SessionChanged);
    }

    /// <summary>
    /// Replaces the signed-in user's display name without touching any
    /// other identity fields. Used after a successful profile save so the
    /// topbar / dropdown reflect the new name immediately, without a
    /// full session round-trip.
    /// </summary>
    public void UpdateUserDisplayName(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return;
        }

        User = User with { DisplayName = displayName.Trim() };
        Notify(ShellChangeKind.SessionChanged);
    }

    public void ClearAuthenticatedSession()
    {
        SessionToken = string.Empty;
        User = BuildSignedOutUser();
        ActiveCompany = BuildSignedOutCompany();
        AvailableCompanies = Array.Empty<BusinessCompanySummary>();
        MaintenanceState = new MaintenanceStateSummary
        {
            Enabled = false,
            Message = "Platform runtime is accepting interactive changes."
        };
        ModuleFlags = new Dictionary<string, bool>(StringComparer.Ordinal);
        Notify(ShellChangeKind.CompanyChanged | ShellChangeKind.ModuleFlagsChanged | ShellChangeKind.NavChanged | ShellChangeKind.SessionChanged);
    }

    private void Notify(ShellChangeKind kind)
    {
        Changed?.Invoke(kind);
        OnChanged?.Invoke();
    }

    private BusinessUserSummary BuildSignedOutUser() => new()
    {
        Id = default,
        DisplayName = "Guest",
        Email = string.Empty,
        Username = string.Empty,
        Roles = Array.Empty<string>()
    };

    private BusinessCompanySummary BuildSignedOutCompany() => new()
    {
        Id = default,
        CompanyCode = string.Empty,
        CompanyName = string.Empty,
        BaseCurrencyCode = string.Empty,
        MultiCurrencyEnabled = false
    };

    private static string NormalizeStatus(string? status) =>
        string.IsNullOrWhiteSpace(status)
            ? "inactive"
            : status.Trim().ToLowerInvariant();
}
