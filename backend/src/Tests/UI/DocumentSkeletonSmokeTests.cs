using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Citus.Business.Blazor.Components.Features.Expenses;
using Citus.Business.Blazor.Components.Features.JournalEntry;
using Citus.Business.Blazor.Components.Features.Payments;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Modules.UnitySearch.Blazor;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Journal;
using Citus.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// P1.2 document-skeleton convergence smoke tests (TRALANZ_PHASE1_DESIGN.md §5.1).
/// Renders the three pages moved onto the tz-doc canvas and asserts the
/// "no page carries both skeletons" rule: tz-doc toolbar + surface + action bar
/// present, zero citus-panel / citus-keyvalue / CitusPageHeader leftovers.
/// The pages talk to their HTTP clients, so the test wires stub clients over a
/// canned <see cref="HttpMessageHandler"/> — no network, no database.
/// </summary>
public sealed class DocumentSkeletonSmokeTests : BunitContext
{
    private static readonly Guid PurchaseOrderId = Guid.Parse("2f1d9a3e-0d6a-4f56-9b0e-7c6f3f9c9a10");
    private static readonly Guid JournalEntryId = Guid.Parse("6c2b0a54-8a19-4c1c-a0e1-2b8f5c7d4e33");

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public DocumentSkeletonSmokeTests()
    {
        // Radzen controls (date picker, drop down, numeric) call into the browser
        // on first render; the smoke only cares about markup, so let them no-op.
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private const string PurchaseOrderJson = """
        {
          "id": "2f1d9a3e-0d6a-4f56-9b0e-7c6f3f9c9a10",
          "purchaseOrderNumber": "PO-1042",
          "status": "draft",
          "vendorId": "3a0f7c64-2a8f-4b43-9a5a-1f2b3c4d5e6f",
          "vendorName": "Acme Supply",
          "orderDate": "2026-12-01",
          "transactionCurrencyCode": "USD",
          "taxMode": "exclusive",
          "totalAmount": 250.00,
          "lines": [
            {
              "sequence": 1,
              "description": "Paper",
              "quantity": 10,
              "unitPrice": 25,
              "expenseAccountId": "4b1f8d75-3b90-4c54-ab6b-2a3c4d5e6f70",
              "lineTotal": 250.00
            }
          ]
        }
        """;

    [Fact]
    public void ReceivePaymentPage_RendersTzDocShellWithoutPanelSkeleton()
    {
        RegisterServices(_ => JsonResponse("[]"));

        var cut = Render<ReceivePaymentPage>();
        cut.WaitForAssertion(() => Assert.Contains("tz-doc-editor-page", cut.Markup));

        Assert.Empty(cut.FindAll(".citus-panel"));
        Assert.Single(cut.FindAll(".tz-doc-toolbar"));
        Assert.Single(cut.FindAll(".tz-doc-surface"));
        Assert.NotNull(cut.Find(".tz-doc-action-bar"));
        Assert.Equal("Receive payment", cut.Find(".tz-doc-toolbar__title").TextContent.Trim());
        // Empty-customer initial state: grid shows the prompt, totals panel still renders.
        Assert.Contains("Pick a customer first", cut.Markup);
        Assert.Contains("tz-doc-totals-panel", cut.Markup);
        Assert.Equal("Post receive payment", cut.Find(".tz-doc-action-bar .citus-button--primary").TextContent.Trim());
        // Default disabled until customer + bank + applied total exist.
        Assert.True(cut.Find(".tz-doc-action-bar .citus-button--primary").HasAttribute("disabled"));
    }

    [Fact]
    public void ConvertToExpensePage_RendersTzDocShellWithPoFactsAndLines()
    {
        RegisterServices(request => request.RequestUri!.AbsolutePath.Contains("purchase-orders/", StringComparison.Ordinal)
            ? JsonResponse(PurchaseOrderJson)
            : JsonResponse("[]"));

        var cut = Render<ExpenseFromPurchaseOrderPage>(p => p.Add(x => x.PurchaseOrderId, PurchaseOrderId));
        cut.WaitForAssertion(() => Assert.Contains("PO-1042", cut.Markup));

        Assert.Empty(cut.FindAll(".citus-panel"));
        Assert.DoesNotContain("citus-keyvalue", cut.Markup);
        Assert.Single(cut.FindAll(".tz-doc-toolbar"));
        Assert.Equal(3, cut.FindAll(".tz-doc-region").Count);
        Assert.Contains("Acme Supply", cut.Markup);
        Assert.Contains("Paper", cut.Markup);
        Assert.Contains("Paid from (account)", cut.Markup);
        Assert.Equal("Convert to Expense", cut.Find(".tz-doc-action-bar .citus-button--primary").TextContent.Trim());
        // Cancel lives in the action bar's left cluster (replaces the old inline button row).
        Assert.Contains("Cancel", cut.Find(".tz-doc-action-bar__group").TextContent);
    }

    [Fact]
    public void JournalEntryReviewPage_RendersTzDocShellAndLifecycleActionBar()
    {
        var review = BuildPostedManualReview();
        var json = JsonSerializer.Serialize(review, WebJson);
        RegisterServices(_ => JsonResponse(json));

        var cut = Render<JournalEntryReviewPage>(p => p.Add(x => x.JournalEntryId, JournalEntryId));
        cut.WaitForAssertion(() => Assert.Contains("JE-2026-0001", cut.Markup));

        Assert.Empty(cut.FindAll(".citus-panel"));
        Assert.DoesNotContain("citus-keyvalue", cut.Markup);
        Assert.Contains("tz-doc-editor-page", cut.Markup);
        Assert.Single(cut.FindAll(".tz-doc-toolbar"));
        Assert.Contains("Read-only review", cut.Find(".tz-doc-toolbar").TextContent);
        // Stat cards stay as CitusStatCard atoms inside a tz-doc region.
        Assert.Equal(4, cut.FindAll(".citus-stat-card").Count);
        // Posted manual entry -> lifecycle actions render as the sticky tz-doc bar.
        var bar = cut.Find(".tz-doc-action-bar");
        Assert.Contains("Lifecycle actions", cut.Markup);
        Assert.Contains("Void", bar.TextContent);
        Assert.Contains("Edit", bar.TextContent);
        Assert.Contains("Cash", cut.Markup);
    }

    private const string TemplateJson = """
        [
          {
            "id": "6b0f8b58-3ec2-4b6e-8d4a-2f5a9c7e1b03",
            "companyId": "C000001",
            "name": "Monthly accrual",
            "description": "Accrue monthly expense",
            "lines": [
              {
                "lineNumber": 1,
                "accountId": "4b1f8d75-3b90-4c54-ab6b-2a3c4d5e6f70",
                "accountCode": "6000",
                "accountName": "Expense",
                "direction": "debit",
                "amountMode": "blank",
                "amount": 0,
                "description": "Accrual",
                "memo": ""
              }
            ],
            "isActive": true,
            "createdAt": "2026-12-29T00:00:00Z",
            "updatedAt": "2026-12-29T00:00:00Z"
          }
        ]
        """;

    private const string AccountsJson = """
        [
          {
            "id": "4b1f8d75-3b90-4c54-ab6b-2a3c4d5e6f70",
            "companyId": "C000001",
            "entityNumber": "ACC-1000",
            "code": "1000",
            "name": "Cash",
            "rootType": "asset",
            "detailType": "bank",
            "isActive": true,
            "isSystem": false,
            "isSystemDefault": false,
            "systemKey": null,
            "systemRole": null,
            "currencyCode": "USD",
            "allowManualPosting": true,
            "createdAt": "2026-12-29T00:00:00Z",
            "updatedAt": "2026-12-29T00:00:00Z"
          }
        ]
        """;

    [Fact]
    public void JournalEntryCreatePage_RendersQuickEntryToolbarAndHotkeyHandlers()
    {
        RegisterServices(request => request.RequestUri!.AbsolutePath.Contains("journal-entry-templates", StringComparison.Ordinal)
            ? JsonResponse(TemplateJson)
            : JsonResponse("[]"));

        var cut = Render<JournalEntryCreatePage>();
        cut.WaitForAssertion(() => Assert.Contains("Monthly accrual", cut.Markup));

        Assert.Contains("Repeat last entry", cut.Markup);
        Assert.Contains("Save as template", cut.Markup);
        Assert.Contains("Paste TSV", cut.Markup);
        Assert.Single(cut.FindAll("[data-citus-hotkey=\"add-line\"]"));
        Assert.Single(cut.FindAll("[data-citus-hotkey=\"save-draft\"]"));
        Assert.Equal("post", cut.Find(".tz-doc-action-bar .citus-button--primary").GetAttribute("data-citus-hotkey"));
        Assert.Equal(4, cut.FindAll(".citus-journal-lines__row").Count);
    }

    [Fact]
    public async Task JournalEntryCreatePage_PasteInvokable_KeepsUnmatchedRowHighlighted()
    {
        RegisterServices(request => request.RequestUri!.AbsolutePath.Contains("accounts", StringComparison.Ordinal)
            ? JsonResponse(AccountsJson)
            : JsonResponse("[]"));

        var cut = Render<JournalEntryCreatePage>();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".citus-journal-lines__row").Count));

        await cut.InvokeAsync(() => cut.Instance.OnJournalPaste("1000\t50\t\tCash\n9999\t\t50\tUnknown\n"));

        Assert.Contains("citus-journal-lines__row--problem", cut.Markup);
        Assert.Contains("account '9999' was not found", cut.Markup);
        Assert.Contains("nothing was auto-balanced", cut.Markup);
    }

    private static JournalEntryReviewSummary BuildPostedManualReview() => new()
    {
        Id = JournalEntryId,
        CompanyId = CompanyId.FromOrdinal(1),
        EntityNumber = "JE-2026-0001",
        DisplayNumber = "JE-2026-0001",
        Status = "posted",
        SourceType = "manual_journal",
        SourceTypeLabel = "Manual journal",
        SourceId = Guid.Parse("9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d"),
        TransactionCurrencyCode = "USD",
        BaseCurrencyCode = "USD",
        ExchangeRate = 1m,
        ExchangeRateDate = new DateOnly(2026, 12, 1),
        ExchangeRateSource = "base",
        EntryDate = new DateOnly(2026, 12, 1),
        PostedAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero),
        TotalTxDebit = 120.50m,
        TotalTxCredit = 120.50m,
        TotalDebit = 120.50m,
        TotalCredit = 120.50m,
        LineCount = 2,
        CreatedByUserId = UserId.FromOrdinal(1),
        Lines =
        [
            new JournalEntryReviewLineSummary
            {
                LineNumber = 1,
                AccountCode = "1000",
                AccountName = "Cash",
                RootType = "asset",
                DetailType = "bank",
                Description = "Opening float",
                TxDebit = 120.50m,
                Debit = 120.50m
            },
            new JournalEntryReviewLineSummary
            {
                LineNumber = 2,
                AccountCode = "4000",
                AccountName = "Sales",
                RootType = "income",
                DetailType = "sales",
                Description = "Opening float",
                TxCredit = 120.50m,
                Credit = 120.50m
            }
        ]
    };

    private void RegisterServices(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var http = new HttpClient(new StubHandler(responder)) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Smoke Tester",
                Email = "smoke@example.test",
                Username = "smoke"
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
        Services.AddSingleton(new OpenReceivablesClient(http, NullLogger<OpenReceivablesClient>.Instance));
        Services.AddSingleton(new PurchaseOrderClient(http, NullLogger<PurchaseOrderClient>.Instance));
        Services.AddSingleton(new ExpenseClient(http, NullLogger<ExpenseClient>.Instance));
        Services.AddSingleton(new JournalEntryReviewClient(http, NullLogger<JournalEntryReviewClient>.Instance));
        Services.AddSingleton(new JournalEntryTemplateClient(http, NullLogger<JournalEntryTemplateClient>.Instance));
        Services.AddSingleton(new TaxCodeSetClient(http, NullLogger<TaxCodeSetClient>.Instance));
        Services.AddSingleton(new CompanyCurrencyClient(http, NullLogger<CompanyCurrencyClient>.Instance));
        Services.AddSingleton(new UnitySearchPickerService(http, NullLogger<UnitySearchPickerService>.Instance));
        Services.AddSingleton(new BusinessWriteFlowClient(customers, vendors, http, NullLogger<BusinessWriteFlowClient>.Instance));
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new CitusToastService(sp.GetRequiredService<NotificationService>()));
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
