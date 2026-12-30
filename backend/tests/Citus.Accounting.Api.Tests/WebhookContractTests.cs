using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Citus.Accounting.Api.Tests.Infrastructure;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Accounts;
using Citus.Platform.Core.Runtime;
using Citus.Platform.Core.Webhooks;
using Citus.Ui.Shared.Business;
using Citus.Accounting.Api.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Modules.CompanyAccess.Memberships;
using Modules.CompanyAccess.Permissions;
using SharedKernel.Company;
using SharedKernel.Identity;

namespace Citus.Accounting.Api.Tests;

/// <summary>
/// P2.4 HTTP contract for <c>/accounting/platform/webhooks</c>: session and
/// permission gates, subscription validation, one-time secret reveal, test
/// delivery, delivery log paging and dead-letter retry.
/// </summary>
public sealed class WebhookContractTests
{
    [Fact]
    public async Task Unauthenticated_requests_are_rejected()
    {
        using var harness = new WebhookTestHarness();
        using var client = harness.CreateAnonymousClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/accounting/platform/webhooks")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/accounting/platform/webhooks", ValidDraft())).StatusCode);
    }

    [Fact]
    public async Task Create_validates_request_returns_secret_once_and_rejects_duplicate_name()
    {
        using var harness = new WebhookTestHarness();
        using var client = harness.CreateClient();

        var badEvent = await client.PostAsJsonAsync(
            "/accounting/platform/webhooks",
            new WebhookSubscriptionDraft { Name = "Bad", TargetUrl = "https://hooks.example.com/x", EventTypes = ["invoice.posted"] });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badEvent.StatusCode);
        Assert.Contains("invoice.posted", await badEvent.Content.ReadAsStringAsync());

        var httpOnly = await client.PostAsJsonAsync(
            "/accounting/platform/webhooks",
            new WebhookSubscriptionDraft { Name = "Bad", TargetUrl = "http://hooks.example.com/x", EventTypes = ["job.succeeded"] });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, httpOnly.StatusCode);

        var created = await client.PostAsJsonAsync("/accounting/platform/webhooks", ValidDraft());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Contains("/accounting/platform/webhooks/", created.Headers.Location!.ToString());
        var body = await created.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var secret = doc.RootElement.GetProperty("secret").GetString()!;
        Assert.StartsWith("whsec_", secret);
        Assert.Equal(6 + 43, secret.Length);
        Assert.DoesNotContain(secret, doc.RootElement.GetProperty("subscription").GetRawText());

        var duplicate = await client.PostAsJsonAsync("/accounting/platform/webhooks", ValidDraft());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var listed = await client.GetFromJsonAsync<WebhookSubscriptionRecord[]>("/accounting/platform/webhooks");
        var row = Assert.Single(listed!);
        Assert.True(row.HasSecret);
        Assert.DoesNotContain(secret, await (await client.GetAsync("/accounting/platform/webhooks")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Update_rotates_secret_and_deactivation_blocks_test_delivery()
    {
        using var harness = new WebhookTestHarness();
        using var client = harness.CreateClient();
        var (id, originalSecret) = await CreateAsync(client);

        var rotated = await client.PutAsJsonAsync(
            $"/accounting/platform/webhooks/{id:D}",
            new WebhookSubscriptionDraft
            {
                Name = "ERP sync v2",
                TargetUrl = "https://hooks.example.com/v2",
                EventTypes = ["job.failed"],
                IsActive = true,
                RotateSecret = true,
            });
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await rotated.Content.ReadAsStringAsync());
        var newSecret = doc.RootElement.GetProperty("secret").GetString()!;
        Assert.StartsWith("whsec_", newSecret);
        Assert.NotEqual(originalSecret, newSecret);

        var deactivated = await client.PutAsJsonAsync(
            $"/accounting/platform/webhooks/{id:D}",
            new WebhookSubscriptionDraft
            {
                Name = "ERP sync v2",
                TargetUrl = "https://hooks.example.com/v2",
                EventTypes = ["job.failed"],
                IsActive = false,
            });
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsync($"/accounting/platform/webhooks/{id:D}/test", null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/accounting/platform/webhooks/{id:D}")).StatusCode);
    }

    [Fact]
    public async Task Test_and_deliveries_list_and_dead_letter_retry_follow_contract()
    {
        using var harness = new WebhookTestHarness();
        using var client = harness.CreateClient();
        var (id, _) = await CreateAsync(client);

        var test = await client.PostAsync($"/accounting/platform/webhooks/{id:D}/test", null);
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        using var testDoc = System.Text.Json.JsonDocument.Parse(await test.Content.ReadAsStringAsync());
        var deliveryId = testDoc.RootElement.GetProperty("deliveryId").GetGuid();
        Assert.NotEqual(Guid.Empty, deliveryId);

        var list = await client.GetAsync($"/accounting/platform/webhooks/{id:D}/deliveries?status=pending&page=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal("1", list.Headers.GetValues("X-Total-Count").Single());
        var rows = await list.Content.ReadFromJsonAsync<WebhookDeliveryRecord[]>();
        var row = Assert.Single(rows!);
        Assert.Equal(deliveryId, row.Id);
        Assert.Equal(WebhookDeliveryStatuses.Pending, row.Status);

        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await client.GetAsync($"/accounting/platform/webhooks/{id:D}/deliveries?status=bogus")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/accounting/platform/webhooks/{Guid.NewGuid():D}/deliveries")).StatusCode);

        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.PostAsync($"/accounting/platform/webhooks/deliveries/{deliveryId:D}/retry", null)).StatusCode);

        harness.Store.MarkDeadLetter(deliveryId);
        var retried = await client.PostAsync($"/accounting/platform/webhooks/deliveries/{deliveryId:D}/retry", null);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var retriedRow = await retried.Content.ReadFromJsonAsync<WebhookDeliveryRecord>();
        Assert.Equal(WebhookDeliveryStatuses.Pending, retriedRow!.Status);
        Assert.Equal(0, retriedRow.Attempts);
    }

    [Fact]
    public async Task Delete_guard_blocks_while_non_terminal_deliveries_exist()
    {
        using var harness = new WebhookTestHarness();
        using var client = harness.CreateClient();
        var (id, _) = await CreateAsync(client);
        await client.PostAsync($"/accounting/platform/webhooks/{id:D}/test", null);

        var blocked = await client.DeleteAsync($"/accounting/platform/webhooks/{id:D}");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("non-terminal deliveries", await blocked.Content.ReadAsStringAsync());

        harness.Store.ClearDeliveries();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/accounting/platform/webhooks/{id:D}")).StatusCode);
        Assert.Empty(await harness.Store.ListSubscriptionsAsync(WebhookTestHarness.CompanyAId));
    }

    [Fact]
    public async Task Missing_manage_permission_is_403_while_view_still_works()
    {
        using var harness = new WebhookTestHarness();
        harness.Permissions.ManageAllowed = false;
        using var client = harness.CreateClient("U000002");
        var (id, _) = await CreateAsync(harness.CreateClient());

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/accounting/platform/webhooks")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PostAsync($"/accounting/platform/webhooks/{id:D}/test", null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/accounting/platform/webhooks", ValidDraft())).StatusCode);
    }

    private static async Task<(Guid Id, string Secret)> CreateAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/accounting/platform/webhooks", ValidDraft());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (
            doc.RootElement.GetProperty("subscription").GetProperty("id").GetGuid(),
            doc.RootElement.GetProperty("secret").GetString()!);
    }

    private static WebhookSubscriptionDraft ValidDraft() => new()
    {
        Name = "ERP sync",
        TargetUrl = "https://hooks.example.com/receive",
        EventTypes = ["job.succeeded", "job.failed"],
        IsActive = true,
        Description = "Orders",
    };

    private sealed class WebhookTestHarness : IDisposable
    {
        public const string CompanyAId = "C000001";

        private readonly WebApplicationFactory<global::Program> _factory;

        public WebhookTestHarness()
        {
            _factory = new AccountingApiApplicationFactory()
                .WithWebHostBuilder(builder =>
                {
                    builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    [
                        KeyValuePair.Create<string, string?>("Platform:Webhooks:AllowedHosts:0", "hooks.example.com"),
                    ]));
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<IWebhookStore>();
                        services.AddSingleton<IWebhookStore>(Store);
                        services.RemoveAll<IPlatformBusinessSessionRepository>();
                        services.AddSingleton<IPlatformBusinessSessionRepository>(new Sessions());
                        services.RemoveAll<IPermissionEvaluator>();
                        services.AddSingleton<IPermissionEvaluator>(Permissions);
                        services.RemoveAll<BusinessSessionDirectory>();
                        services.AddSingleton(new BusinessSessionDirectory(Options.Create(new BusinessSessionOptions
                        {
                            Companies = [new() { Id = CompanyId.FromOrdinal(1), CompanyName = "Hooks Co", CompanyCode = "HOOKS", BaseCurrencyCode = "USD" }],
                            Users = [new() { Id = UserId.FromOrdinal(1), Roles = ["owner"], CompanyIds = [CompanyId.FromOrdinal(1)] },
                                     new() { Id = UserId.FromOrdinal(2), Roles = ["viewer"], CompanyIds = [CompanyId.FromOrdinal(1)] }],
                        })));
                    });
                });
        }

        public FakeWebhookStore Store { get; } = new();

        public FakePermissionEvaluator Permissions { get; } = new();

        public HttpClient CreateAnonymousClient() => _factory.CreateClient();

        public HttpClient CreateClient(string userId = "U000001")
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Add(BusinessAuthHeaderNames.SessionToken, userId == "U000002" ? "viewer-session" : "valid-session");
            client.DefaultRequestHeaders.Add(BusinessSessionHeaderNames.UserId, userId);
            client.DefaultRequestHeaders.Add(BusinessSessionHeaderNames.ActiveCompanyId, CompanyAId);
            return client;
        }

        public void Dispose() => _factory.Dispose();
    }

    private sealed class Sessions : IPlatformBusinessSessionRepository
    {
        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PlatformBusinessSessionResult> ValidateSessionAsync(string sessionToken, CancellationToken cancellationToken) =>
            Task.FromResult(new PlatformBusinessSessionResult
            {
                Succeeded = sessionToken is "valid-session" or "viewer-session",
                UserId = UserId.FromOrdinal(sessionToken == "viewer-session" ? 2 : 1),
                ActiveCompanyId = CompanyId.FromOrdinal(1),
            });

        public Task<PlatformBusinessSessionResult> AuthenticateAsync(string login, string password, TimeSpan sessionLifetime, string? remoteIp, string? userAgent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlatformBusinessSessionResult> SwitchActiveCompanyAsync(string sessionToken, CompanyId activeCompanyId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlatformBusinessSessionResult> CompleteSecondFactorAsync(Guid challengeId, string verificationCode, TimeSpan sessionLifetime, string? remoteIp, string? userAgent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RevokeSessionAsync(string sessionToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakePermissionEvaluator : IPermissionEvaluator
    {
        public bool ManageAllowed { get; set; } = true;

        public Task<bool> IsActiveMemberAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> IsOwnerAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) => Task.FromResult(userId == UserId.FromOrdinal(1));
        public Task<bool> CanPerformOwnerOnlyActionAsync(CompanyId companyId, UserId actorId, string ownerOnlyAction, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> CanAsync(CompanyId companyId, UserId actorId, string permissionToken, CancellationToken cancellationToken) =>
            Task.FromResult(actorId == UserId.FromOrdinal(1) || ManageAllowed || !permissionToken.EndsWith(".manage", StringComparison.Ordinal));
        public Task<GrantAuthorityResult> CanGrantAsync(CompanyId companyId, UserId actorId, UserId targetId, string permissionToken, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeWebhookStore : IWebhookStore
    {
        private readonly List<WebhookSubscriptionRecord> _subscriptions = [];
        private readonly List<WebhookDeliveryRecord> _deliveries = [];

        public Task<IReadOnlyList<WebhookSubscriptionRecord>> ListSubscriptionsAsync(string companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WebhookSubscriptionRecord>>(_subscriptions.Where(s => s.CompanyId == companyId).ToArray());

        public Task<WebhookSubscriptionRecord?> GetSubscriptionAsync(string companyId, Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_subscriptions.FirstOrDefault(s => s.CompanyId == companyId && s.Id == id));

        public Task<WebhookSubscriptionWriteOutcome> CreateSubscriptionAsync(string companyId, string? actorUserId, WebhookSubscriptionCommand command, CancellationToken cancellationToken = default)
        {
            if (_subscriptions.Any(s => s.CompanyId == companyId && string.Equals(s.Name, command.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.DuplicateName, null, null, "Duplicate name."));
            }

            var secret = WebhookSubscriptionWorkflow.GenerateSecret();
            var now = DateTimeOffset.UtcNow;
            var record = new WebhookSubscriptionRecord(
                Guid.NewGuid(), companyId, command.Name, command.TargetUrl, command.EventTypes, command.IsActive,
                command.Description, true, WebhookSubscriptionWorkflow.SecretPrefix(secret), now, actorUserId, now, actorUserId);
            _subscriptions.Add(record);
            return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.Ok, record, secret, null));
        }

        public Task<WebhookSubscriptionWriteOutcome> UpdateSubscriptionAsync(string companyId, Guid id, string? actorUserId, WebhookSubscriptionCommand command, CancellationToken cancellationToken = default)
        {
            var existing = _subscriptions.FirstOrDefault(s => s.CompanyId == companyId && s.Id == id);
            if (existing is null)
            {
                return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.NotFound, null, null, "Not found."));
            }

            if (_subscriptions.Any(s => s.Id != id && s.CompanyId == companyId && string.Equals(s.Name, command.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.DuplicateName, null, null, "Duplicate name."));
            }

            var secret = command.RotateSecret ? WebhookSubscriptionWorkflow.GenerateSecret() : null;
            var updated = existing with
            {
                Name = command.Name,
                TargetUrl = command.TargetUrl,
                EventTypes = command.EventTypes,
                IsActive = command.IsActive,
                Description = command.Description,
                SecretPrefix = secret is not null ? WebhookSubscriptionWorkflow.SecretPrefix(secret) : existing.SecretPrefix,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedByUserId = actorUserId,
            };
            _subscriptions[_subscriptions.IndexOf(existing)] = updated;
            return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.Ok, updated, secret, null));
        }

        public Task<WebhookSubscriptionWriteOutcome> DeleteSubscriptionAsync(string companyId, Guid id, string? actorUserId, CancellationToken cancellationToken = default)
        {
            var existing = _subscriptions.FirstOrDefault(s => s.CompanyId == companyId && s.Id == id);
            if (existing is null)
            {
                return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.NotFound, null, null, "Not found."));
            }

            if (_deliveries.Any(d => d.SubscriptionId == id && d.Status is WebhookDeliveryStatuses.Pending or WebhookDeliveryStatuses.Failed))
            {
                return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.HasPendingDeliveries, existing, null, "This subscription has non-terminal deliveries. Deactivate it instead of deleting."));
            }

            _subscriptions.Remove(existing);
            return Task.FromResult(new WebhookSubscriptionWriteOutcome(WebhookSubscriptionWriteStatus.Ok, existing, null, null));
        }

        public Task<Guid?> CreateTestDeliveryAsync(string companyId, Guid subscriptionId, string? actorUserId, CancellationToken cancellationToken = default)
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.CompanyId == companyId && s.Id == subscriptionId && s.IsActive);
            if (subscription is null)
            {
                return Task.FromResult<Guid?>(null);
            }

            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            _deliveries.Add(new WebhookDeliveryRecord(id, companyId, subscriptionId, Guid.NewGuid(), WebhookEventCatalog.WebhookTest, WebhookDeliveryStatuses.Pending, 0, now, null, null, null, now, null));
            return Task.FromResult<Guid?>(id);
        }

        public Task<WebhookDeliveryPage> ListDeliveriesAsync(string companyId, Guid subscriptionId, string? status, int page, int pageSize, CancellationToken cancellationToken = default)
        {
            var filtered = _deliveries
                .Where(d => d.CompanyId == companyId && d.SubscriptionId == subscriptionId && (status is null || d.Status == status))
                .OrderByDescending(d => d.CreatedAt)
                .ToArray();
            return Task.FromResult(new WebhookDeliveryPage(
                filtered.Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 100)).Take(Math.Clamp(pageSize, 1, 100)).ToArray(),
                filtered.Length));
        }

        public Task<WebhookRetryOutcome> RetryDeliveryAsync(string companyId, Guid deliveryId, string? actorUserId, CancellationToken cancellationToken = default)
        {
            var delivery = _deliveries.FirstOrDefault(d => d.CompanyId == companyId && d.Id == deliveryId);
            if (delivery is null)
            {
                return Task.FromResult(new WebhookRetryOutcome(WebhookRetryStatus.NotFound, null, "Not found."));
            }

            if (delivery.Status != WebhookDeliveryStatuses.DeadLetter)
            {
                return Task.FromResult(new WebhookRetryOutcome(WebhookRetryStatus.NotDeadLetter, delivery, "Only dead-letter deliveries can be retried manually."));
            }

            var retried = delivery with { Status = WebhookDeliveryStatuses.Pending, Attempts = 0, NextAttemptAt = DateTimeOffset.UtcNow, LastStatusCode = null, LastError = null, ResponseExcerpt = null, CompletedAt = null };
            _deliveries[_deliveries.IndexOf(delivery)] = retried;
            return Task.FromResult(new WebhookRetryOutcome(WebhookRetryStatus.Ok, retried, null));
        }

        public void MarkDeadLetter(Guid deliveryId)
        {
            var index = _deliveries.FindIndex(d => d.Id == deliveryId);
            if (index >= 0)
            {
                _deliveries[index] = _deliveries[index] with { Status = WebhookDeliveryStatuses.DeadLetter, Attempts = 6, LastStatusCode = 500, LastError = "HTTP 500" };
            }
        }

        public void ClearDeliveries() => _deliveries.Clear();

        public Task<IReadOnlyList<WebhookDueDelivery>> ClaimDueDeliveriesAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WebhookDueDelivery>>([]);
        public Task SaveDeliveryResultAsync(Guid deliveryId, WebhookDeliveryResult result, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Guid> PublishOutboxAsync(string companyId, string eventType, System.Text.Json.JsonElement data, CancellationToken cancellationToken = default) => Task.FromResult(Guid.NewGuid());
    }
}
