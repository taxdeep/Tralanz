using Citus.Ui.Shared.Business;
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

    /// <summary>
    /// Navigation modules visible to the active company: modules and items
    /// whose ModuleKey is disabled are dropped, and a module left with no
    /// items disappears. Source of truth: BusinessNavigationCatalog.
    /// </summary>
    public IReadOnlyList<NavModule> VisibleNavigationModules =>
        Citus.Business.Blazor.Navigation.BusinessNavigationCatalog.Modules
            .Where(module => IsModuleEnabled(module.ModuleKey ?? string.Empty))
            .Select(module => module with
            {
                Items = module.Items.Where(item => IsModuleEnabled(item.ModuleKey ?? string.Empty)).ToArray()
            })
            .Where(module => module.Items.Count > 0)
            .ToArray();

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
