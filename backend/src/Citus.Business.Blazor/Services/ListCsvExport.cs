using System.Globalization;
using Citus.Ui.Shared.Business;

namespace Citus.Business.Blazor.Services;

/// <summary>Projection inputs for the Invoices list CSV export.</summary>
public sealed record InvoiceCsvRow(
    string DisplayNumber,
    string CustomerName,
    DateOnly DocumentDate,
    DateOnly? DueDate,
    string Status,
    decimal TotalAmount,
    string Currency);

/// <summary>Projection inputs for the Bills list CSV export.</summary>
public sealed record BillCsvRow(
    string BillNumber,
    string VendorName,
    DateOnly BillDate,
    DateOnly DueDate,
    string Status,
    string? SourcePurchaseOrderNumber,
    decimal TotalAmount,
    string Currency);

/// <summary>Projection inputs for the Journal Entries list CSV export.</summary>
public sealed record JournalEntryCsvRow(
    string DisplayNumber,
    string SourceTypeLabel,
    DateOnly? EntryDate,
    string Status,
    decimal TotalDebit,
    decimal TotalCredit,
    string Currency);

/// <summary>
/// P1.4 read-only list bulk export (TRALANZ_PHASE1_DESIGN.md §6). Each method
/// turns the selected rows of a list grid into CSV text — no document state,
/// no server calls. Headers mirror the visible grid columns; dates are ISO
/// (yyyy-MM-dd) and amounts are invariant-culture fixed to the company money
/// precision so spreadsheet imports keep numeric cells parseable.
/// </summary>
public static class ListCsvExport
{
    public static readonly IReadOnlyList<string> InvoiceHeaders =
    [
        "Invoice", "Customer", "Document date", "Due date", "Status", "Total", "Currency"
    ];

    public static readonly IReadOnlyList<string> BillHeaders =
    [
        "Bill", "Vendor", "Bill date", "Due date", "Status", "Source PO", "Total", "Currency"
    ];

    public static readonly IReadOnlyList<string> JournalEntryHeaders =
    [
        "Journal entry", "Source", "Date", "Status", "Debit", "Credit", "Currency"
    ];

    public static string BuildInvoices(IEnumerable<InvoiceCsvRow> rows, int moneyDecimals = 2)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var decimals = MoneyFormat.Normalize(moneyDecimals);
        return CsvText.Build(InvoiceHeaders, rows.Select(row => new string?[]
        {
            row.DisplayNumber,
            row.CustomerName,
            IsoDate(row.DocumentDate),
            row.DueDate is { } due ? IsoDate(due) : string.Empty,
            row.Status,
            Amount(row.TotalAmount, decimals),
            row.Currency,
        }));
    }

    public static string BuildBills(IEnumerable<BillCsvRow> rows, int moneyDecimals = 2)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var decimals = MoneyFormat.Normalize(moneyDecimals);
        return CsvText.Build(BillHeaders, rows.Select(row => new string?[]
        {
            row.BillNumber,
            row.VendorName,
            IsoDate(row.BillDate),
            IsoDate(row.DueDate),
            row.Status,
            row.SourcePurchaseOrderNumber,
            Amount(row.TotalAmount, decimals),
            row.Currency,
        }));
    }

    public static string BuildJournalEntries(IEnumerable<JournalEntryCsvRow> rows, int moneyDecimals = 2)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var decimals = MoneyFormat.Normalize(moneyDecimals);
        return CsvText.Build(JournalEntryHeaders, rows.Select(row => new string?[]
        {
            row.DisplayNumber,
            row.SourceTypeLabel,
            row.EntryDate is { } entryDate ? IsoDate(entryDate) : string.Empty,
            row.Status,
            Amount(row.TotalDebit, decimals),
            Amount(row.TotalCredit, decimals),
            row.Currency,
        }));
    }

    /// <summary>Stable, sort-friendly file name; the caller supplies the local timestamp.</summary>
    public static string FileName(string prefix, DateTime localNow) =>
        $"{prefix}-{localNow:yyyyMMdd-HHmmss}.csv";

    private static string IsoDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Amount(decimal amount, int decimals) =>
        amount.ToString("F" + decimals, CultureInfo.InvariantCulture);
}
