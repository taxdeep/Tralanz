using System.Globalization;

namespace Citus.Ui.Shared.Reports;

/// <summary>Named report periods; <see cref="Custom"/> keeps the typed dates.</summary>
public enum ReportPeriodPreset
{
    Custom,
    Today,
    ThisMonth,
    ThisMonthToDate,
    ThisQuarter,
    ThisQuarterToDate,
    ThisYear,
    ThisYearToDate,
    LastMonth,
    LastQuarter,
    LastYear,
}

/// <summary>
/// Calendar arithmetic for report period pickers: preset → date range, and a
/// readable period caption for the report header. Calendar quarters/years.
/// </summary>
public static class ReportPeriod
{
    /// <summary>Choices for date-range reports (Profit and Loss).</summary>
    public static readonly IReadOnlyList<(ReportPeriodPreset Preset, string Label)> RangeOptions =
    [
        (ReportPeriodPreset.Today, "Today"),
        (ReportPeriodPreset.ThisMonth, "This month"),
        (ReportPeriodPreset.ThisMonthToDate, "This month to date"),
        (ReportPeriodPreset.ThisQuarter, "This quarter"),
        (ReportPeriodPreset.ThisQuarterToDate, "This quarter to date"),
        (ReportPeriodPreset.ThisYear, "This year"),
        (ReportPeriodPreset.ThisYearToDate, "This year to date"),
        (ReportPeriodPreset.LastMonth, "Last month"),
        (ReportPeriodPreset.LastQuarter, "Last quarter"),
        (ReportPeriodPreset.LastYear, "Last year"),
        (ReportPeriodPreset.Custom, "Custom dates"),
    ];

    /// <summary>Choices for point-in-time reports; the range end is the cut-off.</summary>
    public static readonly IReadOnlyList<(ReportPeriodPreset Preset, string Label)> AsOfOptions =
    [
        (ReportPeriodPreset.Today, "Today"),
        (ReportPeriodPreset.LastMonth, "End of last month"),
        (ReportPeriodPreset.LastQuarter, "End of last quarter"),
        (ReportPeriodPreset.LastYear, "End of last year"),
        (ReportPeriodPreset.Custom, "Custom date"),
    ];

    public static (DateOnly From, DateOnly To) Resolve(ReportPeriodPreset preset, DateOnly today)
    {
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var quarterStart = new DateOnly(today.Year, ((today.Month - 1) / 3 * 3) + 1, 1);
        var yearStart = new DateOnly(today.Year, 1, 1);
        return preset switch
        {
            ReportPeriodPreset.Today => (today, today),
            ReportPeriodPreset.ThisMonth => (monthStart, monthStart.AddMonths(1).AddDays(-1)),
            ReportPeriodPreset.ThisMonthToDate => (monthStart, today),
            ReportPeriodPreset.ThisQuarter => (quarterStart, quarterStart.AddMonths(3).AddDays(-1)),
            ReportPeriodPreset.ThisQuarterToDate => (quarterStart, today),
            ReportPeriodPreset.ThisYear => (yearStart, new DateOnly(today.Year, 12, 31)),
            ReportPeriodPreset.ThisYearToDate => (yearStart, today),
            ReportPeriodPreset.LastMonth => (monthStart.AddMonths(-1), monthStart.AddDays(-1)),
            ReportPeriodPreset.LastQuarter => (quarterStart.AddMonths(-3), quarterStart.AddDays(-1)),
            ReportPeriodPreset.LastYear => (yearStart.AddYears(-1), yearStart.AddDays(-1)),
            _ => (today, today),
        };
    }

    /// <summary>
    /// Header caption: whole calendar months read as "March 2026" or
    /// "January–December 2026"; anything else falls back to the two dates.
    /// </summary>
    public static string Describe(DateOnly from, DateOnly to, Func<DateOnly, string> formatDate)
    {
        var wholeMonths = from.Day == 1 && to.AddDays(1).Day == 1 && from <= to;
        if (wholeMonths)
        {
            var culture = CultureInfo.InvariantCulture;
            var fromMonth = from.ToString("MMMM", culture);
            var toMonth = to.ToString("MMMM", culture);
            if (from.Year == to.Year)
            {
                return from.Month == to.Month
                    ? $"{fromMonth} {from.Year}"
                    : $"{fromMonth}–{toMonth} {from.Year}";
            }

            return $"{fromMonth} {from.Year} – {toMonth} {to.Year}";
        }

        return from == to ? formatDate(from) : $"{formatDate(from)} – {formatDate(to)}";
    }
}
