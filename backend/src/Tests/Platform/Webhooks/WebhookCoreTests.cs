using System.Net;
using System.Text.Json;
using Citus.Platform.Core.Webhooks;

namespace Tests.Platform.Webhooks;

/// <summary>
/// P2.4 pure logic: HMAC signature vectors, fixed backoff and status
/// classification, URL/DNS SSRF guard, event whitelist/normalization,
/// subscription validation and the dispatcher engine with injected fakes.
/// </summary>
public sealed class WebhookCoreTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Hmac_matches_rfc4231_known_answer_vector()
    {
        // RFC 4231 test case 1: key = 0x0b * 20, data = "Hi There".
        var key = new string('\u000b', 20);
        Assert.Equal(
            "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7",
            WebhookSignature.ComputeSignatureOverMessage(key, "Hi There"));
    }

    [Fact]
    public void Signature_header_signs_timestamp_and_raw_body_and_verifies_in_constant_time()
    {
        const string secret = "whsec_test_secret_value_1234567890";
        const long ts = 1767091200;
        const string body = "{\"id\":\"evt-1\",\"type\":\"webhook.test\"}";

        var header = WebhookSignature.BuildHeader(secret, ts, body);
        Assert.StartsWith($"t={ts},v1=", header);
        Assert.Equal(WebhookSignature.ComputeV1(secret, ts, body), header.Split(",v1=")[1]);
        Assert.True(WebhookSignature.VerifyHeader(secret, ts, body, header));
        Assert.False(WebhookSignature.VerifyHeader(secret, ts, body + " ", header));
        Assert.False(WebhookSignature.VerifyHeader(secret, ts + 1, body, header));
        Assert.False(WebhookSignature.VerifyHeader("other-secret", ts, body, header));
        Assert.False(WebhookSignature.VerifyHeader(secret, ts, body, "t=1"));
    }

    [Fact]
    public void Retry_policy_uses_fixed_backoff_and_dead_letters_after_five_retries()
    {
        var expected = new[]
        {
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(30),
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(6),
        };
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var (status, delay) = WebhookRetryPolicy.Classify(attempt, 500, false);
            Assert.Equal(WebhookDeliveryStatuses.Failed, status);
            Assert.Equal(expected[attempt - 1], delay);
        }

        Assert.Equal(
            (WebhookDeliveryStatuses.DeadLetter, (TimeSpan?)null),
            WebhookRetryPolicy.Classify(6, 500, false));
        Assert.Equal(
            (WebhookDeliveryStatuses.DeadLetter, (TimeSpan?)null),
            WebhookRetryPolicy.Classify(6, null, true));
        Assert.Equal(
            (WebhookDeliveryStatuses.Succeeded, (TimeSpan?)null),
            WebhookRetryPolicy.Classify(1, 204, false));
    }

    [Theory]
    [InlineData(408, true)]
    [InlineData(425, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(301, false)]
    [InlineData(302, false)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(422, false)]
    public void Retryable_status_classification_follows_spec(int statusCode, bool expected)
    {
        Assert.Equal(expected, WebhookRetryPolicy.IsRetryableStatus(statusCode));
        var (status, _) = WebhookRetryPolicy.Classify(1, statusCode, false);
        Assert.Equal(expected ? WebhookDeliveryStatuses.Failed : WebhookDeliveryStatuses.DeadLetter, status);
    }

    [Fact]
    public void Url_guard_rejects_non_https_by_default_and_allows_http_only_when_configured()
    {
        var strict = new WebhookUrlGuardOptions();
        Assert.NotNull(WebhookUrlGuard.ValidateSyntax("http://example.com/hook", strict, out _));
        Assert.Null(WebhookUrlGuard.ValidateSyntax("https://example.com/hook", strict, out var uri));
        Assert.Equal("https://example.com/hook", uri!.ToString());

        var lenient = new WebhookUrlGuardOptions { AllowHttp = true };
        Assert.Null(WebhookUrlGuard.ValidateSyntax("http://example.com/hook", lenient, out _));
        Assert.NotNull(WebhookUrlGuard.ValidateSyntax("https://user:pass@example.com/hook", lenient, out _));
        Assert.NotNull(WebhookUrlGuard.ValidateSyntax("https://example.com/hook#frag", lenient, out _));
        Assert.NotNull(WebhookUrlGuard.ValidateSyntax("ftp://example.com/hook", lenient, out _));
        Assert.NotNull(WebhookUrlGuard.ValidateSyntax(new string('a', 3000), lenient, out _));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:10.0.0.5")]
    public void Url_guard_rejects_private_loopback_and_reserved_addresses(string address)
    {
        Assert.True(WebhookUrlGuard.IsDisallowedAddress(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    public void Url_guard_accepts_public_addresses(string address)
    {
        Assert.False(WebhookUrlGuard.IsDisallowedAddress(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task Url_guard_uses_injected_resolver_and_honours_allowed_hosts()
    {
        var options = new WebhookUrlGuardOptions
        {
            AllowHttp = true,
            AllowedHosts = ["hooks.internal"],
        };
        var resolver = new FakeDnsResolver("hooks.example.com", IPAddress.Parse("10.0.0.8"));
        var uri = new Uri("https://hooks.example.com/receive");

        Assert.Contains("private", (await WebhookUrlGuard.ValidateResolvedAsync(uri, options, resolver))!, StringComparison.OrdinalIgnoreCase);

        resolver.Addresses = [IPAddress.Parse("93.184.216.34")];
        Assert.Null(await WebhookUrlGuard.ValidateResolvedAsync(uri, options, resolver));

        resolver.Addresses = [IPAddress.Parse("127.0.0.1")];
        Assert.Null(await WebhookUrlGuard.ValidateResolvedAsync(new Uri("https://hooks.internal/receive"), options, resolver));
    }

    [Fact]
    public void Event_catalog_normalizes_and_builds_canonical_envelope()
    {
        Assert.True(WebhookEventCatalog.TryNormalize(
            ["JOB.SUCCEEDED", " job.succeeded ", "webhook.test"],
            out var normalized,
            out _));
        Assert.Equal(["job.succeeded", "webhook.test"], normalized);

        Assert.False(WebhookEventCatalog.TryNormalize(["invoice.posted"], out _, out var error));
        Assert.Contains("invoice.posted", error);
        Assert.False(WebhookEventCatalog.TryNormalize([], out _, out _));

        var eventId = Guid.NewGuid();
        var occurred = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var envelope = WebhookEventCatalog.BuildEnvelope(
            eventId,
            WebhookEventCatalog.JobSucceeded,
            "C000001",
            occurred,
            JsonSerializer.SerializeToElement(new { jobId = 42 }, Json));
        Assert.Equal(eventId.ToString("D"), envelope.GetProperty("id").GetString());
        Assert.Equal("job.succeeded", envelope.GetProperty("type").GetString());
        Assert.Equal("C000001", envelope.GetProperty("companyId").GetString());
        Assert.Equal("2026-12-30T12:00:00.0000000+00:00", envelope.GetProperty("occurredAt").GetString());
        Assert.Equal(42, envelope.GetProperty("data").GetProperty("jobId").GetInt32());
    }

    [Fact]
    public async Task Subscription_workflow_validates_name_url_events_and_generates_256_bit_secret()
    {
        var options = new WebhookUrlGuardOptions();
        var workflow = new WebhookSubscriptionWorkflow(options, new FakeDnsResolver("hooks.example.com", IPAddress.Parse("93.184.216.34")));

        var valid = await workflow.ValidateAsync(new WebhookSubscriptionDraft
        {
            Name = "ERP sync",
            TargetUrl = "https://hooks.example.com/receive",
            EventTypes = ["job.succeeded", "job.failed"],
            Description = "Orders",
            IsActive = true,
        }, isCreate: true);
        Assert.Null(valid.Error);
        Assert.Equal(["job.failed", "job.succeeded"], valid.Command!.EventTypes);
        Assert.Equal("ERP sync", valid.Command.Name);
        Assert.True(valid.Command.RotateSecret);

        var secret = WebhookSubscriptionWorkflow.GenerateSecret();
        Assert.StartsWith("whsec_", secret);
        Assert.Equal(6 + 43, secret.Length);
        Assert.EndsWith("…", WebhookSubscriptionWorkflow.SecretPrefix(secret));

        Assert.NotNull((await workflow.ValidateAsync(new WebhookSubscriptionDraft { Name = " ", TargetUrl = "https://hooks.example.com", EventTypes = ["job.succeeded"] }, true)).Error);
        Assert.NotNull((await workflow.ValidateAsync(new WebhookSubscriptionDraft { Name = "Bad", TargetUrl = "http://hooks.example.com", EventTypes = ["job.succeeded"] }, true)).Error);
        Assert.NotNull((await workflow.ValidateAsync(new WebhookSubscriptionDraft { Name = "Bad", TargetUrl = "https://hooks.example.com", EventTypes = ["invoice.posted"] }, true)).Error);
        Assert.NotNull((await workflow.ValidateAsync(new WebhookSubscriptionDraft { Name = new string('x', 121), TargetUrl = "https://hooks.example.com", EventTypes = ["job.succeeded"] }, true)).Error);
    }

    [Fact]
    public async Task Dispatcher_signs_successful_delivery_and_verifies_headers()
    {
        var store = new FakeWebhookStore();
        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var payload = WebhookEventCatalog.BuildEnvelope(eventId, WebhookEventCatalog.JobSucceeded, "C000001", DateTimeOffset.UtcNow, JsonDocument.Parse("{}").RootElement);
        store.Due.Add(new WebhookDueDelivery(
            new WebhookDeliveryRecord(deliveryId, "C000001", Guid.NewGuid(), eventId, "job.succeeded", "pending", 0, DateTimeOffset.UtcNow, null, null, null, DateTimeOffset.UtcNow, null),
            "https://hooks.example.com/receive",
            "whsec_secret",
            payload,
            DateTimeOffset.UtcNow));

        var http = new FakeWebhookClient(_ => new WebhookHttpResponse(200, "ok", null));
        var engine = new WebhookDispatcherEngine(store, http, new WebhookUrlGuardOptions(), new FakeDnsResolver("hooks.example.com", IPAddress.Parse("93.184.216.34")));

        Assert.Equal(1, await engine.ProcessDueAsync());
        var call = Assert.Single(http.Calls);
        Assert.Equal(payload.GetRawText(), call.Body);
        Assert.Equal(eventId.ToString("D"), call.Headers["X-Tralanz-Event-Id"]);
        Assert.Equal("job.succeeded", call.Headers["X-Tralanz-Event-Type"]);
        Assert.Equal("application/json", call.Headers["Content-Type"]);
        Assert.True(WebhookSignature.VerifyHeader(
            "whsec_secret",
            long.Parse(call.Headers["X-Tralanz-Timestamp"]),
            call.Body,
            call.Headers[WebhookSignature.HeaderName]));

        var result = Assert.Single(store.Results);
        Assert.Equal(WebhookDeliveryStatuses.Succeeded, result.Value.Status);
        Assert.Equal(1, result.Value.Attempts);
        Assert.NotNull(result.Value.CompletedAt);
    }

    [Fact]
    public async Task Dispatcher_retries_5xx_and_dead_letters_4xx_and_ssrf_without_http_call()
    {
        var store = new FakeWebhookStore();
        var payload = JsonDocument.Parse("{\"id\":\"e1\"}").RootElement.Clone();
        var now = DateTimeOffset.UtcNow;
        store.Due.Add(MakeDue(Guid.NewGuid(), "https://hooks.example.com/retry", "sec", payload, attempts: 1, now));
        store.Due.Add(MakeDue(Guid.NewGuid(), "https://hooks.example.com/bad", "sec", payload, attempts: 0, now));
        store.Due.Add(MakeDue(Guid.NewGuid(), "https://internal.example.com/hook", "sec", payload, attempts: 0, now));

        var dns = new FakeDnsResolver("hooks.example.com", IPAddress.Parse("93.184.216.34"));
        dns.Extra["internal.example.com"] = [IPAddress.Parse("169.254.169.254")];
        var http = new FakeWebhookClient(request =>
            request.AbsolutePath == "/retry"
                ? new WebhookHttpResponse(503, "busy", null)
                : new WebhookHttpResponse(400, "bad request", null));
        var engine = new WebhookDispatcherEngine(store, http, new WebhookUrlGuardOptions(), dns);

        Assert.Equal(3, await engine.ProcessDueAsync());
        Assert.Equal(2, http.Calls.Count); // SSRF target never contacted
        Assert.Equal(3, store.Results.Count);
        Assert.Contains(store.Results.Values, r => r.Status == WebhookDeliveryStatuses.Failed && r.Attempts == 2 && r.NextAttemptAt > now.AddMinutes(4));
        Assert.Contains(store.Results.Values, r => r.Status == WebhookDeliveryStatuses.DeadLetter && r.LastStatusCode == 400);
        Assert.Contains(store.Results.Values, r => r.Status == WebhookDeliveryStatuses.DeadLetter && r.LastError!.Contains("private"));
    }

    [Fact]
    public async Task Dispatcher_dead_letters_after_transport_errors_exhaust_retries()
    {
        var store = new FakeWebhookStore();
        store.Due.Add(MakeDue(Guid.NewGuid(), "https://hooks.example.com/down", "sec", JsonDocument.Parse("{}").RootElement.Clone(), attempts: 5, DateTimeOffset.UtcNow));
        var http = new FakeWebhookClient(_ => new WebhookHttpResponse(null, null, "connection refused"));
        var engine = new WebhookDispatcherEngine(store, http, new WebhookUrlGuardOptions(), new FakeDnsResolver("hooks.example.com", IPAddress.Parse("93.184.216.34")));

        await engine.ProcessDueAsync();
        var result = Assert.Single(store.Results).Value;
        Assert.Equal(WebhookDeliveryStatuses.DeadLetter, result.Status);
        Assert.Equal(6, result.Attempts);
        Assert.Null(result.NextAttemptAt);
    }

    [Fact]
    public void Build_attempt_result_truncates_excerpt_and_error()
    {
        var now = DateTimeOffset.UtcNow;
        var result = WebhookDispatcherEngine.BuildAttemptResult(
            1,
            new WebhookHttpResponse(500, new string('x', 9000), null),
            now);
        Assert.Equal(WebhookDeliveryStatuses.Failed, result.Status);
        Assert.InRange(result.NextAttemptAt!.Value, now.AddSeconds(59), now.AddSeconds(61));
        Assert.Equal(WebhookDispatcherEngine.MaxResponseExcerptLength, result.ResponseExcerpt!.Length);
        Assert.Equal("HTTP 500", result.LastError);
    }

    private static WebhookDueDelivery MakeDue(
        Guid deliveryId,
        string targetUrl,
        string secret,
        JsonElement payload,
        int attempts,
        DateTimeOffset now) =>
        new(
            new WebhookDeliveryRecord(deliveryId, "C000001", Guid.NewGuid(), Guid.NewGuid(), "job.succeeded", "pending", attempts, now, null, null, null, now, null),
            targetUrl,
            secret,
            payload,
            now);

    private sealed class FakeDnsResolver(string host, params IPAddress[] addresses) : IWebhookDnsResolver
    {
        public IReadOnlyList<IPAddress> Addresses { get; set; } = addresses;

        public Dictionary<string, IPAddress[]> Extra { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IPAddress>>(
                string.Equals(hostName, host, StringComparison.OrdinalIgnoreCase) ? Addresses :
                Extra.TryGetValue(hostName, out var list) ? list : Addresses);
    }

    private sealed class FakeWebhookClient(Func<Uri, WebhookHttpResponse> respond) : IWebhookHttpClient
    {
        public List<(Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)> Calls { get; } = [];

        public Task<WebhookHttpResponse> PostAsync(
            Uri uri,
            IReadOnlyDictionary<string, string> headers,
            string rawBody,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((uri, headers, rawBody));
            return Task.FromResult(respond(uri));
        }
    }

    private sealed class FakeWebhookStore : IWebhookStore
    {
        public List<WebhookDueDelivery> Due { get; } = [];

        public Dictionary<Guid, WebhookDeliveryResult> Results { get; } = [];

        public Task<IReadOnlyList<WebhookSubscriptionRecord>> ListSubscriptionsAsync(string companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WebhookSubscriptionRecord>>([]);

        public Task<WebhookSubscriptionRecord?> GetSubscriptionAsync(string companyId, Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<WebhookSubscriptionRecord?>(null);

        public Task<WebhookSubscriptionWriteOutcome> CreateSubscriptionAsync(string companyId, string? actorUserId, WebhookSubscriptionCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WebhookSubscriptionWriteOutcome> UpdateSubscriptionAsync(string companyId, Guid id, string? actorUserId, WebhookSubscriptionCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WebhookSubscriptionWriteOutcome> DeleteSubscriptionAsync(string companyId, Guid id, string? actorUserId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Guid?> CreateTestDeliveryAsync(string companyId, Guid subscriptionId, string? actorUserId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WebhookDeliveryPage> ListDeliveriesAsync(string companyId, Guid subscriptionId, string? status, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WebhookDeliveryPage([], 0));

        public Task<WebhookRetryOutcome> RetryDeliveryAsync(string companyId, Guid deliveryId, string? actorUserId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WebhookDueDelivery>> ClaimDueDeliveriesAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WebhookDueDelivery>>(Due.Take(limit).ToArray());

        public Task SaveDeliveryResultAsync(Guid deliveryId, WebhookDeliveryResult result, CancellationToken cancellationToken = default)
        {
            Results[deliveryId] = result;
            return Task.CompletedTask;
        }

        public Task<Guid> PublishOutboxAsync(string companyId, string eventType, JsonElement data, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());
    }
}
