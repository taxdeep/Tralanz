using Citus.Accounting.Application.Reports;
using Citus.Ui.Shared.Reports;

namespace Citus.Accounting.Api;

/// <summary>
/// Maps each report summary to the shared <see cref="ReportExportLayout"/> so
/// CSV / Excel / PDF exporters all consume the same normalized shape. Keeping
/// the mapping here (not in the exporters) means the on-screen section totals
/// and the exported subtotals can never drift apart.
/// </summary>
public static class ReportExportLayoutBuilder
{
    public static ReportExportLayout BuildIncomeStatement(IncomeStatementReportSummary report, string companyName)
    {
        var sections = new List<ReportExportLayout.ReportExportSection>
        {
            BuildIncomeSection("Revenue", report.RevenueRows, report.TotalRevenue),
            BuildIncomeSection("Cost Of Sales", report.CostOfSalesRows, report.TotalCostOfSales),
        };

        // Gross profit is a computed figure (Revenue - Cost Of Sales), shown as
        // a single bold row rather than a section of accounts.
        sections.Add(new ReportExportLayout.ReportExportSection(
            "Gross Profit",
            report.GrossProfit,
            new[]
            {
                new ReportExportLayout.ReportExportRow(null, "Gross Profit", report.GrossProfit, Depth: 0, IsBold: true, IsTotal: true),
            }));

        sections.Add(BuildIncomeSection("Expenses", report.ExpenseRows, report.TotalExpenses));

        // Net income as a closing bold row.
        sections.Add(new ReportExportLayout.ReportExportSection(
            "Net Income",
            report.NetIncome,
            new[]
            {
                new ReportExportLayout.ReportExportRow(null, "Net Income", report.NetIncome, Depth: 0, IsBold: true, IsTotal: true),
            }));

        return new ReportExportLayout
        {
            ReportTitle = "Profit and Loss",
            Subtitle = $"{report.DateFrom:yyyy-MM-dd} to {report.DateTo:yyyy-MM-dd}",
            CompanyName = companyName,
            BaseCurrencyCode = report.BaseCurrencyCode,
            Sections = sections,
        };
    }

    public static ReportExportLayout BuildBalanceSheet(BalanceSheetReportSummary report, string companyName) =>
        new()
        {
            ReportTitle = "Balance Sheet",
            Subtitle = $"As of {report.AsOfDate:yyyy-MM-dd}",
            CompanyName = companyName,
            BaseCurrencyCode = report.BaseCurrencyCode,
            Sections = new[]
            {
                BuildBalanceSection("Assets", report.AssetRows, report.TotalAssets),
                BuildBalanceSection("Liabilities", report.LiabilityRows, report.TotalLiabilities),
                BuildBalanceSection("Equity", report.EquityRows, report.TotalEquity),
                new ReportExportLayout.ReportExportSection(
                    "Total Liabilities and Equity",
                    report.TotalLiabilitiesAndEquity,
                    new[]
                    {
                        new ReportExportLayout.ReportExportRow(null, "Total Liabilities and Equity", report.TotalLiabilitiesAndEquity, Depth: 0, IsBold: true, IsTotal: true),
                    }),
            },
        };

    public static ReportExportLayout BuildTrialBalance(TrialBalanceReportSummary report, string companyName) =>
        new()
        {
            ReportTitle = "Trial Balance",
            Subtitle = $"As of {report.AsOfDate:yyyy-MM-dd}",
            CompanyName = companyName,
            BaseCurrencyCode = report.BaseCurrencyCode,
            Sections = new[]
            {
                new ReportExportLayout.ReportExportSection(
                    "Accounts",
                    report.IsBalanced ? 0m : null,
                    report.Rows.Select(row => new ReportExportLayout.ReportExportRow(
                        row.Code,
                        row.Name,
                        row.NetBalance,
                        Depth: 0,
                        IsBold: false,
                        IsTotal: false)).ToArray()),
            },
        };

    public static ReportExportLayout BuildArAging(ArAgingReportSummary report, string companyName) =>
        BuildAging("A/R Aging", "Customer", report.AsOfDate, report.BaseCurrencyCode, companyName,
            report.CustomerRows.Select(c => new AgingCounterpartyRow(
                c.CustomerEntityNumber,
                c.CustomerDisplayName,
                c.OpenItemCount,
                c.OldestDueDate,
                c.CurrentAmountBase,
                c.Days1To30AmountBase,
                c.Days31To60AmountBase,
                c.Days61To90AmountBase,
                c.DaysOver90AmountBase,
                c.TotalOverdueAmountBase,
                c.TotalOutstandingAmountBase)).ToArray(),
            report.CurrentAmountBase,
            report.TotalOutstandingAmountBase,
            report.TotalOverdueAmountBase);

