using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Citus.Business.Blazor.Components.Features.Settings;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// P2.3 Settings &gt; API keys page: lists keys with their lifecycle status,
/// creates a scoped key through a drawer and reveals the plaintext token
/// exactly once, surfaces 422 validation messages without closing the
/// drawer, and revokes an active key only after explicit confirmation.
/// </summary>
public sealed class ApiKeysPageTests : BunitContext
{
    private const string ActiveKeyJson =
        """
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "name": "Reporting export",
          "keyPrefix": "trz_ab12cd34",
          "scopes": ["customers:read", "jobs:read"],
          "createdByUserId": "U000001",
          "createdAt": "2026-12-30T10:00:00Z",
          "lastUsedAt": "2026-12-30T12:00:00Z",
          "expiresAt": "2027-01-30T10:00:00Z",
          "revokedAt": null,
          "revokedByUserId": null
        }
        """;

    private const string RevokedKeyJson =
        """
        {
          "id": "22222222-2222-2222-2222-222222222222",
          "name": "Old import",
          "keyPrefix": "trz_zz99yy88",
          "scopes": ["customers:write"],
          "createdByUserId": "U000001",
          "createdAt": "2026-12-01T09:00:00Z",
          "lastUsedAt": null,
          "expiresAt": null,
          "revokedAt": "2026-12-15T09:00:00Z",
          "revokedByUserId": "U000001"
        }
        """;

    private const string CreatedToken = "trz_ab12cd34_createdSecretTokenValue1234567890";

