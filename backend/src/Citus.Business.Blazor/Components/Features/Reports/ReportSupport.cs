using Citus.Business.Blazor.Services;
using Citus.Ui.Shared.Reports;

namespace Citus.Business.Blazor.Components.Features.Reports;

/// <summary>What the report period picker reports back to its host.</summary>
public sealed record ReportPeriodSelection(ReportPeriodPreset Preset, DateOnly From, DateOnly To);

/// <summary>Helpers shared by the statement-style reports (P&amp;L, Balance Sheet, Trial Balance).</summary>
public static class ReportSupport
{
    /// <summary>
    /// The chart used to place accounts under their parents. Inactive accounts
    /// are included: a parent may be deactivated while its children still post.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, ReportChartAccount>> LoadChartAsync(AccountClient accounts)
    {
        var all = await accounts.ListAsync(includeInactive: true);
        return all.ToDictionary(a => a.Id, a => new ReportChartAccount(a.Id, a.Code, a.Name, a.ParentAccountId));
    }

    public static string Footer(string? basis, string? dateFormat)
    {
        var generated = $"Generated {Citus.Ui.Shared.Business.DateFormat.FormatDateTime(DateTimeOffset.UtcNow, dateFormat, utcSuffix: true)}";
        return string.IsNullOrWhiteSpace(basis) ? generated : $"{basis} basis · {generated}";
    }
}
