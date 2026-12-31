using System.Reflection;
using System.Text.RegularExpressions;
using Citus.Business.Blazor.Navigation;
using Citus.Platform.Core.Modules;
using Citus.Ui.Shared.Navigation;
using Microsoft.AspNetCore.Components;

namespace Citus.Business.Blazor.Tests;

/// <summary>
/// Guards the navigation catalog (TRALANZ_SECONDARY_NAVIGATION_DESIGN.md
/// appendix A): every routable page belongs to the expected module, so a new
/// page cannot ship without a navigation home and no existing page loses its
/// place when the catalog changes.
/// </summary>
public sealed class BusinessNavigationCatalogTests
{
    private const string SampleId = "00000000-0000-0000-0000-000000000001";

    // Every @page template → owning module key (null = intentionally module-less).
    private static readonly Dictionary<string, string?> ExpectedModuleByTemplate = new(StringComparer.Ordinal)
    {
        ["/"] = null,
        ["/login"] = null,
        ["/forgot-password"] = null,
        ["/reset-password"] = null,
        ["/error"] = null,
        ["/not-found"] = null,
        ["/preview"] = null,
        ["/session"] = null,
        ["/account/profile"] = null,
        ["/account/companies"] = null,
        ["/documents/{SourceType}/{DocumentId:guid}"] = null, // resolved per source type, see DocumentReviewRoutesFollowTheirSourceType

        ["/dashboard"] = "dashboard",

        ["/sales-overview"] = "sales",
        ["/customers"] = "sales",
        ["/customers/{CustomerId:guid}"] = "sales",
        ["/quotes"] = "sales",
        ["/quotes/new"] = "sales",
        ["/quotes/{QuoteId:guid}"] = "sales",
        ["/quotes/{QuoteId:guid}/edit"] = "sales",
        ["/sales-orders"] = "sales",
        ["/sales-orders/new"] = "sales",
        ["/sales-orders/{SalesOrderId:guid}"] = "sales",
        ["/sales-orders/{SalesOrderId:guid}/edit"] = "sales",
        ["/invoices"] = "sales",
        ["/invoices/new"] = "sales",
        ["/invoices/{InvoiceId:guid}"] = "sales",
        ["/invoices/{InvoiceId:guid}/edit"] = "sales",
        ["/receive-payment"] = "sales",
        ["/sales-receipts"] = "sales",
        ["/sales-receipts/new"] = "sales",
        ["/sales-receipts/{ReceiptId:guid}"] = "sales",
        ["/credit-memos"] = "sales",
        ["/credit-memos/new"] = "sales",
        ["/credit-memos/{MemoId:guid}"] = "sales",
        ["/refund-receipts"] = "sales",
        ["/refund-receipts/new"] = "sales",
        ["/refund-receipts/{RefundId:guid}"] = "sales",

        ["/expense-overview"] = "purchases",
        ["/vendors"] = "purchases",
        ["/vendors/{VendorId:guid}"] = "purchases",
        ["/purchase-orders"] = "purchases",
        ["/purchase-orders/new"] = "purchases",
        ["/purchase-orders/{PurchaseOrderId:guid}"] = "purchases",
        ["/purchase-orders/{PurchaseOrderId:guid}/edit"] = "purchases",
        ["/purchase-orders/{PurchaseOrderId:guid}/convert-to-expense"] = "purchases",
        ["/bills"] = "purchases",
        ["/bills/new"] = "purchases",
        ["/bills/{BillId:guid}"] = "purchases",
        ["/bills/{BillId:guid}/edit"] = "purchases",
        ["/pay-bills"] = "purchases",
        ["/expenses"] = "purchases",
        ["/expenses/new"] = "purchases",
        ["/expenses/{ExpenseId:guid}"] = "purchases",
        ["/vendor-credits"] = "purchases",
        ["/vendor-credits/new"] = "purchases",
        ["/vendor-credits/{CreditId:guid}"] = "purchases",

        ["/banking/register"] = "banking",
        ["/banking/register/{AccountIdRaw}"] = "banking",
        ["/banking/register/{AccountIdRaw}/reconcile"] = "banking",
        ["/reconciliation"] = "banking",
        ["/banking/reconciliation/draft/{DraftIdRaw}"] = "banking",
        ["/banking/reconciliation/{ReconciliationIdRaw}/report"] = "banking",
        ["/bank-deposits"] = "banking",
        ["/bank-deposits/new"] = "banking",
        ["/bank-deposits/{DepositId:guid}"] = "banking",
        ["/bank-transfers"] = "banking",
        ["/bank-transfers/new"] = "banking",
        ["/bank-transfers/{TransferId:guid}"] = "banking",

        ["/chart-of-accounts"] = "accounting",
        ["/journal-entry"] = "accounting",
        ["/journal-entry/new"] = "accounting",
        ["/journal-entry/review/{JournalEntryId:guid}"] = "accounting",
        ["/tax-returns"] = "accounting",
        ["/tax-returns/{ReturnId:guid}"] = "accounting",
        ["/tax-return"] = "accounting",
        ["/settings/tax-return"] = "accounting",
        ["/settings/accounting-periods"] = "accounting",
        ["/settings/year-end-pre-close"] = "accounting",

        ["/reports"] = "reports",
        ["/reports/{ReportKey}"] = "reports",

        ["/items"] = "inventory",
        ["/company/warehouses"] = "inventory",
        ["/company/inventory/activate"] = "inventory",
        ["/company/inventory/cogs-postings"] = "inventory",
        ["/company/inventory/drop-ship-clearing"] = "inventory",

        ["/tasks"] = "tasks",
        ["/tasks/new"] = "tasks",
        ["/tasks/{TaskIdRaw}"] = "tasks",
        ["/tasks/reports/margin"] = "tasks",

        ["/settings"] = "settings",
        ["/settings/profile"] = "settings",
        ["/settings/currencies"] = "settings",
        ["/settings/money-decimals"] = "settings",
        ["/settings/date-format"] = "settings",
        ["/settings/fiscal-year"] = "settings",
        ["/settings/payment-terms"] = "settings",
        ["/settings/tax-rates"] = "settings",
        ["/settings/numbering"] = "settings",
        ["/settings/invoice-templates"] = "settings",
        ["/settings/invoice-templates/new"] = "settings",
        ["/settings/invoice-templates/{TemplateId:guid}"] = "settings",
        ["/settings/permissions"] = "settings",
        ["/settings/modules"] = "settings",
        ["/settings/custom-fields"] = "settings",
        ["/settings/imports"] = "settings",
        ["/settings/imports/new"] = "settings",
        ["/settings/api-keys"] = "settings",
        ["/settings/webhooks"] = "settings",
        ["/settings/jobs"] = "settings",
        ["/settings/audit-logs"] = "settings",
    };

