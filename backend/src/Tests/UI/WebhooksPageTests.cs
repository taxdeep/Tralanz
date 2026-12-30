using System.Collections.Concurrent;
using System.Net;
using System.Text;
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
/// P2.4 Settings &gt; Webhooks page: subscription list, one-time secret reveal,
/// 422 validation, delivery log rendering and dead-letter retry, delete confirm.
/// </summary>
public sealed class WebhooksPageTests : BunitContext
{
    private const string SubscriptionId = "11111111-1111-1111-1111-111111111111";
    private const string InactiveSubscriptionId = "22222222-2222-2222-2222-222222222222";
    private const string DeliveryId = "33333333-3333-3333-3333-333333333333";
    private const string CreatedSecret = "whsec_ab12cd34_createdSecretValue1234567890abcdef";

    private const string ActiveJson =
        """
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "name": "ERP sync",
          "targetUrl": "https://hooks.example.com/receive",
          "eventTypes": ["job.succeeded", "job.failed"],
          "isActive": true,
          "description": "Orders",
          "hasSecret": true,
          "secretPrefix": "whsec_ab12…",
          "createdAt": "2026-12-30T10:00:00Z",
          "updatedAt": "2026-12-30T10:00:00Z"
        }
        """;

    private const string InactiveJson =
        """
        {
          "id": "22222222-2222-2222-2222-222222222222",
          "name": "Paused hook",
          "targetUrl": "https://hooks.example.com/paused",
          "eventTypes": ["custom_field_value.updated"],
          "isActive": false,
          "description": "",
          "hasSecret": true,
          "secretPrefix": "whsec_zz99…",
          "createdAt": "2026-12-01T10:00:00Z",
          "updatedAt": "2026-12-02T10:00:00Z"
        }
        """;

    private const string DeadLetterDeliveryJson =
        """
        {
          "id": "33333333-3333-3333-3333-333333333333",
          "subscriptionId": "11111111-1111-1111-1111-111111111111",
          "eventId": "44444444-4444-4444-4444-444444444444",
          "eventType": "job.succeeded",
          "status": "dead_letter",
          "attempts": 6,
          "nextAttemptAt": "2026-12-30T11:00:00Z",
          "lastStatusCode": 500,
          "lastError": "HTTP 500",
          "responseExcerpt": "busy",
          "createdAt": "2026-12-30T10:00:00Z"
        }
        """;

