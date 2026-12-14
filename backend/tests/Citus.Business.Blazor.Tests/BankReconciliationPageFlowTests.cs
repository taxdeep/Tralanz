using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Citus.Business.Blazor.Components.Features.Banking;
using Citus.Business.Blazor.Components.Features.Reconciliation;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;

namespace Citus.Business.Blazor.Tests;

public sealed class BankReconciliationPageFlowTests : IAsyncLifetime
{
    private static readonly Guid AccountId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid DraftId = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private readonly Backend _backend = new();
    private readonly TestNavigation _navigation = new();
    private readonly BusinessShellState _shell = new();
    private readonly ServiceProvider _services;
    private readonly HttpClient _httpClient;
    private readonly HtmlRenderer _renderer;
    private SetupHarness _setup = null!;
    private WorkspaceHarness _workspace = null!;

    public BankReconciliationPageFlowTests()
    {
        _httpClient = new HttpClient(_backend) { BaseAddress = new Uri("http://localhost/") };
        _services = new ServiceCollection().AddLogging().AddRadzenComponents()
            .AddSingleton(_httpClient).AddSingleton(_shell)
            .AddSingleton<NavigationManager>(_navigation).AddSingleton<IJSRuntime>(new NoJsRuntime())
            .AddTransient<AccountClient>().AddTransient<BankReconciliationClient>()
            .AddTransient<CitusToastService>().BuildServiceProvider();
        _renderer = new HtmlRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
    }

