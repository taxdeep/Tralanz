using System.Net;
using System.Text;
using System.Text.Json;
using Citus.Business.Blazor.Services;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

public sealed class ApiKeyClientTests
{
    private const string KeyJson =
        """
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "name": "Reporting export",
          "keyPrefix": "trz_ab12cd34",
          "scopes": ["customers:read", "jobs:read"],
          "createdByUserId": "U000001",
          "createdAt": "2026-12-30T10:00:00Z",
          "lastUsedAt": null,
          "expiresAt": "2027-01-30T10:00:00Z",
          "revokedAt": null,
          "revokedByUserId": null
        }
        """;

    [Fact]
    public async Task ListAsync_reads_summaries_without_token()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, $"[{KeyJson}]"));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new ApiKeyClient(httpClient, NullLogger<ApiKeyClient>.Instance);

        var rows = await client.ListAsync();

        var key = Assert.Single(rows);
        Assert.Equal("Reporting export", key.Name);
        Assert.Equal("trz_ab12cd34", key.KeyPrefix);
        Assert.Equal(new[] { "customers:read", "jobs:read" }, key.Scopes);
        Assert.Null(key.Token);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("http://localhost/accounting/platform/api-keys", handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task ListAsync_degrades_to_empty_on_failure()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, """{"message":"boom"}"""));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new ApiKeyClient(httpClient, NullLogger<ApiKeyClient>.Instance);

        var rows = await client.ListAsync();

        Assert.Empty(rows);
    }

    [Fact]
    public async Task CreateAsync_posts_name_scopes_and_expiry_and_returns_plaintext_once()
    {
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Created,
            KeyJsonWithToken("trz_ab12cd34_secretvalue")));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new ApiKeyClient(httpClient, NullLogger<ApiKeyClient>.Instance);
        var expiresAt = new DateTimeOffset(2027, 1, 30, 10, 0, 0, TimeSpan.Zero);

        var outcome = await client.CreateAsync(new ApiKeyCreateRequest(
            "Reporting export",
            new[] { "customers:read", "jobs:read" },
            expiresAt));

        Assert.True(outcome.Succeeded, outcome.ErrorMessage);
        Assert.Null(outcome.ErrorMessage);
        Assert.Equal("trz_ab12cd34_secretvalue", outcome.Key!.Token);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://localhost/accounting/platform/api-keys", handler.LastRequest.RequestUri!.ToString());

        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("Reporting export", body.RootElement.GetProperty("name").GetString());
        Assert.Equal(
            new[] { "customers:read", "jobs:read" },
            body.RootElement.GetProperty("scopes").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal("2027-01-30T10:00:00+00:00", body.RootElement.GetProperty("expiresAt").GetString());
    }

    [Fact]
    public async Task CreateAsync_surfaces_422_message()
    {
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.UnprocessableEntity,
            """{"message":"API key name is required."}"""));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new ApiKeyClient(httpClient, NullLogger<ApiKeyClient>.Instance);

        var outcome = await client.CreateAsync(new ApiKeyCreateRequest(" ", Array.Empty<string>(), null));

        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.Key);
        Assert.Equal("API key name is required.", outcome.ErrorMessage);
    }

    [Fact]
    public async Task RevokeAsync_posts_to_revoke_endpoint_and_surfaces_404_message()
    {
        var keyId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith($"/{keyId:D}/revoke", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, KeyJson.Replace("\"revokedAt\": null", "\"revokedAt\": \"2026-12-30T11:00:00Z\""))
                : Json(HttpStatusCode.NotFound, """{"message":"API key was not found in the active company."}"""));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new ApiKeyClient(httpClient, NullLogger<ApiKeyClient>.Instance);

        var outcome = await client.RevokeAsync(keyId);

        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.Key!.RevokedAt);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(
            $"http://localhost/accounting/platform/api-keys/{keyId:D}/revoke",
            handler.LastRequest.RequestUri!.ToString());

        var missing = await client.RevokeAsync(Guid.NewGuid());
        Assert.False(missing.Succeeded);
        Assert.Equal("API key was not found in the active company.", missing.ErrorMessage);
    }

    private static string KeyJsonWithToken(string token)
    {
        var trimmed = KeyJson.TrimEnd();
        return trimmed[..^1] + ",\n  \"token\": \"" + token + "\"\n}";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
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
