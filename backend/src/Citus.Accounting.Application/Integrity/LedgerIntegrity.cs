using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Citus.Accounting.Application.Queries;

namespace Citus.Accounting.Application.Integrity;

public enum IntegritySeverity
{
    /// <summary>The books contradict themselves (unbalanced entry, reports that disagree).</summary>
    Error,

    /// <summary>A sub-ledger or data-quality gap worth reviewing; the ledger itself is consistent.</summary>
    Warning,
}

/// <summary>One finding of the integrity check. <paramref name="Subject"/> names the entry, account or report.</summary>
public sealed record IntegrityIssue(
    string CompanyId,
    string Check,
    IntegritySeverity Severity,
    string Subject,
    string Detail,
    decimal? Difference = null);

/// <summary>The reports one company produces for one cut-off date, as the app renders them.</summary>
public sealed record CompanyReportSet(
    string CompanyId,
    DateOnly AsOfDate,
    TrialBalanceReport? TrialBalance,
    BalanceSheetReport? BalanceSheet,
    IncomeStatementReport? IncomeStatementToDate,
    IncomeStatementReport? IncomeStatementYearToDate,
    IncomeStatementReport? IncomeStatementPriorYear,
    IncomeStatementReport? CashIncomeStatementYearToDate,
    ArAgingReport? ArAging,
    ApAgingReport? ApAging,
    JournalReport? JournalToDate);

/// <summary>
/// Cross-report rules: figures that two reports both show must agree. Each
/// rule compares outputs of the real report code, so a change in one report's
/// logic that the other does not share shows up here.
/// </summary>
public static class ReportConsistencyRules
{
    /// <summary>Amounts are stored at 6 decimals and shown at 2; anything under half a cent is rounding.</summary>
    public const decimal Tolerance = 0.005m;

    public static IReadOnlyList<IntegrityIssue> Evaluate(CompanyReportSet set)
    {
        var issues = new List<IntegrityIssue>();
        var company = set.CompanyId;

        if (set.TrialBalance is { } tb && !tb.IsBalanced)
        {
            issues.Add(new(company, "trial_balance_unbalanced", IntegritySeverity.Error, "Trial Balance",
                $"Debit {Money(tb.TotalBalanceDebit)} vs credit {Money(tb.TotalBalanceCredit)} as of {set.AsOfDate:yyyy-MM-dd}.",
                tb.TotalBalanceDebit - tb.TotalBalanceCredit));
        }

        if (set.BalanceSheet is { } bs && !bs.IsBalanced)
        {
            issues.Add(new(company, "balance_sheet_unbalanced", IntegritySeverity.Error, "Balance Sheet",
                $"Assets {Money(bs.TotalAssets)} vs liabilities and equity {Money(bs.TotalLiabilitiesAndEquity)} as of {set.AsOfDate:yyyy-MM-dd}.",
                bs.TotalAssets - bs.TotalLiabilitiesAndEquity));
        }

        if (set.BalanceSheet is { } sheet && set.IncomeStatementToDate is { } pl
            && Math.Abs(sheet.CurrentEarnings - pl.NetIncome) >= Tolerance)
        {
            issues.Add(new(company, "current_earnings_mismatch", IntegritySeverity.Error, "Balance Sheet vs Profit and Loss",
                $"Balance Sheet current earnings {Money(sheet.CurrentEarnings)} vs Profit and Loss net income to date {Money(pl.NetIncome)}.",
                sheet.CurrentEarnings - pl.NetIncome));
        }

        if (set.TrialBalance is { } trial && set.JournalToDate is { } journal)
        {
            var tbDebit = trial.Rows.Sum(static r => r.PostedDebitTotal);
            var tbCredit = trial.Rows.Sum(static r => r.PostedCreditTotal);
            if (Math.Abs(tbDebit - journal.TotalDebit) >= Tolerance || Math.Abs(tbCredit - journal.TotalCredit) >= Tolerance)
            {
                issues.Add(new(company, "journal_vs_trial_balance", IntegritySeverity.Error, "Journal vs Trial Balance",
                    $"Journal debits {Money(journal.TotalDebit)} / credits {Money(journal.TotalCredit)} vs Trial Balance postings {Money(tbDebit)} / {Money(tbCredit)}.",
                    journal.TotalDebit - tbDebit));
            }
        }

        if (set.TrialBalance is { } balances)
        {
            if (set.ArAging is { } ar)
            {
                var gl = balances.Rows.Where(static r => r.DetailType == "accounts_receivable").Sum(static r => r.NetBalance);
                AddSubledgerIssue(issues, company, "ar_subledger_vs_gl", "A/R Aging vs receivable accounts", ar.TotalOutstandingAmountBase, gl);
            }

            if (set.ApAging is { } ap)
            {
                var gl = -balances.Rows.Where(static r => r.DetailType == "accounts_payable").Sum(static r => r.NetBalance);
                AddSubledgerIssue(issues, company, "ap_subledger_vs_gl", "A/P Aging vs payable accounts", ap.TotalOutstandingAmountBase, gl);
            }
        }

        return issues;
    }

    private static void AddSubledgerIssue(List<IntegrityIssue> issues, string company, string check, string subject, decimal aging, decimal ledger)
    {
        if (Math.Abs(aging - ledger) < Tolerance)
        {
            return;
        }

        issues.Add(new(company, check, IntegritySeverity.Warning, subject,
            $"Aging total {Money(aging)} vs control-account balance {Money(ledger)}. Balances posted without open items (imports, manual entries) do not appear in aging.",
            aging - ledger));
    }

    internal static string Money(decimal value) => value.ToString("#,##0.00", CultureInfo.InvariantCulture);
}