    [Fact]
    public async Task Setup_ShowsStatementFormWithoutTransactionWorkspace()
    {
        var component = await RenderSetupAsync();
        var html = await HtmlAsync(component);
        Assert.Contains("Start reconciling", html);
        Assert.Contains("Statement ending balance", html);
        Assert.Contains("CREDIT CARD", html);
        Assert.DoesNotContain("TRADE RECEIVABLES", html);
        Assert.DoesNotContain("Transactions to match", html);
        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public async Task Start_CreatesDraftAndNavigatesToItsSeparateWorkspace()
    {
        await RenderSetupAsync();
        SetField(_setup, "_endingBalance", 5000m);

        await InvokeAsync(_setup, "StartReconcilingAsync");

        var write = Assert.Single(_backend.Writes);
        Assert.Equal(HttpMethod.Post, write.Method);
        Assert.Equal("/accounting/reconciliation/draft", write.Path);
        Assert.Equal(5000m, _backend.Draft.EndingBalance);
        Assert.EndsWith($"banking/reconciliation/draft/{DraftId:D}", _navigation.Uri);
    }

    [Fact]
    public async Task ExistingDraft_ResumesSameDraftAndPreservesClearedLines()
    {
        _backend.HasDraft = true;
        var component = await RenderSetupAsync();
        Assert.Contains("Resume reconciling", await HtmlAsync(component));
        SetField(_setup, "_endingBalance", 750m);

        await InvokeAsync(_setup, "StartReconcilingAsync");

        Assert.Equal(HttpMethod.Patch, Assert.Single(_backend.Writes).Method);
        Assert.Equal(DraftId, _backend.Draft.Id);
        Assert.Equal(1, _backend.Draft.ClearedLineCount);
        Assert.Equal(750m, _backend.Draft.EndingBalance);
        Assert.EndsWith($"banking/reconciliation/draft/{DraftId:D}", _navigation.Uri);
    }

    [Fact]
    public async Task UnchangedDraft_ResumesWithoutRewritingStatementOrSelections()
    {
        _backend.HasDraft = true;
        await RenderSetupAsync();

        await InvokeAsync(_setup, "StartReconcilingAsync");

        Assert.Empty(_backend.Writes);
        Assert.Equal(1, _backend.Draft.ClearedLineCount);
        Assert.EndsWith($"banking/reconciliation/draft/{DraftId:D}", _navigation.Uri);
    }

    [Fact]
    public async Task Workspace_ReloadsDraftFromUrlWithoutShowingSetupForm()
    {
        _backend.HasDraft = true;
        var component = await RenderWorkspaceAsync();
        var html = await HtmlAsync(component);
        Assert.Contains("Transactions to match", html);
        Assert.Contains("SAVED CLEARED TRANSACTION", html);
        Assert.Contains("checked", html);
        Assert.DoesNotContain("recon-start__fields", html);
        Assert.DoesNotContain("Start reconciling", html);
        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public async Task EditInfo_ReturnsToStatementPageForSameAccount()
    {
        _backend.HasDraft = true;
        await RenderWorkspaceAsync();

        await InvokeAsync(_workspace, "EditStatementInfo");

        Assert.EndsWith($"banking/register/{AccountId:D}/reconcile", _navigation.Uri);
        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public async Task DismissCompletion_ReturnsToReconcileLandingNotRegister()
    {
        // Regression: after completing a reconciliation, "Done" must return to
        // the Reconcile landing page (Step 1: choose an account), not the Bank
        // Register. The operator reconciles accounts one after another.
        _backend.HasDraft = true;
        await RenderWorkspaceAsync();

        await InvokeAsync(_workspace, "DismissCompletionModal");

        Assert.Equal("http://localhost/reconciliation", _navigation.Uri);
        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public async Task MissingDraft_ShowsReturnLinkWithoutCreatingReplacement()
    {
        var component = await RenderWorkspaceAsync();
        var html = await HtmlAsync(component);
        Assert.Contains("Reconciliation unavailable", html);
        Assert.Contains("Back to statement details", html);
        Assert.DoesNotContain("Start reconciling", html);
        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public async Task FailedStart_StaysOnSetupAndCanRetry()
    {
        _backend.RejectStart = true;
        var component = await RenderSetupAsync();

        await InvokeAsync(_setup, "StartReconcilingAsync");

        Assert.Contains("Statement date rejected", await HtmlAsync(component));
        Assert.Equal("http://localhost/reconciliation", _navigation.Uri);
        _backend.RejectStart = false;
        await InvokeAsync(_setup, "StartReconcilingAsync");
        Assert.Equal(2, _backend.Writes.Count);
        Assert.EndsWith($"banking/reconciliation/draft/{DraftId:D}", _navigation.Uri);
    }

    [Fact]
    public async Task ReadOnlyCompany_CannotOpenDraft()
    {
        _shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            ActiveCompany = new BusinessCompanySummary { IsReadOnly = true },
        });
        await RenderSetupAsync();

        await InvokeAsync(_setup, "StartReconcilingAsync");

        Assert.Empty(_backend.Writes);
    }

    private Task<HtmlRootComponent> RenderSetupAsync() => _renderer.Dispatcher.InvokeAsync(() =>
        _renderer.RenderComponentAsync<SetupHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ReconciliationPage.AccountIdRaw)] = AccountId.ToString("D"),
            [nameof(SetupHarness.Capture)] = (Action<SetupHarness>)(page => _setup = page),
        })));

    private Task<HtmlRootComponent> RenderWorkspaceAsync() => _renderer.Dispatcher.InvokeAsync(() =>
        _renderer.RenderComponentAsync<WorkspaceHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(BankRegisterReconcilePage.DraftIdRaw)] = DraftId.ToString("D"),
            [nameof(WorkspaceHarness.Capture)] = (Action<WorkspaceHarness>)(page => _workspace = page),
        })));

    private Task<string> HtmlAsync(HtmlRootComponent component) => _renderer.Dispatcher.InvokeAsync(component.ToHtmlString);

    private Task InvokeAsync(ComponentBase component, string method) => _renderer.Dispatcher.InvokeAsync(async () =>
    {
        var result = component.GetType().BaseType!.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(component, null);
        if (result is Task task) await task;
        typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(component, null);
    });

    private static void SetField(ComponentBase component, string name, object value) =>
        component.GetType().BaseType!.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(component, value);

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        await _renderer.DisposeAsync();
        await _services.DisposeAsync();
        _httpClient.Dispose();
    }

    public sealed class SetupHarness : ReconciliationPage
    {
        [Parameter] public Action<SetupHarness> Capture { get; set; } = null!;
        protected override async Task OnInitializedAsync() { Capture(this); await base.OnInitializedAsync(); }
    }

    public sealed class WorkspaceHarness : BankRegisterReconcilePage
    {
        [Parameter] public Action<WorkspaceHarness> Capture { get; set; } = null!;
        protected override void OnInitialized() { Capture(this); base.OnInitialized(); }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/reconciliation");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }

    private sealed class NoJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }

    private sealed class Backend : HttpMessageHandler
    {
        public bool HasDraft { get; set; }
        public bool RejectStart { get; set; }
        public List<(HttpMethod Method, string Path)> Writes { get; } = [];
        public BankReconciliationDraftDto Draft { get; private set; } = new(
            DraftId, AccountId, new DateOnly(2026, 12, 10), 100m, 500m, 50m, 0m, 150m, 350m,
            1, "Saved statement", UserId.FromOrdinal(1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/accounting/accounts")
                {
                    var rootType = request.RequestUri.Query.Contains("liability") ? "liability" : "asset";
                    return Json(new[] { Account(AccountId, "BANK", "asset", "bank"),
                        Account(Guid.NewGuid(), "CREDIT CARD", "liability", "credit_card"),
                        Account(Guid.NewGuid(), "TRADE RECEIVABLES", "asset", "accounts_receivable") }.Where(a => a.RootType == rootType));
                }
                if (path == "/accounting/reconciliation/last-completed") return new(HttpStatusCode.NoContent);
                if (path == "/accounting/reconciliation/draft")
                    return HasDraft ? Json(Draft) : new(HttpStatusCode.NoContent);
                if (path == $"/accounting/reconciliation/draft/{DraftId:D}")
                    return HasDraft ? Json(Draft) : new(HttpStatusCode.NotFound);
                if (path == $"/accounting/reconciliation/draft/{DraftId:D}/candidates")
                {
                    var entry = new BankReconciliationLedgerEntrySummary(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                        Draft.StatementDate, AccountId, "10100", "BANK", "JE-000001", "journal_entry", Guid.NewGuid(),
                        "CAD", 50m, 0m, 50m, 0m, 50m, 50m, "SAVED CLEARED TRANSACTION");
                    return Json(new DraftCandidatesResponseDto(DraftId, [new(entry, true)]));
                }
            }
            Writes.Add((request.Method, path));
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            if (request.Method == HttpMethod.Post && path == "/accounting/reconciliation/draft")
            {
                if (RejectStart) return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { message = "Statement date rejected" }) };
                var payload = (await request.Content!.ReadFromJsonAsync<BankReconciliationDraftOpenPayload>(options, cancellationToken))!;
                HasDraft = true;
                Draft = Draft with { OpeningBalance = payload.OpeningBalance, EndingBalance = payload.EndingBalance,
                    StatementDate = payload.StatementDate, Notes = payload.Notes };
                return Json(Draft);
            }
            if (request.Method == HttpMethod.Patch && path == $"/accounting/reconciliation/draft/{DraftId:D}")
            {
                var payload = (await request.Content!.ReadFromJsonAsync<BankReconciliationDraftPatchPayload>(options, cancellationToken))!;
                Draft = Draft with { OpeningBalance = payload.OpeningBalance!.Value, EndingBalance = payload.EndingBalance!.Value,
                    StatementDate = payload.StatementDate!.Value, Notes = payload.Notes };
                return Json(Draft);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        private static AccountSummary Account(Guid id, string name, string rootType, string detailType) => new(
            id, CompanyId.FromOrdinal(1), "10100", "10100", name, rootType, detailType, true, false, false,
            null, null, "CAD", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    }
}
