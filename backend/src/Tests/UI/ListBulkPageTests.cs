using System.Net;
using System.Text;
using Bunit;
using Citus.Business.Blazor.Components.Features.Bills;
using Citus.Business.Blazor.Components.Features.Invoices;
using Citus.Business.Blazor.Components.Features.JournalEntry;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// P1.4 page-level smoke tests (TRALANZ_PHASE1_DESIGN.md §6): each of the
/// three list pages renders a multi-select grid with the shared bulk bar,
/// exports the selected rows as CSV through the download bridge, clears the
/// selection on demand, and drops a stale selection after a reload.
/// </summary>
public sealed class ListBulkPageTests : BunitContext
{
    private const string BillsJson = """
        [
          {
            "id": "11111111-1111-1111-1111-111111111111",
            "companyId": "C000001",
            "entityNumber": "BILL-2026-0001",
            "billNumber": "BILL-2001",
            "vendorId": "22222222-2222-2222-2222-222222222222",
            "vendorName": "Vendor, Co",
            "billDate": "2026-12-03",
            "dueDate": "2026-12-20",
            "status": "posted",
            "documentCurrencyCode": "USD",
            "totalAmount": 250.00,
            "sourcePurchaseOrderNumber": "PO-1042",
            "createdAt": "2026-12-03T10:00:00Z",
            "updatedAt": "2026-12-03T10:00:00Z"
          },
          {
            "id": "11111111-1111-1111-1111-111111111112",
            "companyId": "C000001",
            "entityNumber": "BILL-2026-0002",
            "billNumber": "BILL-2002",
            "vendorId": "22222222-2222-2222-2222-222222222223",
            "vendorName": "No PO",
            "billDate": "2026-12-04",
            "dueDate": "2026-12-21",
            "status": "draft",
            "documentCurrencyCode": "EUR",
            "totalAmount": 45.50,
            "sourcePurchaseOrderNumber": null,
            "createdAt": "2026-12-04T10:00:00Z",
            "updatedAt": "2026-12-04T10:00:00Z"
          }
        ]
        """;

    private const string InvoicesJson = """
        [
          {
            "id": "21111111-1111-1111-1111-111111111111",
            "entityNumber": "INV-2026-0001",
            "displayNumber": "INV-1001",
            "status": "posted",
            "invoiceDate": "2026-12-01",
            "dueDate": "2026-12-31",
            "customerId": "22222222-2222-2222-2222-222222222222",
            "customerName": "Acme, Inc.",
            "transactionCurrencyCode": "USD",
            "totalAmount": 1234.50,
            "postedAt": "2026-12-01T09:00:00Z",
            "customerPoNumber": "PO-9",
            "salesOrderId": null
          }
        ]
        """;

    private const string JournalEntriesJson = """
        [
          {
            "id": "31111111-1111-1111-1111-111111111111",
            "companyId": "C000001",
            "entityNumber": "JE-2026-0001",
            "displayNumber": "JE-2026-0001",
            "status": "posted",
            "sourceType": "manual_journal",
            "sourceTypeLabel": "Manual journal",
            "sourceId": "41111111-1111-1111-1111-111111111111",
            "transactionCurrencyCode": "USD",
            "baseCurrencyCode": "USD",
            "totalTxDebit": 120.50,
            "totalTxCredit": 120.50,
            "entryDate": "2026-12-01"
          }
        ]
        """;

