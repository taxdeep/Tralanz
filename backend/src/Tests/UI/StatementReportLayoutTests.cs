using Bunit;
using Citus.Ui.Shared.Patterns;
using Citus.Ui.Shared.Reports;

namespace Tests.UI;

/// <summary>
/// Statement report layout: period presets, parent/child account rows with
/// "Total for" subtotals, and the collapsible report table.
/// </summary>
public sealed class StatementReportLayoutTests : BunitContext
{
    private static readonly Guid Payroll = Guid.Parse("00000000-0000-0000-0000-000000000600");
    private static readonly Guid PayrollIt = Guid.Parse("00000000-0000-0000-0000-000000000601");
    private static readonly Guid PayrollFinance = Guid.Parse("00000000-0000-0000-0000-000000000602");
    private static readonly Guid Rent = Guid.Parse("00000000-0000-0000-0000-000000000650");

    private static readonly IReadOnlyDictionary<Guid, ReportChartAccount> Chart = new Dictionary<Guid, ReportChartAccount>
    {
        [Payroll] = new(Payroll, "600000", "Payroll Expenses", null),
        [PayrollIt] = new(PayrollIt, "600120", "IT/Product", Payroll),
        [PayrollFinance] = new(PayrollFinance, "600130", "Finance", Payroll),
        [Rent] = new(Rent, "650050", "Rent", null),
    };

    [Theory]
    [InlineData(ReportPeriodPreset.ThisYearToDate, "2026-01-01", "2026-05-14")]
    [InlineData(ReportPeriodPreset.ThisQuarter, "2026-04-01", "2026-06-30")]
    [InlineData(ReportPeriodPreset.LastMonth, "2026-04-01", "2026-04-30")]
    [InlineData(ReportPeriodPreset.LastQuarter, "2026-01-01", "2026-03-31")]
    [InlineData(ReportPeriodPreset.LastYear, "2025-01-01", "2025-12-31")]
    [InlineData(ReportPeriodPreset.ThisMonth, "2026-05-01", "2026-05-31")]
    public void PeriodPresetsResolveCalendarRanges(ReportPeriodPreset preset, string from, string to)
    {
        var range = ReportPeriod.Resolve(preset, new DateOnly(2026, 5, 14));

        Assert.Equal(DateOnly.Parse(from), range.From);
        Assert.Equal(DateOnly.Parse(to), range.To);
    }

    [Fact]
    public void PeriodCaptionReadsWholeMonthsAsMonthNames()
    {
        static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

        Assert.Equal("January–December 2026", ReportPeriod.Describe(new(2026, 1, 1), new(2026, 12, 31), Iso));
        Assert.Equal("March 2026", ReportPeriod.Describe(new(2026, 3, 1), new(2026, 3, 31), Iso));
        Assert.Equal("2026-01-01 – 2026-05-14", ReportPeriod.Describe(new(2026, 1, 1), new(2026, 5, 14), Iso));
    }

    [Fact]
    public void ChildAccountsNestUnderParentWithSubtotal()
    {
        var (lines, totals) = BuildExpenses(
            new ReportAccountAmount(PayrollIt, "600120", "IT/Product", [100m]),
            new ReportAccountAmount(PayrollFinance, "600130", "Finance", [50m]),
            new ReportAccountAmount(Payroll, "600000", "Payroll Expenses", [10m]),
            new ReportAccountAmount(Rent, "650050", "Rent", [25m]));

        Assert.Equal(
            [
                "Expenses",
                "600000 Payroll Expenses",
                "600120 IT/Product",
                "600130 Finance",
                "Total for 600000 Payroll Expenses",
                "650050 Rent",
                "Total Expenses",
            ],
            lines.Select(l => l.Label));
        var group = lines[1];
        Assert.Equal(ReportLineKind.Group, group.Kind);
        Assert.Equal(10m, group.Values[0]);            // parent's own postings
        Assert.Equal(160m, group.CollapsedValues![0]); // shown when collapsed
        Assert.Equal(160m, lines[4].Values[0]);
        Assert.Equal(2, lines[2].Level);
        Assert.Equal(185m, totals[0]);
    }

    [Fact]
    public void ParentWithoutPostingsStillHeadsItsChildren()
    {
        var (lines, _) = BuildExpenses(new ReportAccountAmount(PayrollIt, "600120", "IT/Product", [100m]));

        var group = Assert.Single(lines, l => l.Kind == ReportLineKind.Group);
        Assert.Equal("600000 Payroll Expenses", group.Label);
        Assert.Null(group.Values[0]);
        Assert.Contains(lines, l => l.Label == "Total for 600000 Payroll Expenses" && l.Values[0] == 100m);
    }

    [Fact]
    public void AccountsOutsideTheChartStayAtTopLevel()
    {
        var (lines, totals) = BuildExpenses(new ReportAccountAmount(Guid.Empty, "", "Current earnings", [42m]));

        Assert.Contains(lines, l => l.Kind == ReportLineKind.Account && l.Label == "Current earnings" && l.Level == 1);
        Assert.Equal(42m, totals[0]);
    }

    [Fact]
    public void CollapsingAGroupHidesChildrenAndShowsSubtotal()
    {
        var (lines, _) = BuildExpenses(
            new ReportAccountAmount(PayrollIt, "600120", "IT/Product", [100m]),
            new ReportAccountAmount(PayrollFinance, "600130", "Finance", [50m]));

        var cut = Render<CitusReportTable>(p => p
            .Add(x => x.Columns, ["Total"])
            .Add(x => x.Lines, lines)
            .Add(x => x.FormatAmount, v => v.ToString("0.00")));

        Assert.Equal(6, cut.FindAll("tbody tr").Count);

        cut.Find("button[aria-label='Collapse 600000 Payroll Expenses']").Click();

        var rows = cut.FindAll("tbody tr");
        Assert.Equal(3, rows.Count); // section, collapsed group, section total
        Assert.Contains("150.00", rows[1].TextContent);
        Assert.DoesNotContain(rows, r => r.TextContent.Contains("IT/Product"));
    }

    [Fact]
    public void CollapsingASectionLeavesOnlyItsHeadingWithTheTotal()
    {
        var (lines, _) = BuildExpenses(new ReportAccountAmount(Rent, "650050", "Rent", [-25m]));

        var cut = Render<CitusReportTable>(p => p
            .Add(x => x.Columns, ["Total"])
            .Add(x => x.Lines, lines)
            .Add(x => x.FormatAmount, v => v.ToString("0.00")));

        cut.Find("button[aria-label='Collapse Expenses']").Click();

        var row = Assert.Single(cut.FindAll("tbody tr"));
        Assert.Contains("-25.00", row.TextContent);
        Assert.NotNull(row.QuerySelector(".is-negative"));
    }

    private static (IReadOnlyList<ReportLine> Lines, decimal[] Totals) BuildExpenses(params ReportAccountAmount[] rows) =>
        ReportLineBuilder.BuildSection("expenses", "Expenses", rows, Chart, 1);
}
