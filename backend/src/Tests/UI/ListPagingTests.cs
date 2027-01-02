using System.Net;
using System.Text;
using Bunit;
using Citus.Business.Blazor.Components.Features.Bills;
using Citus.Business.Blazor.Components.Features.ChartOfAccounts;
using Citus.Business.Blazor.Components.Features.Counterparties;
using Citus.Business.Blazor.Components.Features.Invoices;
using Citus.Business.Blazor.Components.Features.JournalEntry;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Modules.UnitySearch.Blazor;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Patterns;
using Citus.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using SharedKernel.Identity;
using SharedKernel.Persistence;

namespace Tests.UI;

/// <summary>
/// P1.5 server-paging tests (TRALANZ_PHASE1_DESIGN.md §7): shared paging math,
/// the CitusPager footer, and the six list pages reading X-Total-Count and
/// requesting page/pageSize/q from the list endpoints.
/// </summary>
public sealed class ListPagingTests : BunitContext
{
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

    private const string BillsJson = """
        [
          {
            "id": "11111111-1111-1111-1111-111111111111",
            "companyId": "C000001",
            "entityNumber": "BILL-2026-0001",
            "billNumber": "BILL-2001",
            "vendorId": "22222222-2222-2222-2222-222222222222",
            "vendorName": "Vendor Co",
            "billDate": "2026-12-03",
            "dueDate": "2026-12-20",
            "status": "posted",
            "documentCurrencyCode": "USD",
            "totalAmount": 250.00,
            "sourcePurchaseOrderNumber": "PO-1042",
            "createdAt": "2026-12-03T10:00:00Z",
            "updatedAt": "2026-12-03T10:00:00Z"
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

    private const string AccountsJson = """
        [
          {
            "id": "51111111-1111-1111-1111-111111111111",
            "companyId": "C000001",
            "entityNumber": "EN202655101",
            "code": "1000",
            "name": "Cash",
            "rootType": "asset",
            "detailType": "cash",
            "isActive": true,
            "isSystem": false,
            "isSystemDefault": false,
            "currencyCode": "USD",
            "allowManualPosting": true,
            "createdAt": "2026-01-01T00:00:00Z",
            "updatedAt": "2026-01-01T00:00:00Z"
          }
        ]
        """;

    private const string CustomersJson = """
        [
          {
            "id": "61111111-1111-1111-1111-111111111111",
            "companyId": "C000001",
            "entityNumber": "EN202671101",
            "customerNumber": "CUS-000001",
            "displayName": "Acme, Inc.",
            "defaultCurrencyCode": "USD",
            "email": "ap@acme.test",
            "country": "Canada",
            "isActive": true,
            "createdAt": "2026-01-01T00:00:00Z",
            "updatedAt": "2026-01-01T00:00:00Z"
          }
        ]
        """;

    private const string VendorsJson = """
        [
          {
            "id": "71111111-1111-1111-1111-111111111111",
            "companyId": "C000001",
            "entityNumber": "EN202681101",
            "vendorNumber": "VEN-000001",
            "displayName": "Vendor Co",
            "defaultCurrencyCode": "USD",
            "email": "billing@vendor.test",
            "country": "Canada",
            "isActive": true,
            "createdAt": "2026-01-01T00:00:00Z",
            "updatedAt": "2026-01-01T00:00:00Z"
          }
        ]
        """;

    public ListPagingTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void ListPaging_ResolveDefaultsClampsAndNormalizes()
    {
        var defaults = ListPaging.Resolve(null, null, null, null);
        Assert.Equal(1, defaults.Page);
        Assert.Equal(ListPaging.DefaultPageSize, defaults.PageSize);
        Assert.Equal(0, defaults.Offset);
        Assert.Equal(ListPaging.DefaultPageSize, defaults.Limit);
        Assert.Null(defaults.Query);
        Assert.Null(defaults.Sort);

        var clamped = ListPaging.Resolve(page: 0, pageSize: 999, query: "  acme  ", sort: "  NAME ");
        Assert.Equal(1, clamped.Page);
        Assert.Equal(ListPaging.MaxPageSize, clamped.PageSize);
        Assert.Equal("acme", clamped.Query);
        Assert.Equal("name", clamped.Sort);

        var page3 = ListPaging.Resolve(page: 3, pageSize: 25, query: null, sort: null);
        Assert.Equal(3, page3.Page);
        Assert.Equal(25, page3.PageSize);
        Assert.Equal(50, page3.Offset);
        Assert.Equal(25, page3.Limit);
    }

    [Fact]
    public void ListPaging_ContainsPatternEscapesWildcards()
    {
        Assert.Equal("%50\\%\\_off\\\\x%", ListPaging.ContainsPattern("50%_off\\x"));
    }

    [Fact]
    public void CitusPager_RendersRangeAndRaisesPageChanged()
    {
        var requested = new List<int>();
        var cut = Render<CitusPager>(p => p
            .Add(c => c.Page, 1)
            .Add(c => c.PageSize, 50)
            .Add(c => c.Total, 120)
            .Add(c => c.PageChanged, page => requested.Add(page)));

        Assert.Contains("1–50 of 120", cut.Markup);
        Assert.Contains("Page 1 / 3", cut.Markup);

        var buttons = cut.FindAll(".citus-pager button");
        Assert.True(buttons[0].HasAttribute("disabled"));
        Assert.False(buttons[1].HasAttribute("disabled"));

        buttons[1].Click();
        Assert.Equal(new[] { 2 }, requested);

        var lastPage = Render<CitusPager>(p => p
            .Add(c => c.Page, 3)
            .Add(c => c.PageSize, 50)
            .Add(c => c.Total, 120));
        Assert.Contains("101–120 of 120", lastPage.Markup);
        Assert.Contains("Page 3 / 3", lastPage.Markup);
    }

    [Fact]
    public void InvoicesPage_RequestsServerPageAndAdvances()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return JsonResponse(InvoicesJson, total: 120);
        });

        var cut = Render<InvoicesPage>();
        cut.WaitForAssertion(() => Assert.Contains("INV-1001", cut.Markup));
        Assert.Contains("1–50 of 120", cut.Markup);
        Assert.Contains(requests, u => u.Contains("/accounting/invoices") && u.Contains("page=1") && u.Contains("pageSize=50"));

        cut.FindAll(".citus-pager button")[1].Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("/accounting/invoices") && u.Contains("page=2")));
        Assert.Contains("51–100 of 120", cut.Markup);
    }

    [Fact]
    public void BillsPage_SearchResetsToFirstPage()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return JsonResponse(BillsJson, total: 3);
        });

        var cut = Render<BillsPage>();
        cut.WaitForAssertion(() => Assert.Contains("BILL-2001", cut.Markup));
        Assert.Contains(requests, u => u.Contains("/accounting/ap/bills") && u.Contains("page=1"));

        cut.Find("input[data-citus-list-search='bills']").Change("acme");
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("q=acme") && u.Contains("page=1")));
        Assert.Contains("1–3 of 3", cut.Markup);
    }

    [Fact]
    public void JournalEntryPage_UsesPagedEndpointAndTotal()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/health", StringComparison.Ordinal))
            {
                return JsonResponse("{\"status\":\"ok\"}");
            }
            if (uri.AbsolutePath.Contains("/journal-entries", StringComparison.Ordinal))
            {
                requests.Add(uri.PathAndQuery);
                return JsonResponse(JournalEntriesJson, total: 120);
            }
            return JsonResponse("[]");
        });

        var cut = Render<JournalEntryPage>();
        cut.WaitForAssertion(() => Assert.Contains("JE-2026-0001", cut.Markup));
        Assert.Contains("1–50 of 120", cut.Markup);
        Assert.Contains(requests, u => u.Contains("page=1") && u.Contains("pageSize=50"));

        cut.FindAll(".citus-pager button")[1].Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("page=2")));
    }

    [Fact]
    public void JournalEntryPage_SortsByDateAndSendsFiltersWhilePaging()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/journal-entries", StringComparison.Ordinal))
            {
                requests.Add(Uri.UnescapeDataString(uri.PathAndQuery));
                return JsonResponse(JournalEntriesJson, total: 120);
            }
            return JsonResponse("[]");
        });

        var cut = Render<JournalEntryPage>();
        cut.WaitForAssertion(() => Assert.Contains("JE-2026-0001", cut.Markup));
        Assert.Contains("120 entries", cut.Markup);
        Assert.Contains("sort=date", requests[0]);

        cut.Find("input[type=search]").Input("rent");
        var selects = cut.FindAll("select");
        selects[0].Change("manual");
        selects[1].Change("voided");
        cut.FindAll("button").First(b => b.TextContent.Contains("Apply Filter")).Click();

        cut.WaitForAssertion(() => Assert.Contains(requests, u =>
            u.Contains("q=rent") && u.Contains("kind=manual") && u.Contains("status=voided") && u.Contains("page=1")));

        cut.FindAll(".citus-pager button")[1].Click();
        cut.WaitForAssertion(() => Assert.Contains(requests, u =>
            u.Contains("page=2") && u.Contains("kind=manual") && u.Contains("status=voided") && u.Contains("q=rent")));
    }

    [Fact]
    public void ChartOfAccountsPage_SeedGateUsesServerTotalZero()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/accounts", StringComparison.Ordinal))
            {
                requests.Add(uri.PathAndQuery);
                return JsonResponse("[]", total: 0);
            }
            return JsonResponse("[]");
        });

        var cut = Render<ChartOfAccountsPage>();
        cut.WaitForAssertion(() => Assert.Contains("Seed from template", cut.Markup));

        Assert.Contains(requests, u => u.Contains("page=1") && u.Contains("pageSize=50"));
        Assert.Contains(requests, u => u.Contains("page=1") && u.Contains("pageSize=1") && u.Contains("includeInactive=true"));
        Assert.Contains("No accounts yet", cut.Markup);
    }

    [Fact]
    public void ChartOfAccountsPage_HidesSeedButtonAndPagesAccounts()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("/accounts", StringComparison.Ordinal))
            {
                requests.Add(uri.PathAndQuery);
                return uri.Query.Contains("pageSize=1", StringComparison.Ordinal)
                    ? JsonResponse("[]", total: 5)
                    : JsonResponse(AccountsJson, total: 5);
            }
            return JsonResponse("[]");
        });

        var cut = Render<ChartOfAccountsPage>();
        cut.WaitForAssertion(() => Assert.Contains("1000", cut.Markup));
        Assert.DoesNotContain("Seed from template", cut.Markup);
        Assert.Contains("1–5 of 5", cut.Markup);

        cut.Find("input[data-citus-list-search='accounts']").Change("cash");
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("q=cash") && u.Contains("page=1")));
    }

    [Fact]
    public void CustomersPage_RequestsServerPageAndAdvances()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri.PathAndQuery);
            return uri.AbsolutePath.Contains("/customers", StringComparison.Ordinal)
                ? JsonResponse(CustomersJson, total: 120)
                : JsonResponse("[]");
        });

        var cut = Render<CustomersPage>();
        cut.WaitForAssertion(() => Assert.Contains("Acme, Inc.", cut.Markup));
        Assert.Contains("1–50 of 120", cut.Markup);
        Assert.Contains(requests, u => u.Contains("/accounting/customers") && u.Contains("page=1") && u.Contains("pageSize=50"));

        cut.FindAll(".citus-pager button")[1].Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("/accounting/customers") && u.Contains("page=2")));
    }

    [Fact]
    public void VendorsPage_RequestsServerPageAndSearch()
    {
        var requests = new List<string>();
        RegisterListServices(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri.PathAndQuery);
            return uri.AbsolutePath.Contains("/vendors", StringComparison.Ordinal)
                ? JsonResponse(VendorsJson, total: 3)
                : JsonResponse("[]");
        });

        var cut = Render<VendorsPage>();
        cut.WaitForAssertion(() => Assert.Contains("Vendor Co", cut.Markup));
        Assert.Contains("1–3 of 3", cut.Markup);
        Assert.Contains(requests, u => u.Contains("/accounting/vendors") && u.Contains("page=1") && u.Contains("pageSize=50"));

        cut.Find("input[data-citus-list-search='vendors']").Change("ven");
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("q=ven") && u.Contains("page=1")));
    }

    private void RegisterListServices(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var http = new HttpClient(new StubHandler(responder)) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Paging Tester",
                Email = "paging@example.test",
                Username = "paging"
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
        var customers = new CustomerClient(http, NullLogger<CustomerClient>.Instance);
        var vendors = new VendorClient(http, NullLogger<VendorClient>.Instance);
        Services.AddSingleton(customers);
        Services.AddSingleton(vendors);
        Services.AddSingleton(new AccountClient(http, NullLogger<AccountClient>.Instance));
        Services.AddSingleton(new BillClient(http, NullLogger<BillClient>.Instance));
        Services.AddSingleton(new InvoiceClient(http, NullLogger<InvoiceClient>.Instance));
        Services.AddSingleton(new AccountingHealthClient(http, NullLogger<AccountingHealthClient>.Instance));
        Services.AddSingleton(new JournalEntryReviewClient(http, NullLogger<JournalEntryReviewClient>.Instance));
        Services.AddSingleton(new PaymentTermClient(http, NullLogger<PaymentTermClient>.Instance));
        Services.AddSingleton(new CustomFieldClient(http, NullLogger<CustomFieldClient>.Instance));
        Services.AddSingleton(new UnitySearchPickerService(http, NullLogger<UnitySearchPickerService>.Instance));
        Services.AddSingleton(new BusinessWriteFlowClient(customers, vendors, http, NullLogger<BusinessWriteFlowClient>.Instance));
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new CitusToastService(sp.GetRequiredService<NotificationService>()));
    }

    private static HttpResponseMessage JsonResponse(string json, int? total = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (total is not null)
        {
            response.Headers.Add("X-Total-Count", total.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
