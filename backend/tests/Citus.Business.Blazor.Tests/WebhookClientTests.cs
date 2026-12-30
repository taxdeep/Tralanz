using System.Net;
using System.Text;
using System.Text.Json;
using Citus.Business.Blazor.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

/// <summary>P2.4 WebhookClient: list/create/update/test/deliveries/retry contract.</summary>
public sealed class WebhookClientTests
{
    private const string SubscriptionJson =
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
          "createdByUserId": "U000001",
          "updatedAt": "2026-12-30T10:00:00Z",
          "updatedByUserId": "U000001"
        }
        """;

    private const string DeliveryJson =
        """
        {
          "id": "33333333-3333-3333-3333-333333333333",
          "subscriptionId": "11111111-1111-1111-1111-111111111111",
          "eventId": "22222222-2222-2222-2222-222222222222",
          "eventType": "job.succeeded",
          "status": "dead_letter",
          "attempts": 6,
          "nextAttemptAt": "2026-12-30T11:00:00Z",
          "lastStatusCode": 500,
          "lastError": "HTTP 500",
          "responseExcerpt": "busy",
          "createdAt": "2026-12-30T10:00:00Z",
          "completedAt": null
        }
        """;

    [Fact]
    public async Task ListAsync_reads_summaries_without_secret_and_degrades_on_error()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, $"[{SubscriptionJson}]"));
        var client = CreateClient(handler);

        var rows = await client.ListAsync();

        var row = Assert.Single(rows);
        Assert.Equal("ERP sync", row.Name);
        Assert.Equal("https://hooks.example.com/receive", row.TargetUrl);
        Assert.Equal(["job.succeeded", "job.failed"], row.EventTypes);
        Assert.True(row.HasSecret);
        Assert.Equal("whsec_ab12…", row.SecretPrefix);
        Assert.Null(row.Secret);
        Assert.Equal("http://localhost/accounting/platform/webhooks", handler.LastRequest!.RequestUri!.ToString());

        var failing = CreateClient(new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, "{}")));
        Assert.Empty(await failing.ListAsync());
    }

    [Fact]
    public async Task CreateAsync_posts_draft_and_returns_plaintext_secret_once()
    {
        var secret = "whsec_" + new string('a', 43);
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Created,
            AppendField(SubscriptionJson, "secret", secret)));
        var client = CreateClient(handler);

        var result = await client.CreateAsync(new WebhookSubscriptionRequest(
            "ERP sync",
            "https://hooks.example.com/receive",
            ["job.failed", "job.succeeded"],
            true,
            "Orders"));

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(secret, result.Data!.Secret);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("ERP sync", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("https://hooks.example.com/receive", body.RootElement.GetProperty("targetUrl").GetString());
        Assert.True(body.RootElement.GetProperty("isActive").GetBoolean());
        Assert.False(body.RootElement.GetProperty("rotateSecret").GetBoolean());
        Assert.Equal(
            ["job.failed", "job.succeeded"],
            body.RootElement.GetProperty("eventTypes").EnumerateArray().Select(x => x.GetString()!).ToArray());
    }

    [Fact]
    public async Task CreateAsync_surfaces_422_message()
    {
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.UnprocessableEntity,
            """{"message":"Target URL must use https."}"""));
        var result = await CreateClient(handler).CreateAsync(new WebhookSubscriptionRequest("X", "http://x", ["job.succeeded"], true, ""));

        Assert.False(result.Succeeded);
        Assert.Equal("Target URL must use https.", result.ErrorMessage);
    }

    [Fact]
    public async Task UpdateAsync_sends_rotate_secret_and_returns_new_secret()
    {
        var secret = "whsec_" + new string('b', 43);
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.OK,
            "{\"subscription\":" + SubscriptionJson + ",\"secret\":\"" + secret + "\"}"));
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var result = await CreateClient(handler).UpdateAsync(
            id,
            new WebhookSubscriptionRequest("ERP sync", "https://hooks.example.com/receive", ["job.succeeded"], false, "Orders", true));

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(secret, result.Data!.Secret);
        Assert.Equal(HttpMethod.Put, handler.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/platform/webhooks/{id:D}", handler.LastRequest.RequestUri!.ToString());
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.True(body.RootElement.GetProperty("rotateSecret").GetBoolean());
        Assert.False(body.RootElement.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task DeleteAsync_returns_409_message_when_pending_deliveries_exist()
    {
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Conflict,
            """{"message":"This subscription has non-terminal deliveries. Deactivate it instead of deleting."}"""));
        var id = Guid.NewGuid();

        var result = await CreateClient(handler).DeleteAsync(id);

        Assert.False(result.Succeeded);
        Assert.Contains("non-terminal deliveries", result.ErrorMessage);
        Assert.Equal(HttpMethod.Delete, handler.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/platform/webhooks/{id:D}", handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task TestAsync_reads_delivery_id_from_accepted_response()
    {
        var deliveryId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Accepted,
            $"{{\"deliveryId\":\"{deliveryId:D}\"}}"));
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var result = await CreateClient(handler).TestAsync(id);

        Assert.True(result.Succeeded);
        Assert.Equal(deliveryId, result.Data);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/platform/webhooks/{id:D}/test", handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task ListDeliveriesAsync_reads_status_query_and_total_count_header()
    {
        var handler = new RecordingHandler(_ =>
        {
            var response = Json(HttpStatusCode.OK, $"[{DeliveryJson}]");
            response.Headers.Add("X-Total-Count", "7");
            return response;
        });
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var page = await CreateClient(handler).ListDeliveriesAsync(id, "dead_letter", 2, 5);

        var delivery = Assert.Single(page.Items);
        Assert.Equal("dead_letter", delivery.Status);
        Assert.Equal(6, delivery.Attempts);
        Assert.Equal("HTTP 500", delivery.LastError);
        Assert.Equal(7, page.Total);
        Assert.Equal(
            $"http://localhost/accounting/platform/webhooks/{id:D}/deliveries?page=2&pageSize=5&status=dead_letter",
            handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task RetryDeliveryAsync_posts_to_retry_endpoint_and_maps_delivery()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, DeliveryJson));
        var id = Guid.Parse("33333333-3333-3333-3333-333333333333");

        var result = await CreateClient(handler).RetryDeliveryAsync(id);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(id, result.Data!.Id);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/platform/webhooks/deliveries/{id:D}/retry", handler.LastRequest.RequestUri!.ToString());
    }

    private static WebhookClient CreateClient(RecordingHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        return new WebhookClient(httpClient, NullLogger<WebhookClient>.Instance);
    }

    private static string AppendField(string json, string name, string value)
    {
        var trimmed = json.TrimEnd();
        return trimmed[..^1] + $",\n  \"{name}\": \"{value}\"\n}}";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
