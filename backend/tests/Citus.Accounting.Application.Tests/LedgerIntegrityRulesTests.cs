using Citus.Accounting.Application.Integrity;
using Citus.Accounting.Application.Queries;

namespace Citus.Accounting.Application.Tests;

public sealed class LedgerIntegrityRulesTests
{
    private static readonly DateOnly AsOf = new(2026, 12, 31);

    [Fact]
    public void ConsistentReportsRaiseNothing()
    {
        Assert.Empty(ReportConsistencyRules.Evaluate(Consistent()));
    }

    [Fact]
    public void BalanceSheetEarningsThatDisagreeWithProfitAndLossIsAnError()
    {
        var set = Consistent() with { IncomeStatementToDate = new IncomeStatementReport { NetIncome = 90m } };

        var issue = Assert.Single(ReportConsistencyRules.Evaluate(set));

        Assert.Equal("current_earnings_mismatch", issue.Check);
        Assert.Equal(IntegritySeverity.Error, issue.Severity);
        Assert.Equal(10m, issue.Difference);
    }

    [Fact]
    public void JournalTotalsThatDisagreeWithTrialBalancePostingsIsAnError()
    {
        var set = Consistent() with { JournalToDate = new JournalReport { TotalDebit = 1_000m, TotalCredit = 1_000m } };

        var issue = Assert.Single(ReportConsistencyRules.Evaluate(set));

        Assert.Equal("journal_vs_trial_balance", issue.Check);
    }

    [Fact]
    public void UnbalancedStatementsAreErrors()
    {
        var set = Consistent() with
        {
            TrialBalance = Consistent().TrialBalance! with { IsBalanced = false, TotalBalanceDebit = 5m, TotalBalanceCredit = 4m },
            BalanceSheet = Consistent().BalanceSheet! with { IsBalanced = false, TotalAssets = 11m, TotalLiabilitiesAndEquity = 10m },
        };

        var checks = ReportConsistencyRules.Evaluate(set).Select(static i => i.Check).ToArray();

        Assert.Contains("trial_balance_unbalanced", checks);
        Assert.Contains("balance_sheet_unbalanced", checks);
    }

    [Fact]
    public void AgingThatDoesNotMatchControlAccountsIsAWarning()
    {
        var set = Consistent() with
        {
            ArAging = new ArAgingReport { TotalOutstandingAmountBase = 0m },
            ApAging = new ApAgingReport { TotalOutstandingAmountBase = 80m },
        };

        var issues = ReportConsistencyRules.Evaluate(set);

        var ar = Assert.Single(issues, static i => i.Check == "ar_subledger_vs_gl");
        Assert.Equal(IntegritySeverity.Warning, ar.Severity);
        Assert.Equal(-300m, ar.Difference);
        var ap = Assert.Single(issues, static i => i.Check == "ap_subledger_vs_gl");
        Assert.Equal(-40m, ap.Difference);
    }

    [Fact]
    public void RoundingUnderHalfACentIsIgnored()
    {
        var set = Consistent() with { IncomeStatementToDate = new IncomeStatementReport { NetIncome = 100.004m } };

        Assert.Empty(ReportConsistencyRules.Evaluate(set));
    }

    [Fact]
    public void FingerprintIsStableAndSensitiveToAccountMovements()
    {
        var first = ReportFingerprintBuilder.Build(Consistent());
        var again = ReportFingerprintBuilder.Build(Consistent());
        Assert.Equal(first, again);

        // Same totals, money moved between two accounts: only the account hash changes.
        var moved = Consistent() with
        {
            TrialBalance = Consistent().TrialBalance! with
            {
                Rows = [Row("1100", "accounts_receivable", 250m), Row("1000", "bank", 50m), Row("2000", "accounts_payable", -120m), Row("3000", "equity", -180m)],
            },
        };
        var changed = ReportFingerprintBuilder.Build(moved).Except(first).ToArray();

        var line = Assert.Single(changed);
        Assert.StartsWith("C000001 tb.accounts ", line);
    }

    [Fact]
    public void ExpandedFingerprintListsEachRowInsteadOfAHash()
    {
        var hashed = ReportFingerprintBuilder.Build(Consistent());
        var expanded = ReportFingerprintBuilder.Build(Consistent(), expand: true);

        Assert.Equal(
            ["C000001 tb.accounts 1100=300.00", "C000001 tb.accounts 2000=-120.00", "C000001 tb.accounts 3000=-180.00"],
            expanded.Where(static l => l.StartsWith("C000001 tb.accounts ", StringComparison.Ordinal)));
        Assert.Equal(
            hashed.Where(static l => !l.Contains(".accounts ", StringComparison.Ordinal) && !l.Contains(".items ", StringComparison.Ordinal)),
            expanded.Where(static l => !l.Contains(".accounts ", StringComparison.Ordinal) && !l.Contains(".items ", StringComparison.Ordinal)));
    }

    [Fact]
    public void HashIgnoresRowOrder()
    {
        Assert.Equal(ReportFingerprintBuilder.Hash(["a=1", "b=2"]), ReportFingerprintBuilder.Hash(["b=2", "a=1"]));
        Assert.NotEqual(ReportFingerprintBuilder.Hash(["a=1", "b=2"]), ReportFingerprintBuilder.Hash(["a=2", "b=1"]));
    }

    private static CompanyReportSet Consistent() => new(
        "C000001",
        AsOf,
        new TrialBalanceReport
        {
            AsOfDate = AsOf,
            IsBalanced = true,
            TotalBalanceDebit = 300m,
            TotalBalanceCredit = 300m,
            Rows = [Row("1100", "accounts_receivable", 300m), Row("2000", "accounts_payable", -120m), Row("3000", "equity", -180m)],
        },
        new BalanceSheetReport { AsOfDate = AsOf, IsBalanced = true, TotalAssets = 300m, TotalLiabilitiesAndEquity = 300m, CurrentEarnings = 100m },
        new IncomeStatementReport { NetIncome = 100m },
        new IncomeStatementReport { NetIncome = 40m },
        new IncomeStatementReport { NetIncome = 60m },
        new IncomeStatementReport { NetIncome = 40m },
        new ArAgingReport { TotalOutstandingAmountBase = 300m },
        new ApAgingReport { TotalOutstandingAmountBase = 120m },
        new JournalReport { TotalDebit = 900m, TotalCredit = 900m });

    // Posted totals add up to 900 / 900 across the rows, matching the journal.
    private static TrialBalanceAccountBalance Row(string code, string detailType, decimal net) => new()
    {
        Code = code,
        DetailType = detailType,
        NetBalance = net,
        PostedDebitTotal = code switch { "1100" => 600m, "2000" => 100m, "3000" => 200m, _ => 0m },
        PostedCreditTotal = code switch { "1100" => 300m, "2000" => 220m, "3000" => 380m, _ => 0m },
    };
}