    [Fact]
    public void EveryRoutablePageIsClassified()
    {
        var unclassified = RouteTemplates().Where(t => !ExpectedModuleByTemplate.ContainsKey(t)).ToArray();

        Assert.True(
            unclassified.Length == 0,
            "Add these pages to BusinessNavigationCatalog and to this test's expectations: " + string.Join(", ", unclassified));
    }

    [Fact]
    public void EveryRoutablePageResolvesToItsModule()
    {
        var mismatches = RouteTemplates()
            .Where(t => ExpectedModuleByTemplate.ContainsKey(t) && !t.StartsWith("/documents/", StringComparison.Ordinal))
            .Select(t => (Template: t, Expected: ExpectedModuleByTemplate[t], Actual: Resolve(Sample(t))?.Module.Key))
            .Where(r => r.Expected != r.Actual)
            .Select(r => $"{r.Template}: expected {r.Expected ?? "none"}, got {r.Actual ?? "none"}")
            .ToArray();

        Assert.True(mismatches.Length == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Theory]
    [InlineData("settings/tax-return", "accounting", "Tax Returns")]
    [InlineData("tax-return", "accounting", "Tax Returns")]
    [InlineData("settings/accounting-periods", "accounting", "Accounting Periods")]
    [InlineData("settings/profile", "settings", "Company")]
    [InlineData("settings/invoice-templates/new", "settings", "Company")]
    [InlineData("settings/imports/new", "settings", "Imports")]
    [InlineData("banking/register/abc", "banking", "Bank Register")]
    [InlineData("banking/register/abc/reconcile", "banking", "Reconciliation")]
    [InlineData("banking/reconciliation/draft/abc", "banking", "Reconciliation")]
    [InlineData("journal-entry/review/" + SampleId, "accounting", "Journal Entries")]
    [InlineData("tasks/reports/margin", "tasks", "Margin Report")]
    [InlineData("tasks/abc", "tasks", "Tasks")]
    [InlineData("company/inventory/activate", "inventory", "Warehouses")]
    [InlineData("purchase-orders/" + SampleId + "/convert-to-expense", "purchases", "Purchase Orders")]
    [InlineData("Invoices/" + SampleId + "?tab=history#top", "sales", "Invoices")]
    public void ResolvesToTheMostSpecificItem(string path, string module, string item)
    {
        var resolution = Resolve(path);

        Assert.NotNull(resolution);
        Assert.Equal(module, resolution!.Module.Key);
        Assert.Equal(item, resolution.Item.Title);
    }

    [Theory]
    [InlineData("invoice", "Invoices")]
    [InlineData("credit_note", "Credit Memos")]
    [InlineData("receive_payment", "Receive Payment")]
    [InlineData("credit_application", "Receive Payment")]
    [InlineData("bill", "Bills")]
    [InlineData("vendor_credit", "Vendor Credits")]
    [InlineData("pay_bill", "Pay Bills")]
    [InlineData("vendor_credit_application", "Pay Bills")]
    [InlineData("manual_journal", "Journal Entries")]
    public void DocumentReviewRoutesFollowTheirSourceType(string sourceType, string item)
    {
        var resolution = Resolve($"documents/{sourceType}/{SampleId}");

        Assert.NotNull(resolution);
        Assert.Equal(item, resolution!.Item.Title);
    }

    [Theory]
    [InlineData("")]
    [InlineData("login")]
    [InlineData("account/profile")]
    [InlineData("session")]
    public void ModuleLessRoutesResolveToNothing(string path) => Assert.Null(Resolve(path));

    [Fact]
    public void ModuleKeysMatchTheManifestVocabulary() =>
        Assert.Equal(
            ModuleManifestVocabulary.NavSections.OrderBy(k => k, StringComparer.Ordinal),
            BusinessNavigationCatalog.Modules.Select(m => m.Key).OrderBy(k => k, StringComparer.Ordinal));

    [Fact]
    public void EachPageHasExactlyOneNavigationEntry()
    {
        var duplicates = BusinessNavigationCatalog.Modules
            .SelectMany(m => m.Items)
            .GroupBy(i => i.Href, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToArray();

        Assert.Empty(duplicates);
    }

    [Fact]
    public void EveryNavigationLinkTargetsAnExistingRoute()
    {
        var routes = RouteTemplates().Select(TemplateToRegex).ToArray();
        var dangling = BusinessNavigationCatalog.Modules
            .SelectMany(m => m.Items)
            .Select(i => i.Href)
            .Where(href => !routes.Any(r => r.IsMatch("/" + href)))
            .ToArray();

        Assert.Empty(dangling);
    }

    private static NavResolution? Resolve(string path) =>
        NavigationResolver.Resolve(BusinessNavigationCatalog.Modules, path);

    private static string[] RouteTemplates() =>
        typeof(BusinessNavigationCatalog).Assembly
            .GetTypes()
            .SelectMany(t => t.GetCustomAttributes<RouteAttribute>())
            .Select(a => a.Template)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    // "/bills/{BillId:guid}/edit" → "bills/<guid>/edit"
    private static string Sample(string template) =>
        Regex.Replace(template, @"\{[^}]+\}", SampleId).TrimStart('/');

    private static Regex TemplateToRegex(string template) =>
        new("^" + Regex.Replace(Regex.Escape(template), @"\\\{[^}]+}", "[^/]+") + "$", RegexOptions.IgnoreCase);
}
