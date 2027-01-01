using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Citus.Business.Blazor.Components.Features.Expenses;
using Citus.Business.Blazor.Components.Features.Sales;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using Radzen.Blazor;
using Radzen.Blazor.Rendering;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// The overview cash charts mix past months with forecast months. The chart
/// cannot take a missing value: it threw "Nullable object must have a value"
/// when the browser reported the chart size, which broke the page.
/// </summary>
public sealed class CashFlowChartTests : BunitContext
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public CashFlowChartTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.Setup<Rect>("Radzen.createChart", _ => true).SetResult(new Rect { Width = 800, Height = 300 });
        RegisterServices();
    }

    [Fact]
    public void ExpenseOverview_CashOutflowChart_DrawsPaidAndForecastMonths()
    {
        var cut = Render<ExpenseOverviewPage>();

        var text = SizeChartsAndReadText(cut);
        Assert.Contains("Nov 26", text);
        Assert.Contains("Feb 27", text);
    }

    [Fact]
    public void SalesOverview_CashFlowChart_DrawsReceivedAndForecastMonths()
    {
        var cut = Render<SalesOverviewPage>();

        var text = SizeChartsAndReadText(cut);
        Assert.Contains("Nov 26", text);
        Assert.Contains("Feb 27", text);
    }

    // Simulates the browser reporting the chart size, which is when the
    // chart computes its scales.
    private static string SizeChartsAndReadText<T>(IRenderedComponent<T> cut) where T : class, IComponent
    {
        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("No cash", cut.Markup);
            Assert.NotEmpty(cut.FindComponents<RadzenChart>());
        });
        foreach (var chart in cut.FindComponents<RadzenChart>())
        {
            cut.InvokeAsync(() => chart.Instance.Resize(800, 300)).GetAwaiter().GetResult();
        }
        return string.Join(" ", cut.FindAll("svg text").Select(t => t.TextContent.Trim()));
    }

    private static object Months(string amountName) => new
    {
        companyId = "C000001",
        asOfDate = "2026-12-15",
        baseCurrencyCode = "CAD",
        months = new[]
        {
            Month(2026, 11, isForecast: false, amountName, 1200m),
            Month(2026, 12, isForecast: false, amountName, 800m),
            Month(2027, 1, isForecast: true, "forecastAmountBase", 500m),
            Month(2027, 2, isForecast: true, "forecastAmountBase", 300m),
        },
    };

    private static Dictionary<string, object> Month(int year, int month, bool isForecast, string amountName, decimal amount) => new()
    {
        ["year"] = year,
        ["month"] = month,
        ["monthStart"] = new DateOnly(year, month, 1).ToString("yyyy-MM-dd"),
        ["isForecast"] = isForecast,
        ["isCurrent"] = false,
        [amountName] = amount,
    };

    private static HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        object? body = path switch
        {
            "/accounting/expense/cash-outflow" => Months("paidAmountBase"),
            "/accounting/sales/cash-flow" => Months("receivedAmountBase"),
            "/accounting/vendors" or "/accounting/customers" => Array.Empty<object>(),
            _ => null,
        };

        return body is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK)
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
                DisplayName = "Chart Tester",
                Email = "chart@example.test",
                Username = "chart"
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Chart Co",
                BaseCurrencyCode = "CAD",
                MultiCurrencyEnabled = false
            }
        });

        Services.AddSingleton(shell);
        Services.AddScoped<TooltipService>();
        Services.AddSingleton(new VendorClient(http, NullLogger<VendorClient>.Instance));
        Services.AddSingleton(new CustomerClient(http, NullLogger<CustomerClient>.Instance));
        Services.AddSingleton(new ApAgingClient(http, NullLogger<ApAgingClient>.Instance));
        Services.AddSingleton(new ArAgingClient(http, NullLogger<ArAgingClient>.Instance));
        Services.AddSingleton(new ExpenseOverviewClient(http, NullLogger<ExpenseOverviewClient>.Instance));
        Services.AddSingleton(new SalesOverviewClient(http, NullLogger<SalesOverviewClient>.Instance));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