/// <summary>
/// A deterministic, line-per-figure summary of a company's reports. Two runs
/// over the same data must produce identical text; a deploy compares the
/// output of the old and new release to catch report logic that changed.
/// </summary>
public static class ReportFingerprintBuilder
{
    /// <param name="expand">
    /// When true, per-row sets are written one line per row instead of as a
    /// hash, so a golden-dataset diff shows exactly which figure moved.
    /// </param>
    public static IReadOnlyList<string> Build(CompanyReportSet set, bool expand = false)
    {
        var lines = new List<string>();
        void Add(string key, object? value) => lines.Add($"{set.CompanyId} {key} {Format(value)}");
        void AddSet(string key, IEnumerable<string> hashed, IEnumerable<string>? expanded = null)
        {
            if (!expand)
            {
                Add(key, Hash(hashed));
                return;
            }

            foreach (var entry in (expanded ?? hashed).OrderBy(static e => e, StringComparer.Ordinal))
            {
                Add(key, entry);
            }
        }

        if (set.TrialBalance is { } tb)
        {
            Add("tb.account_count", tb.AccountCount);
            Add("tb.total_debit", tb.TotalBalanceDebit);
            Add("tb.total_credit", tb.TotalBalanceCredit);
            AddSet("tb.accounts", tb.Rows.Select(static r => $"{r.Code}={Format(r.NetBalance)}"));
        }

        if (set.BalanceSheet is { } bs)
        {
            Add("bs.total_assets", bs.TotalAssets);
            Add("bs.total_liabilities", bs.TotalLiabilities);
            Add("bs.total_equity", bs.TotalEquity);
            Add("bs.current_earnings", bs.CurrentEarnings);
            AddSet("bs.accounts", bs.AssetRows.Concat(bs.LiabilityRows).Concat(bs.EquityRows)
                .Select(static r => $"{r.Code}={Format(r.DisplayAmount)}"));
        }

        AddIncome("pl.to_date", set.IncomeStatementToDate);
        AddIncome("pl.ytd", set.IncomeStatementYearToDate);
        AddIncome("pl.prior_year", set.IncomeStatementPriorYear);
        AddIncome("pl.cash_ytd", set.CashIncomeStatementYearToDate);

        if (set.ArAging is { } ar)
        {
            AddAging("ar", ar.OpenItemCount, ar.CurrentAmountBase, ar.Days1To30AmountBase, ar.Days31To60AmountBase,
                ar.Days61To90AmountBase, ar.DaysOver90AmountBase, ar.TotalOutstandingAmountBase,
                ar.DetailRows.Select(static r => $"{r.OpenItemId:N}={Format(r.SignedOpenAmountBase)}/{Format(r.SignedOpenAmountTx)}/{r.AgingBucket}"),
                ar.DetailRows.Select(static r => $"{r.DisplayNumber} {r.CustomerDisplayName}={Format(r.SignedOpenAmountBase)}/{Format(r.SignedOpenAmountTx)} {r.DocumentCurrencyCode}/{r.AgingBucket}"));
        }

        if (set.ApAging is { } ap)
        {
            AddAging("ap", ap.OpenItemCount, ap.CurrentAmountBase, ap.Days1To30AmountBase, ap.Days31To60AmountBase,
                ap.Days61To90AmountBase, ap.DaysOver90AmountBase, ap.TotalOutstandingAmountBase,
                ap.DetailRows.Select(static r => $"{r.OpenItemId:N}={Format(r.SignedOpenAmountBase)}/{Format(r.SignedOpenAmountTx)}/{r.AgingBucket}"),
                ap.DetailRows.Select(static r => $"{r.DisplayNumber} {r.VendorDisplayName}={Format(r.SignedOpenAmountBase)}/{Format(r.SignedOpenAmountTx)} {r.DocumentCurrencyCode}/{r.AgingBucket}"));
        }

        if (set.JournalToDate is { } journal)
        {
            Add("journal.entry_count", journal.EntryCount);
            Add("journal.line_count", journal.LineCount);
            Add("journal.total_debit", journal.TotalDebit);
            Add("journal.total_credit", journal.TotalCredit);
        }

        return lines;

        void AddIncome(string prefix, IncomeStatementReport? pl)
        {
            if (pl is null)
            {
                return;
            }

            Add($"{prefix}.revenue", pl.TotalRevenue);
            Add($"{prefix}.cost_of_sales", pl.TotalCostOfSales);
            Add($"{prefix}.expenses", pl.TotalExpenses);
            Add($"{prefix}.net_income", pl.NetIncome);
            AddSet($"{prefix}.accounts", pl.RevenueRows.Concat(pl.CostOfSalesRows).Concat(pl.ExpenseRows)
                .Select(static r => $"{r.Code}={Format(r.DisplayAmount)}"));
        }

        void AddAging(string prefix, int count, decimal current, decimal d30, decimal d60, decimal d90, decimal over90, decimal total, IEnumerable<string> items, IEnumerable<string> readableItems)
        {
            Add($"{prefix}.open_item_count", count);
            Add($"{prefix}.buckets", string.Join('/', new[] { current, d30, d60, d90, over90 }.Select(v => Format(v))));
            Add($"{prefix}.total", total);
            AddSet($"{prefix}.items", items, readableItems);
        }
    }

    /// <summary>Order-independent hash of the given entries (16 hex chars).</summary>
    public static string Hash(IEnumerable<string> entries)
    {
        var text = string.Join('\n', entries.OrderBy(static e => e, StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    private static string Format(object? value) => value switch
    {
        null => "-",
        decimal d => d.ToString("0.00####", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "-",
    };
}
