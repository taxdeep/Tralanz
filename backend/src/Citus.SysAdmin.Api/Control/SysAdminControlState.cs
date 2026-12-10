using Citus.Ui.Shared.Control;
using Citus.Ui.Shared.Shell;
using Microsoft.Extensions.Options;

namespace Citus.SysAdmin.Api.Control;

public sealed class SysAdminControlState
{
    private readonly object _sync = new();
    private readonly SysAdminOperatorSummary _operator;
    private IReadOnlyList<CompanyWorkspaceSummary> _companies;
    private readonly IReadOnlyList<ManagedUserSummary> _users;
    private CompanyId? _activeCompanyId;
    private MaintenanceStateSummary _maintenanceState;

    public SysAdminControlState(IOptions<SysAdminControlOptions> options)
    {
        var value = options.Value;
        _operator = new SysAdminOperatorSummary
        {
            DisplayName = value.Operator.DisplayName,
            Email = value.Operator.Email,
            Roles = value.Operator.Roles
                .Where(static role => !string.IsNullOrWhiteSpace(role))
                .Select(static role => role.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        };

        _companies = BuildCompanies(value);
        _users = BuildUsers(value, _companies);
        _activeCompanyId = ResolveDefaultActiveCompanyId(value.DefaultActiveCompanyId, _companies);
        _maintenanceState = new MaintenanceStateSummary
        {
            Enabled = value.Maintenance.Enabled,
            Message = string.IsNullOrWhiteSpace(value.Maintenance.Message)
                ? "Platform runtime is accepting interactive changes."
                : value.Maintenance.Message.Trim(),
            ScheduledUntilUtc = value.Maintenance.ScheduledUntilUtc
        };
    }

    public SysAdminControlContextSummary GetContext() => GetContext(operatorOverride: null);

    public SysAdminControlContextSummary GetContext(SysAdminOperatorSummary? operatorOverride)
    {
        lock (_sync)
        {
            return BuildContext(operatorOverride);
        }
    }

    public IReadOnlyList<CompanyWorkspaceSummary> GetCompanies()
    {
        lock (_sync)
        {
            return _companies;
        }
    }

    public void ApplyCompanies(IReadOnlyList<CompanyWorkspaceSummary> companies)
    {
        lock (_sync)
        {
            _companies = companies;
            if (_activeCompanyId.HasValue && companies.All(company => company.Id != _activeCompanyId.Value))
                _activeCompanyId = null;
        }
    }

    public IReadOnlyList<ManagedUserSummary> GetUsers()
    {
        lock (_sync)
        {
            return _users;
        }
    }

    public MaintenanceStateSummary GetMaintenanceState()
    {
        lock (_sync)
        {
            return _maintenanceState;
        }
    }

    public bool TrySetActiveCompany(CompanyId companyId, out SysAdminControlContextSummary? context) =>
        TrySetActiveCompany(companyId, operatorOverride: null, out context);

    public bool TrySetActiveCompany(
        CompanyId companyId,
        SysAdminOperatorSummary? operatorOverride,
        out SysAdminControlContextSummary? context)
    {
        lock (_sync)
        {
            if (_companies.All(company => company.Id != companyId))
            {
                context = null;
                return false;
            }

            _activeCompanyId = companyId;
            context = BuildContext(operatorOverride);

            return true;
        }
    }

    public MaintenanceStateSummary UpdateMaintenance(MaintenanceUpdateRequest request)
    {
        lock (_sync)
        {
            _maintenanceState = new MaintenanceStateSummary
            {
                Enabled = request.Enabled,
                Message = string.IsNullOrWhiteSpace(request.Message)
                    ? "Maintenance state updated by SysAdmin."
                    : request.Message.Trim(),
                ScheduledUntilUtc = request.ScheduledUntilUtc
            };

            return _maintenanceState;
        }
    }

    public void SetMaintenanceState(MaintenanceStateSummary state)
    {
        lock (_sync)
        {
            _maintenanceState = new MaintenanceStateSummary
            {
                Enabled = state.Enabled,
                Message = string.IsNullOrWhiteSpace(state.Message)
                    ? "Maintenance state updated by SysAdmin."
                    : state.Message.Trim(),
                ScheduledUntilUtc = state.ScheduledUntilUtc
            };
        }
    }

    private SysAdminControlContextSummary BuildContext(SysAdminOperatorSummary? operatorOverride) =>
        new()
        {
            Operator = operatorOverride ?? _operator,
            ActiveCompany = ResolveActiveCompanyContext(),
            MaintenanceState = _maintenanceState,
            AvailableCompanies = _companies
        };

    private CompanyContextSummary ResolveActiveCompanyContext()
    {
        var activeCompany = _companies.FirstOrDefault(company => company.Id == _activeCompanyId);

        if (activeCompany is null)
        {
            return new CompanyContextSummary
            {
                CompanyCode = "SYS",
                CompanyName = "Platform Control",
                IsSystemScope = true
            };
        }

        return new CompanyContextSummary
        {
            CompanyId = activeCompany.Id,
            CompanyCode = activeCompany.CompanyCode,
            CompanyName = activeCompany.CompanyName,
            IsSystemScope = false
        };
    }

    private static CompanyId? ResolveDefaultActiveCompanyId(CompanyId? configuredCompanyId, IReadOnlyList<CompanyWorkspaceSummary> companies)
    {
        if (configuredCompanyId.HasValue && companies.Any(company => company.Id == configuredCompanyId.Value))
        {
            return configuredCompanyId.Value;
        }

        return companies.FirstOrDefault()?.Id;
    }

    private static IReadOnlyList<CompanyWorkspaceSummary> BuildCompanies(SysAdminControlOptions options)
    {
        var configuredCompanies = options.Companies;

        var userCounts = configuredCompanies.ToDictionary(company => company.Id, company => 0);

        foreach (var user in options.Users)
        {
            foreach (var companyId in user.CompanyIds.Distinct())
            {
                if (userCounts.ContainsKey(companyId))
                {
                    userCounts[companyId]++;
                }
            }
        }

        return configuredCompanies
            .Select(company => new CompanyWorkspaceSummary
            {
                Id = company.Id,
                CompanyCode = company.CompanyCode.Trim().ToUpperInvariant(),
                CompanyName = company.CompanyName.Trim(),
                BaseCurrencyCode = company.BaseCurrencyCode.Trim().ToUpperInvariant(),
                MultiCurrencyEnabled = company.MultiCurrencyEnabled,
                Status = string.IsNullOrWhiteSpace(company.Status) ? "active" : company.Status.Trim().ToLowerInvariant(),
                MemberCount = userCounts.TryGetValue(company.Id, out var count) ? count : 0
            })
            .OrderBy(company => company.CompanyCode, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<ManagedUserSummary> BuildUsers(
        SysAdminControlOptions options,
        IReadOnlyList<CompanyWorkspaceSummary> companies)
    {
        var companyLookup = companies.ToDictionary(company => company.Id, company => company.CompanyCode);
        var configuredUsers = options.Users;

        return configuredUsers
            .Select(user => new ManagedUserSummary
            {
                Id = user.Id,
                DisplayName = user.DisplayName.Trim(),
                Email = user.Email.Trim(),
                Username = user.Username.Trim(),
                IsActive = user.IsActive,
                IsSysAdmin = user.IsSysAdmin,
                Roles = user.Roles
                    .Where(static role => !string.IsNullOrWhiteSpace(role))
                    .Select(static role => role.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(static role => role, StringComparer.Ordinal)
                    .ToArray(),
                CompanyCodes = user.CompanyIds
                    .Distinct()
                    .Where(companyLookup.ContainsKey)
                    .Select(companyId => companyLookup[companyId])
                    .OrderBy(static code => code, StringComparer.Ordinal)
                    .ToArray()
            })
            .OrderBy(user => user.DisplayName, StringComparer.Ordinal)
            .ToArray();
    }

}