    [Fact]
    public void Renders_rows_with_scopes_status_and_revoke_only_for_active_keys()
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/accounting/platform/api-keys", StringComparison.Ordinal)
                ? JsonResponse($"[{ActiveKeyJson},{RevokedKeyJson}]")
                : JsonResponse("[]"));
        RegisterServices(handler);

        var cut = Render<ApiKeysPage>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Reporting export", cut.Markup);
            Assert.Contains("Old import", cut.Markup);
        });

        var activeRow = cut.Find("tr[data-citus-api-key-id='11111111-1111-1111-1111-111111111111']");
        Assert.Equal("active", activeRow.GetAttribute("data-citus-api-key-status"));
        Assert.Contains("trz_ab12cd34", activeRow.TextContent);
        Assert.Contains("customers:read", activeRow.TextContent);
        Assert.Contains("jobs:read", activeRow.TextContent);
        Assert.Contains("Active", activeRow.TextContent);
        Assert.Contains("Last used", activeRow.TextContent);
        Assert.Contains(activeRow.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Revoke");

        var revokedRow = cut.Find("tr[data-citus-api-key-id='22222222-2222-2222-2222-222222222222']");
        Assert.Equal("revoked", revokedRow.GetAttribute("data-citus-api-key-status"));
        Assert.Contains("Revoked", revokedRow.TextContent);
        Assert.DoesNotContain(revokedRow.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Revoke");
    }

    [Fact]
    public void Create_posts_draft_then_reveals_plaintext_token_exactly_once()
    {
        var requests = new ConcurrentQueue<string>();
        var createBody = string.Empty;
        var created = false;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Post && path.EndsWith("/accounting/platform/api-keys", StringComparison.Ordinal))
            {
                createBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                created = true;
                return JsonResponse(WithToken(ActiveKeyJson, CreatedToken), HttpStatusCode.Created);
            }

            return JsonResponse(created ? $"[{ActiveKeyJson}]" : "[]");
        });
        RegisterServices(handler);

        var cut = Render<ApiKeysPage>();
        cut.WaitForAssertion(() => Assert.Contains("No API keys yet", cut.Markup));

        FindButton(cut, "New API key").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("input[data-citus-api-key-name]")));

        cut.Find("input[data-citus-api-key-name]").Input("Reporting export");
        cut.Find("label[data-citus-api-key-scope='customers:read'] input").Change(true);
        cut.Find("label[data-citus-api-key-scope='jobs:read'] input").Change(true);
        cut.Find("input[data-citus-api-key-expires]").Change("2027-01-30T10:00");

        FindButton(cut, "Create key").Click();

        cut.WaitForAssertion(() =>
        {
            var tokenElement = cut.Find("code[data-citus-api-key-token]");
            Assert.Equal(CreatedToken, tokenElement.TextContent.Trim());
        });
        Assert.Contains(requests, r => r == "POST /accounting/platform/api-keys");

        using var body = JsonDocument.Parse(createBody);
        Assert.Equal("Reporting export", body.RootElement.GetProperty("name").GetString());
        var sentScopes = body.RootElement.GetProperty("scopes")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        Assert.Equal(new[] { "customers:read", "jobs:read" }, sentScopes);
        Assert.Equal(JsonValueKind.String, body.RootElement.GetProperty("expiresAt").ValueKind);

        // The created key reloads into the list without its plaintext token.
        cut.WaitForAssertion(() => Assert.Contains("Reporting export", cut.Find("table[data-citus-api-keys-table]").TextContent));
        Assert.DoesNotContain(CreatedToken, cut.Find("table[data-citus-api-keys-table]").TextContent);

        // Closing the reveal drawer drops the token for good.
        FindButton(cut, "Done").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("code[data-citus-api-key-token]")));
        Assert.DoesNotContain(CreatedToken, cut.Markup);

        FindButton(cut, "New API key").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("input[data-citus-api-key-name]")));
        Assert.DoesNotContain(CreatedToken, cut.Markup);
    }

    [Fact]
    public void Create_validation_failure_shows_server_message_and_keeps_drawer_open()
    {
        var handler = new StubHandler(request =>
            request.Method == HttpMethod.Post
                ? JsonResponse("""{"message":"API key name is required."}""", HttpStatusCode.UnprocessableEntity)
                : JsonResponse("[]"));
        RegisterServices(handler);

        var cut = Render<ApiKeysPage>();
        cut.WaitForAssertion(() => Assert.Contains("No API keys yet", cut.Markup));

        FindButton(cut, "New API key").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("input[data-citus-api-key-name]")));
        cut.Find("input[data-citus-api-key-name]").Input("x");

        FindButton(cut, "Create key").Click();

        cut.WaitForAssertion(() => Assert.Contains("API key name is required.", cut.Markup));
        Assert.NotEmpty(cut.FindAll("input[data-citus-api-key-name]"));
        Assert.Empty(cut.FindAll("code[data-citus-api-key-token]"));
    }

    [Fact]
    public void Revoke_requires_confirmation_then_posts_and_reloads_the_list()
    {
        var requests = new ConcurrentQueue<string>();
        var revoked = false;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Post && path.EndsWith("/revoke", StringComparison.Ordinal))
            {
                revoked = true;
                return JsonResponse(RevokedKeyJson.Replace(
                    "22222222-2222-2222-2222-222222222222",
                    "11111111-1111-1111-1111-111111111111"));
            }

            return JsonResponse(revoked ? $"[{RevokedKeyJson}]" : $"[{ActiveKeyJson}]");
        });
        RegisterServices(handler);

        var cut = Render<ApiKeysPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("tr[data-citus-api-key-id='11111111-1111-1111-1111-111111111111']")));

        FindButton(cut, "Revoke").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button")));
        Assert.Contains("Revoke key", cut.Markup);
        Assert.DoesNotContain(requests, r => r.StartsWith("POST", StringComparison.Ordinal));

        FindButton(cut, "Revoke key").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, r => r == "POST /accounting/platform/api-keys/11111111-1111-1111-1111-111111111111/revoke"));
        cut.WaitForAssertion(() =>
        {
            var row = cut.Find("tr[data-citus-api-key-id='22222222-2222-2222-2222-222222222222']");
            Assert.Equal("revoked", row.GetAttribute("data-citus-api-key-status"));
            Assert.DoesNotContain(row.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Revoke");
        });
    }

    private static AngleSharp.Dom.IElement FindButton(IRenderedComponent<ApiKeysPage> cut, string text) =>
        cut.FindAll("button").First(button => button.TextContent.Trim() == text);

    private static string WithToken(string keyJson, string token)
    {
        var trimmed = keyJson.TrimEnd();
        return trimmed[..^1] + ",\n  \"token\": \"" + token + "\"\n}";
    }

    private void RegisterServices(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Keys Tester",
                Email = "keys@example.test",
                Username = "keys",
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Keys Co",
                BaseCurrencyCode = "USD",
                MultiCurrencyEnabled = false,
            },
        });

        Services.AddSingleton(shell);
        Services.AddSingleton(new ApiKeyClient(http, NullLogger<ApiKeyClient>.Instance));
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new CitusToastService(sp.GetRequiredService<NotificationService>()));
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
