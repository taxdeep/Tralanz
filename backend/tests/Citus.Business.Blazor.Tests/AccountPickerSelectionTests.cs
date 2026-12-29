using System.Net;
using System.Net.Http.Json;
using Citus.Business.Blazor.Components.Features.ChartOfAccounts;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Modules.UnitySearch.Blazor;
using Citus.Ui.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Radzen;

namespace Citus.Business.Blazor.Tests;

public sealed class AccountPickerSelectionTests : IAsyncLifetime
{
    private static readonly Guid RevenueId = Guid.Parse("49000000-0000-0000-0000-000000000001");
    private static readonly Guid BankId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private readonly ServiceProvider _services;
    private readonly HttpClient _httpClient;
    private readonly HtmlRenderer _renderer;
    private PickerHarness _picker = null!;

    public AccountPickerSelectionTests()
    {
        _httpClient = new HttpClient(new AccountListHandler()) { BaseAddress = new Uri("http://localhost/") };
        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_httpClient)
            .AddSingleton<BusinessShellState>()
            .AddTransient<CompanyDictionaryCache>()
            .AddTransient<AccountClient>()
            .AddTransient<UnitySearchPickerService>()
            .AddSingleton<NotificationService>()
            .AddTransient<CitusToastService>()
            .BuildServiceProvider();
        _renderer = new HtmlRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
    }

    [Fact]
    public async Task ParentReset_ClearsPreviousAccountDisplay()
    {
        var component = await RenderAsync();
        Assert.Contains("value=\"49200 INTEREST REVENUE\"", await HtmlAsync(component));

        // Post and new keeps the picker mounted but resets the line's selection.
        await SetSelectionAsync(null, string.Empty);

        var html = await HtmlAsync(component);
        Assert.Contains("value=\"\"", html);
        Assert.DoesNotContain("INTEREST REVENUE", html);
        Assert.DoesNotContain("aria-label=\"Clear\"", html);
    }

    [Fact]
    public async Task ParentSelectionChange_ShowsNewAccount()
    {
        var component = await RenderAsync();

        await SetSelectionAsync(BankId, "(account)");

        var html = await HtmlAsync(component);
        Assert.Contains("value=\"10100 MANULIFE\"", html);
        Assert.DoesNotContain("INTEREST REVENUE", html);
    }

    [Fact]
    public async Task ParentRerender_PreservesResolvedAccountInsteadOfHint()
    {
        var component = await RenderAsync();

        await SetSelectionAsync(RevenueId, "(account)");

        Assert.Contains("value=\"49200 INTEREST REVENUE\"", await HtmlAsync(component));
    }

    private Task<HtmlRootComponent> RenderAsync() => _renderer.Dispatcher.InvokeAsync(() =>
        _renderer.RenderComponentAsync<PickerHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(AccountPicker.CompanyId)] = CompanyId.FromOrdinal(1),
            [nameof(AccountPicker.SelectedId)] = RevenueId,
            [nameof(AccountPicker.SelectedDisplayText)] = "(account)",
            [nameof(PickerHarness.Capture)] = (Action<PickerHarness>)(picker => _picker = picker),
        })));

    private Task SetSelectionAsync(Guid? selectedId, string? displayText) => _renderer.Dispatcher.InvokeAsync(() =>
        _picker.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(AccountPicker.SelectedId)] = selectedId,
            [nameof(AccountPicker.SelectedDisplayText)] = displayText,
        })));

    private Task<string> HtmlAsync(HtmlRootComponent component) =>
        _renderer.Dispatcher.InvokeAsync(component.ToHtmlString);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _renderer.DisposeAsync();
        await _services.DisposeAsync();
        _httpClient.Dispose();
    }

    public sealed class PickerHarness : AccountPicker
    {
        [Parameter] public Action<PickerHarness> Capture { get; set; } = null!;

        protected override async Task OnInitializedAsync()
        {
            Capture(this);
            await base.OnInitializedAsync();
        }
    }

    private sealed class AccountListHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/accounting/accounts", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[]
                {
                    Account(RevenueId, "49200", "INTEREST REVENUE", "revenue"),
                    Account(BankId, "10100", "MANULIFE", "asset"),
                }),
            });
        }

        private static AccountSummary Account(Guid id, string code, string name, string rootType) => new(
            Id: id,
            CompanyId: CompanyId.FromOrdinal(1),
            EntityNumber: code,
            Code: code,
            Name: name,
            RootType: rootType,
            DetailType: null,
            IsActive: true,
            IsSystem: false,
            IsSystemDefault: false,
            SystemKey: null,
            SystemRole: null,
            CurrencyCode: "CAD",
            AllowManualPosting: true,
            CreatedAt: DateTimeOffset.UnixEpoch,
            UpdatedAt: DateTimeOffset.UnixEpoch);
    }
}