    public static ReportExportLayout BuildApAging(ApAgingReportSummary report, string companyName) =>
        BuildAging("A/P Aging", "Vendor", report.AsOfDate, report.BaseCurrencyCode, companyName,
            report.VendorRows.Select(v => new AgingCounterpartyRow(
                v.VendorEntityNumber,
                v.VendorDisplayName,
                v.OpenItemCount,
                v.OldestDueDate,
                v.CurrentAmountBase,
                v.Days1To30AmountBase,
                v.Days31To60AmountBase,
                v.Days61To90AmountBase,
                v.DaysOver90AmountBase,
                v.TotalOverdueAmountBase,
                v.TotalOutstandingAmountBase)).ToArray(),
            report.CurrentAmountBase,
            report.TotalOutstandingAmountBase,
            report.TotalOverdueAmountBase);

    private static ReportExportLayout BuildAging(
        string title,
        string partyLabel,
        DateOnly asOfDate,
        string baseCurrency,
        string companyName,
        IReadOnlyList<AgingCounterpartyRow> rows,
        decimal totalCurrent,
        decimal totalOutstanding,
        decimal totalOverdue)
    {
        var sectionRows = rows
            .Select(row => new ReportExportLayout.ReportExportRow(
                row.EntityNumber,
                row.DisplayName,
                row.TotalOutstanding,
                Depth: 0,
                IsBold: false,
                IsTotal: false))
            .ToList();

        sectionRows.Add(new ReportExportLayout.ReportExportRow(null, $"Total {partyLabel} balances", totalOutstanding, Depth: 0, IsBold: true, IsTotal: true));

        return new ReportExportLayout
        {
            ReportTitle = title,
            Subtitle = $"As of {asOfDate:yyyy-MM-dd}",
            CompanyName = companyName,
            BaseCurrencyCode = baseCurrency,
            Sections = new[]
            {
                new ReportExportLayout.ReportExportSection($"{partyLabel}s", totalOutstanding, sectionRows),
                new ReportExportLayout.ReportExportSection("Aging Summary", null, new[]
                {
                    new ReportExportLayout.ReportExportRow(null, "Current", totalCurrent, Depth: 0, IsBold: false),
                    new ReportExportLayout.ReportExportRow(null, "Overdue", totalOverdue, Depth: 0, IsBold: false),
                    new ReportExportLayout.ReportExportRow(null, "Total outstanding", totalOutstanding, Depth: 0, IsBold: true, IsTotal: true),
                }),
            },
        };
    }

    private static ReportExportLayout.ReportExportSection BuildIncomeSection(
        string title,
        IReadOnlyList<IncomeStatementAccountSummary> rows,
        decimal total)
    {
        var sectionRows = rows
            .Select(row => new ReportExportLayout.ReportExportRow(
                row.Code,
                row.Name,
                row.DisplayAmount,
                Depth: 0,
                IsBold: false,
                IsTotal: false))
            .ToList();

        sectionRows.Add(new ReportExportLayout.ReportExportRow(null, $"Total {title}", total, Depth: 0, IsBold: true, IsTotal: true));

        return new ReportExportLayout.ReportExportSection(title, total, sectionRows);
    }

    private static ReportExportLayout.ReportExportSection BuildBalanceSection(
        string title,
        IReadOnlyList<BalanceSheetAccountSummary> rows,
        decimal total)
    {
        var sectionRows = rows
            .Select(row => new ReportExportLayout.ReportExportRow(
                row.Code,
                row.Name,
                row.DisplayAmount,
                Depth: 0,
                IsBold: false,
                IsTotal: false))
            .ToList();

        sectionRows.Add(new ReportExportLayout.ReportExportRow(null, $"Total {title}", total, Depth: 0, IsBold: true, IsTotal: true));

        return new ReportExportLayout.ReportExportSection(title, total, sectionRows);
    }

    private sealed record AgingCounterpartyRow(
        string EntityNumber,
        string DisplayName,
        int OpenItemCount,
        DateOnly? OldestDueDate,
        decimal Current,
        decimal Days1To30,
        decimal Days31To60,
        decimal Days61To90,
        decimal DaysOver90,
        decimal TotalOverdue,
        decimal TotalOutstanding);
}