    [Fact]
    public void Renders_subscriptions_with_status_prefix_and_actions()
    {
        RegisterServices(new StubHandler(request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/accounting/platform/webhooks", StringComparison.Ordinal)
                ? JsonResponse($"[{ActiveJson},{InactiveJson}]")
                : JsonResponse("[]")));

        var cut = Render<WebhooksPage>();
        cut.WaitForAssertion(() => Assert.Contains("ERP sync", cut.Markup));

        var active = cut.Find($"tr[data-citus-webhook-id='{SubscriptionId}']");
        Assert.Equal("active", active.GetAttribute("data-citus-webhook-status"));
        Assert.Contains("https://hooks.example.com/receive", active.TextContent);
        Assert.Contains("whsec_ab12…", active.TextContent);
        Assert.Contains("job.succeeded", active.TextContent);
        Assert.Contains(active.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Test");
        Assert.Contains(active.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Delete");

        var inactive = cut.Find($"tr[data-citus-webhook-id='{InactiveSubscriptionId}']");
        Assert.Equal("inactive", inactive.GetAttribute("data-citus-webhook-status"));
        Assert.DoesNotContain(inactive.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Test");
    }

    [Fact]
    public void Create_posts_draft_then_reveals_secret_exactly_once()
    {
        var requests = new ConcurrentQueue<string>();
        var createBody = string.Empty;
        var created = false;
        RegisterServices(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Post && path.EndsWith("/accounting/platform/webhooks", StringComparison.Ordinal))
            {
                createBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                created = true;
                return JsonResponse(
                    "{\"subscription\":" + ActiveJson + ",\"secret\":\"" + CreatedSecret + "\"}",
                    HttpStatusCode.Created);
            }

            return JsonResponse(created ? $"[{ActiveJson}]" : "[]");
        }));

        var cut = Render<WebhooksPage>();
        cut.WaitForAssertion(() => Assert.Contains("No webhook subscriptions yet", cut.Markup));

        FindButton(cut, "New webhook").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("input[data-citus-webhook-name]")));

        cut.Find("input[data-citus-webhook-name]").Input("ERP sync");
        cut.Find("input[data-citus-webhook-url]").Input("https://hooks.example.com/receive");
        cut.Find("label[data-citus-webhook-event='job.succeeded'] input").Change(true);
        cut.Find("label[data-citus-webhook-event='job.failed'] input").Change(true);

        FindButton(cut, "Create subscription").Click();
        cut.WaitForAssertion(() => Assert.Contains(CreatedSecret, cut.Markup));
        Assert.Equal(CreatedSecret, cut.Find("code[data-citus-webhook-secret]").TextContent);
        Assert.Contains(requests, r => r == "POST /accounting/platform/webhooks");
        using var body = System.Text.Json.JsonDocument.Parse(createBody);
        Assert.Equal("ERP sync", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("https://hooks.example.com/receive", body.RootElement.GetProperty("targetUrl").GetString());
        Assert.True(body.RootElement.GetProperty("isActive").GetBoolean());
        Assert.DoesNotContain(CreatedSecret, body.RootElement.GetRawText());

        FindButton(cut, "Done").Click();
        cut.WaitForAssertion(() => Assert.DoesNotContain(CreatedSecret, cut.Markup));
        FindButton(cut, "New webhook").Click();
        Assert.DoesNotContain(CreatedSecret, cut.Markup);
    }

    [Fact]
    public void Create_422_keeps_drawer_open_with_error()
    {
        RegisterServices(new StubHandler(request =>
            request.Method == HttpMethod.Post
                ? JsonResponse("""{"message":"Target URL must use https."}""", HttpStatusCode.UnprocessableEntity)
                : JsonResponse("[]")));

        var cut = Render<WebhooksPage>();
        FindButton(cut, "New webhook").Click();
        cut.Find("input[data-citus-webhook-name]").Input("Bad hook");
        cut.Find("input[data-citus-webhook-url]").Input("http://hooks.example.com/receive");
        cut.Find("label[data-citus-webhook-event='job.succeeded'] input").Change(true);
        FindButton(cut, "Create subscription").Click();

        cut.WaitForAssertion(() => Assert.Contains("Target URL must use https.", cut.Markup));
        Assert.NotEmpty(cut.FindAll("input[data-citus-webhook-name]"));
    }

    [Fact]
    public void Edit_with_rotate_secret_reveals_new_secret_once()
    {
        var rotated = "whsec_" + new string('c', 43);
        RegisterServices(new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                return JsonResponse("{\"subscription\":" + ActiveJson + ",\"secret\":\"" + rotated + "\"}");
            }

            return JsonResponse($"[{ActiveJson}]");
        }));

        var cut = Render<WebhooksPage>();
        cut.WaitForAssertion(() => Assert.Contains("ERP sync", cut.Markup));
        FindButton(cut, "Edit").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("input[data-citus-webhook-rotate-secret]")));
        cut.Find("input[data-citus-webhook-rotate-secret]").Change(true);
        FindButton(cut, "Save changes").Click();

        cut.WaitForAssertion(() => Assert.Contains(rotated, cut.Markup));
        Assert.Equal(rotated, cut.Find("code[data-citus-webhook-secret]").TextContent);
    }

    [Fact]
    public void Logs_drawer_renders_dead_letter_and_retry_posts_to_retry_endpoint()
    {
        var requests = new ConcurrentQueue<string>();
        RegisterServices(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/deliveries", StringComparison.Ordinal))
            {
                var response = JsonResponse($"[{DeadLetterDeliveryJson}]");
                response.Headers.Add("X-Total-Count", "1");
                return response;
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/retry", StringComparison.Ordinal))
            {
                return JsonResponse(DeadLetterDeliveryJson.Replace("\"dead_letter\"", "\"pending\""));
            }

            return JsonResponse($"[{ActiveJson}]");
        }));

        var cut = Render<WebhooksPage>();
        cut.WaitForAssertion(() => Assert.Contains("ERP sync", cut.Markup));
        FindButton(cut, "Logs").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("table[data-citus-webhook-deliveries-table]")));
        var row = cut.Find($"tr[data-citus-webhook-delivery-id='{DeliveryId}']");
        Assert.Equal("dead_letter", row.GetAttribute("data-citus-webhook-delivery-status"));
        Assert.Contains("HTTP 500", row.TextContent);
        Assert.Contains(row.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Retry");

        Assert.DoesNotContain(requests, r => r.StartsWith("POST", StringComparison.Ordinal));
        FindButton(cut, "Retry").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, r => r == $"POST /accounting/platform/webhooks/deliveries/{DeliveryId}/retry"));
    }

    [Fact]
    public void Delete_requires_confirmation_before_sending_request()
    {
        var requests = new ConcurrentQueue<string>();
        var deleted = false;
        RegisterServices(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Delete)
            {
                deleted = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse(deleted ? "[]" : $"[{ActiveJson}]");
        }));

        var cut = Render<WebhooksPage>();
        cut.WaitForAssertion(() => Assert.Contains("ERP sync", cut.Markup));
        FindButton(cut, "Delete").Click();
        cut.WaitForAssertion(() => Assert.Contains("Delete subscription", cut.Markup));
        Assert.DoesNotContain(requests, r => r.StartsWith("DELETE", StringComparison.Ordinal));

        FindButton(cut, "Delete subscription").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, r => r == $"DELETE /accounting/platform/webhooks/{SubscriptionId}"));
        cut.WaitForAssertion(() => Assert.Contains("No webhook subscriptions yet", cut.Markup));
    }

    private static AngleSharp.Dom.IElement FindButton(IRenderedComponent<WebhooksPage> cut, string text) =>
        cut.FindAll("button").First(button => button.TextContent.Trim() == text);

    private void RegisterServices(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Webhooks Tester",
                Email = "hooks@example.test",
                Username = "hooks",
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Hooks Co",
                BaseCurrencyCode = "USD",
                MultiCurrencyEnabled = false,
            },
        });

        Services.AddSingleton(shell);
        Services.AddSingleton(new WebhookClient(http, NullLogger<WebhookClient>.Instance));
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