    public ListBulkPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void BillsPage_SelectRowExportsCsvAndClears()
    {
        RegisterServices(request => JsonResponse(
            request.RequestUri!.AbsolutePath.Contains("/health", StringComparison.Ordinal)
                ? "{\"status\":\"ok\"}"
                : BillsJson));
        var download = JSInterop.SetupVoid("citusDownloads.saveTextFile", _ => true);

        var cut = Render<BillsPage>();
        cut.WaitForAssertion(() => Assert.Contains("BILL-2001", cut.Markup));

        Assert.Empty(cut.FindAll(".citus-bulk-bar"));
        Assert.Single(cut.FindAll("thead input[type=\"checkbox\"]"));
        Assert.Equal(2, cut.FindAll("tbody input[type=\"checkbox\"]").Count);

        cut.FindAll("tbody input[type=\"checkbox\"]")[0].Change(true);
        cut.WaitForAssertion(() => Assert.Contains("1 selected", cut.Markup));

        // First bulk-bar button = Export CSV, second = Clear.
        cut.FindAll(".citus-bulk-bar button")[0].Click();

        var invocation = Assert.Single(download.Invocations);
        var fileName = Assert.IsType<string>(invocation.Arguments[0]);
        Assert.StartsWith("bills-", fileName);
        Assert.EndsWith(".csv", fileName);
        Assert.Equal("text/csv;charset=utf-8", invocation.Arguments[2]);
        Assert.Equal(
            "Bill,Vendor,Bill date,Due date,Status,Source PO,Total,Currency\r\n" +
            "BILL-2001,\"Vendor, Co\",2026-12-03,2026-12-20,posted,PO-1042,250.00,USD\r\n",
            invocation.Arguments[1]);

        cut.FindAll(".citus-bulk-bar button")[1].Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".citus-bulk-bar")));
    }

    [Fact]
    public void BillsPage_ReloadDropsStaleSelection()
    {
        RegisterServices(request => JsonResponse(
            request.RequestUri!.AbsolutePath.Contains("/health", StringComparison.Ordinal)
                ? "{\"status\":\"ok\"}"
                : BillsJson));

        var cut = Render<BillsPage>();
        cut.WaitForAssertion(() => Assert.Contains("BILL-2001", cut.Markup));

        cut.FindAll("tbody input[type=\"checkbox\"]")[0].Change(true);
        cut.WaitForAssertion(() => Assert.Contains("1 selected", cut.Markup));

        // "Show drafts" lives in the section header; toggling it reloads the list.
        cut.Find("label.inline-flex input[type=\"checkbox\"]").Change(false);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".citus-bulk-bar")));
        Assert.Empty(cut.FindAll("tbody tr.rz-state-highlight"));
        Assert.Empty(cut.FindAll("tbody input[type=\"checkbox\"]:checked"));
    }

    [Fact]
    public void InvoicesPage_SelectRowExportsCsvAndClears()
    {
        RegisterServices(request => JsonResponse(
            request.RequestUri!.AbsolutePath.Contains("/health", StringComparison.Ordinal)
                ? "{\"status\":\"ok\"}"
                : InvoicesJson));
        var download = JSInterop.SetupVoid("citusDownloads.saveTextFile", _ => true);

        var cut = Render<InvoicesPage>();
        cut.WaitForAssertion(() => Assert.Contains("INV-1001", cut.Markup));

        Assert.Empty(cut.FindAll(".citus-bulk-bar"));
        Assert.Single(cut.FindAll("thead input[type=\"checkbox\"]"));

        cut.FindAll("tbody input[type=\"checkbox\"]")[0].Change(true);
        cut.WaitForAssertion(() => Assert.Contains("1 selected", cut.Markup));

        cut.FindAll(".citus-bulk-bar button")[0].Click();

        var invocation = Assert.Single(download.Invocations);
        var fileName = Assert.IsType<string>(invocation.Arguments[0]);
        Assert.StartsWith("invoices-", fileName);
        Assert.Equal(
            "Invoice,Customer,Document date,Due date,Status,Total,Currency\r\n" +
            "INV-1001,\"Acme, Inc.\",2026-12-01,2026-12-31,posted,1234.50,USD\r\n",
            invocation.Arguments[1]);

        cut.FindAll(".citus-bulk-bar button")[1].Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".citus-bulk-bar")));
    }

    [Fact]
    public void JournalEntryPage_SelectRowExportsCsvAndClears()
    {
        RegisterServices(request => JsonResponse(
            request.RequestUri!.AbsolutePath.Contains("/health", StringComparison.Ordinal)
                ? "{\"status\":\"ok\"}"
                : JournalEntriesJson));
        var download = JSInterop.SetupVoid("citusDownloads.saveTextFile", _ => true);

        var cut = Render<JournalEntryPage>();
        cut.WaitForAssertion(() => Assert.Contains("JE-2026-0001", cut.Markup));

        Assert.Empty(cut.FindAll(".citus-bulk-bar"));
        Assert.Single(cut.FindAll("thead input[type=\"checkbox\"]"));

        cut.FindAll("tbody input[type=\"checkbox\"]")[0].Change(true);
        cut.WaitForAssertion(() => Assert.Contains("1 selected", cut.Markup));

        cut.FindAll(".citus-bulk-bar button")[0].Click();

        var invocation = Assert.Single(download.Invocations);
        var fileName = Assert.IsType<string>(invocation.Arguments[0]);
        Assert.StartsWith("journal-entries-", fileName);
        Assert.Equal(
            "Journal entry,Source,Date,Status,Debit,Credit,Currency\r\n" +
            "JE-2026-0001,Manual journal,2026-12-01,posted,120.50,120.50,USD\r\n",
            invocation.Arguments[1]);

        cut.FindAll(".citus-bulk-bar button")[1].Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".citus-bulk-bar")));
    }

    private void RegisterServices(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var http = new HttpClient(new StubHandler(responder)) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Bulk Tester",
                Email = "bulk@example.test",
                Username = "bulk"
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Phase One Co",
                BaseCurrencyCode = "USD",
                MultiCurrencyEnabled = false
            }
        });

        Services.AddSingleton(shell);
        Services.AddSingleton(new CompanyDictionaryCache(shell));
        Services.AddSingleton(http);
        Services.AddSingleton(new BillClient(http, NullLogger<BillClient>.Instance));
        Services.AddSingleton(new InvoiceClient(http, NullLogger<InvoiceClient>.Instance));
        Services.AddSingleton(new AccountingHealthClient(http, NullLogger<AccountingHealthClient>.Instance));
        Services.AddSingleton(new JournalEntryReviewClient(http, NullLogger<JournalEntryReviewClient>.Instance));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
