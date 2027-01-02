using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Citus.Business.Blazor.Components.Features.Payments;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Modules.UnitySearch.Blazor;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// The action buttons on the vendor and customer profiles pass the party id
/// in the URL (<c>pay-bills?vendorId=…</c>, <c>receive-payment?customerId=…</c>);
/// the page must start with that party picked and its open items loaded.
/// </summary>
public sealed class ProfileHintPrefillTests : BunitContext
{
    private static readonly Guid VendorId = Guid.Parse("5d0c2f41-7a3e-4b8c-9f10-2e4d6a8b0c12");
    private static readonly Guid BillId = Guid.Parse("3f7a9c21-6d4e-4b8a-a1c2-7e9f0b3d5a68");
    private static readonly Guid CustomerId = Guid.Parse("8a1e3c57-2b4d-4f6a-8c90-1d3f5b7e9a24");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public ProfileHintPrefillTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        RegisterServices();
    }

    [Fact]
    public void PayBills_WithVendorIdInUrl_PreselectsVendorAndLoadsOpenBills()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"pay-bills?vendorId={VendorId:D}");

        var cut = Render<PayBillsPage>();

        cut.WaitForAssertion(() => Assert.Contains("BILL-7001", cut.Markup));
        Assert.Contains("Harbor Rentals", cut.Find(".citus-data-table tbody tr").TextContent);
        Assert.DoesNotContain("Pick a vendor first", cut.Markup);
        // Company base is CAD; the payment follows the vendor's USD.
        Assert.Contains("0.00 USD", cut.Markup);
    }

    [Fact]
    public void PayBills_FromABill_PaysThatBillsOpenBalance()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"pay-bills?vendorId={VendorId:D}&billId={BillId:D}");

        var cut = Render<PayBillsPage>();

        cut.WaitForAssertion(() => Assert.Contains("BILL-7001", cut.Markup));
        // Amount paid and the bill's Applied both take its 500.00 open balance.
        Assert.Contains("500.00 USD", cut.Markup);
        Assert.Equal("500", cut.Find(".citus-data-table tbody tr input").GetAttribute("value"));
    }

    [Fact]
    public void PayBills_WithoutVendorId_AsksForAVendor()
    {
        var cut = Render<PayBillsPage>();

        cut.WaitForAssertion(() => Assert.Contains("Pick a vendor first", cut.Markup));
        Assert.DoesNotContain("BILL-7001", cut.Markup);
    }

    [Fact]
    public void ReceivePayment_WithCustomerIdInUrl_PreselectsCustomerAndLoadsOpenInvoices()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"receive-payment?customerId={CustomerId:D}");

        var cut = Render<ReceivePaymentPage>();

        cut.WaitForAssertion(() => Assert.Contains("INV-8001", cut.Markup));
        Assert.Contains("Maple Dental", cut.Markup);
        Assert.DoesNotContain("Pick a customer first", cut.Markup);
    }

    [Fact]
    public void ReceivePayment_WithoutCustomerId_AsksForACustomer()
    {
        var cut = Render<ReceivePaymentPage>();

        cut.WaitForAssertion(() => Assert.Contains("Pick a customer first", cut.Markup));
        Assert.DoesNotContain("INV-8001", cut.Markup);
    }

    private static HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        object body = path switch
        {
            _ when path == $"/accounting/vendors/{VendorId:D}" => new VendorSummary(
                VendorId, CompanyId.FromOrdinal(1), "EN2026V0001", null, "Harbor Rentals", "USD",
                null, null, null, null, null, null, null, null, null, null, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            _ when path == $"/accounting/vendors/{VendorId:D}/open-payables" => new[]
            {
                new OpenPayableSummary(
                    Guid.NewGuid(), "bill", BillId, "BILL-7001", new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1),
                    "USD", "USD", 500m, 500m, 500m, "credit", "open"),
            },
            _ when path == $"/accounting/customers/{CustomerId:D}" => new CustomerSummary(
                CustomerId, CompanyId.FromOrdinal(1), "EN2026C0001", null, "Maple Dental", "USD",
                null, null, null, null, null, null, null, null, null, null, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            _ when path == $"/accounting/customers/{CustomerId:D}/open-receivables" => new[]
            {
                new OpenReceivableSummary(
                    Guid.NewGuid(), "invoice", Guid.NewGuid(), "INV-8001", new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1),
                    "USD", "USD", 800m, 800m, 800m, "debit", "open"),
            },
            _ => Array.Empty<object>(),
        };

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, WebJson), Encoding.UTF8, "application/json"),
        };
    }

    private void RegisterServices()
    {
        var http = new HttpClient(new StubHandler(Respond)) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Prefill Tester",
                Email = "prefill@example.test",
                Username = "prefill"
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Prefill Co",
                BaseCurrencyCode = "CAD",
                MultiCurrencyEnabled = false
            }
        });

        Services.AddSingleton(shell);
        Services.AddSingleton(http);
        var customers = new CustomerClient(http, NullLogger<CustomerClient>.Instance);
        var vendors = new VendorClient(http, NullLogger<VendorClient>.Instance);
        Services.AddSingleton(vendors);
        Services.AddSingleton(customers);
        Services.AddSingleton(new AccountClient(http, NullLogger<AccountClient>.Instance));
        Services.AddSingleton(new OpenReceivablesClient(http, NullLogger<OpenReceivablesClient>.Instance));
        Services.AddSingleton(new OpenPayablesClient(http, NullLogger<OpenPayablesClient>.Instance));
        Services.AddSingleton(new CompanyCurrencyClient(http, NullLogger<CompanyCurrencyClient>.Instance));
        Services.AddSingleton(new FxRateClient(http, NullLogger<FxRateClient>.Instance));
        Services.AddSingleton(new UnitySearchPickerService(http, NullLogger<UnitySearchPickerService>.Instance));
        Services.AddSingleton(new BusinessWriteFlowClient(customers, vendors, http, NullLogger<BusinessWriteFlowClient>.Instance));
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new CitusToastService(sp.GetRequiredService<NotificationService>()));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
