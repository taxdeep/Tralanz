using Bunit;
using Citus.Business.Blazor.Services;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Patterns;
using Microsoft.AspNetCore.Components;

namespace Tests.UI;

/// <summary>
/// P1.4 read-only list bulk export tests (TRALANZ_PHASE1_DESIGN.md §6).
/// The CSV projection is a pure function set, so the export contract is
/// pinned without a browser; the bulk bar is a small shared atom-style
/// component rendered with the same markup the list pages previously
/// duplicated.
/// </summary>
public sealed class ListBulkExportTests : BunitContext
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("Plain", "Plain")]
    [InlineData("A,B", "\"A,B\"")]
    [InlineData("He said \"hi\"", "\"He said \"\"hi\"\"\"")]
    [InlineData("line\nbreak", "\"line\nbreak\"")]
    [InlineData("carriage\rreturn", "\"carriage\rreturn\"")]
    public void CsvText_Escape_QuotesOnlyWhenRequired(string? value, string expected)
    {
        Assert.Equal(expected, CsvText.Escape(value));
    }

    [Fact]
    public void CsvText_Build_EmitsHeaderAndRowsWithCrLf()
    {
        var csv = CsvText.Build(["A", "B"], [
            new string?[] { "1", "two, three" },
            new string?[] { null, "\"q\"" },
        ]);

        Assert.Equal("A,B\r\n1,\"two, three\"\r\n,\"\"\"q\"\"\"\r\n", csv);
    }

    [Fact]
    public void BuildInvoices_ProjectsVisibleColumnsEscapesAndHonorsCompanyPrecision()
    {
        var csv = ListCsvExport.BuildInvoices([
            new InvoiceCsvRow("INV-1001", "Acme, Inc.", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "posted", 1234.5m, "USD"),
            new InvoiceCsvRow("INV-1002", "Globex \"North\"", new DateOnly(2026, 12, 2), null, "draft", 99.125m, "CAD"),
        ], moneyDecimals: 3);

        var lines = csv.Split(CsvText.LineEnding);
        Assert.Equal(4, lines.Length); // header + 2 rows + trailing empty after final CRLF
        Assert.Equal("Invoice,Customer,Document date,Due date,Status,Total,Currency", lines[0]);
        Assert.Equal("INV-1001,\"Acme, Inc.\",2026-12-01,2026-12-31,posted,1234.500,USD", lines[1]);
        Assert.Equal("INV-1002,\"Globex \"\"North\"\"\",2026-12-02,,draft,99.125,CAD", lines[2]);
        Assert.Equal(string.Empty, lines[3]);
    }

    [Fact]
    public void BuildBills_ProjectsVisibleColumnsAndBlanksMissingSourcePo()
    {
        var csv = ListCsvExport.BuildBills([
            new BillCsvRow("BILL-2001", "Vendor, Co", new DateOnly(2026, 12, 3), new DateOnly(2026, 12, 20), "posted", "PO-1042", 250m, "USD"),
            new BillCsvRow("BILL-2002", "No PO", new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 21), "draft", null, 45.5m, "EUR"),
        ]);

        var lines = csv.Split(CsvText.LineEnding);
        Assert.Equal("Bill,Vendor,Bill date,Due date,Status,Source PO,Total,Currency", lines[0]);
        Assert.Equal("BILL-2001,\"Vendor, Co\",2026-12-03,2026-12-20,posted,PO-1042,250.00,USD", lines[1]);
        Assert.Equal("BILL-2002,No PO,2026-12-04,2026-12-21,draft,,45.50,EUR", lines[2]);
    }

    [Fact]
    public void BuildJournalEntries_ProjectsTransactionAmountsAndSourceLabel()
    {
        var csv = ListCsvExport.BuildJournalEntries([
            new JournalEntryCsvRow("JE-2026-0001", "Manual journal", new DateOnly(2026, 12, 1), "posted", 120.5m, 120.5m, "USD"),
            new JournalEntryCsvRow("JE-2026-0002", "Bill", new DateOnly(2026, 12, 2), "voided", 0m, 0m, "USD"),
        ]);

        var lines = csv.Split(CsvText.LineEnding);
        Assert.Equal("Journal entry,Source,Date,Status,Debit,Credit,Currency", lines[0]);
        Assert.Equal("JE-2026-0001,Manual journal,2026-12-01,posted,120.50,120.50,USD", lines[1]);
        Assert.Equal("JE-2026-0002,Bill,2026-12-02,voided,0.00,0.00,USD", lines[2]);
    }

    [Fact]
    public void ListCsvExport_PreservesSelectionOrder()
    {
        var csv = ListCsvExport.BuildBills([
            new BillCsvRow("BILL-2002", "Second", new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 21), "posted", null, 2m, "USD"),
            new BillCsvRow("BILL-2001", "First", new DateOnly(2026, 12, 3), new DateOnly(2026, 12, 20), "posted", null, 1m, "USD"),
        ]);

        var lines = csv.Split(CsvText.LineEnding);
        Assert.StartsWith("BILL-2002,", lines[1]);
        Assert.StartsWith("BILL-2001,", lines[2]);
    }

    [Fact]
    public void ListCsvExport_FileName_IsSortableAndTimestamped()
    {
        var stamp = new DateTime(2026, 12, 29, 10, 30, 5);

        Assert.Equal("invoices-20261229-103005.csv", ListCsvExport.FileName("invoices", stamp));
        Assert.Equal("bills-20261229-103005.csv", ListCsvExport.FileName("bills", stamp));
        Assert.Equal("journal-entries-20261229-103005.csv", ListCsvExport.FileName("journal-entries", stamp));
    }

    [Fact]
    public void CitusBulkBar_RendersNothingWithoutSelection()
    {
        var cut = Render<CitusBulkBar>(p => p.Add(x => x.SelectedCount, 0));

        Assert.Empty(cut.FindAll(".citus-bulk-bar"));
    }

    [Fact]
    public void CitusBulkBar_ShowsCountAndRaisesExportAndClear()
    {
        var exported = 0;
        var cleared = 0;

        var cut = Render<CitusBulkBar>(p => p
            .Add(x => x.SelectedCount, 2)
            .Add(x => x.OnExport, EventCallback.Factory.Create(this, () => exported++))
            .Add(x => x.OnClear, EventCallback.Factory.Create(this, () => cleared++)));

        var bar = cut.Find(".citus-bulk-bar");
        Assert.Contains("2 selected", bar.TextContent);

        var buttons = cut.FindAll(".citus-bulk-bar button");
        Assert.Equal(2, buttons.Count);
        Assert.Contains("Export CSV", buttons[0].TextContent);
        Assert.Contains("Clear", buttons[1].TextContent);

        buttons[0].Click();
        buttons[1].Click();

        Assert.Equal(1, exported);
        Assert.Equal(1, cleared);
    }

    [Fact]
    public void CitusBulkBar_CustomExportLabel_IsRendered()
    {
        var cut = Render<CitusBulkBar>(p => p
            .Add(x => x.SelectedCount, 1)
            .Add(x => x.ExportLabel, "Export selected bills"));

        Assert.Contains("Export selected bills", cut.Find(".citus-bulk-bar").TextContent);
    }
}
