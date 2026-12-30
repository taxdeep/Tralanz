using System.Net.Http.Json;
using System.Text.Json;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging;

namespace Citus.Business.Blazor.Services;

/// <summary>Create payload posted to <c>/accounting/platform/api-keys</c>.</summary>
public sealed record class ApiKeyCreateRequest(string Name, IReadOnlyList<string> Scopes, DateTimeOffset? ExpiresAt);

/// <summary>Outcome of a create/revoke command against the API key management endpoints.</summary>
public sealed record class ApiKeyMutationResult(bool Succeeded, ApiKeySummary? Key, string? ErrorMessage);

/// <summary>
/// HTTP client for <c>/accounting/platform/api-keys</c>. List failures degrade
/// to an empty list; mutations return a user-displayable message when the
/// server rejects the request (422 / 404 / 409).
/// </summary>
public sealed class ApiKeyClient(HttpClient httpClient, ILogger<ApiKeyClient> logger)
{
    public async Task<IReadOnlyList<ApiKeySummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await httpClient.GetFromJsonAsync<ApiKeySummary[]>(
                "accounting/platform/api-keys",
                cancellationToken);
            return rows ?? Array.Empty<ApiKeySummary>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read API keys.");
            return Array.Empty<ApiKeySummary>();
        }
    }

    public async Task<ApiKeyMutationResult> CreateAsync(
        ApiKeyCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                "accounting/platform/api-keys",
                request,
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var key = await response.Content.ReadFromJsonAsync<ApiKeySummary>(cancellationToken);
                return key is null
                    ? new ApiKeyMutationResult(false, null, "The server returned an empty API key response.")
                    : new ApiKeyMutationResult(true, key, null);
            }

            var message = await ReadErrorMessageAsync(response, cancellationToken);
            return new ApiKeyMutationResult(
                false,
                null,
                message ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to create API key.");
            return new ApiKeyMutationResult(false, null, "Unable to reach the server.");
        }
    }

    public async Task<ApiKeyMutationResult> RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var url = $"accounting/platform/api-keys/{id:D}/revoke";
        try
        {
            using var response = await httpClient.PostAsync(url, content: null, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var key = await response.Content.ReadFromJsonAsync<ApiKeySummary>(cancellationToken);
                return new ApiKeyMutationResult(true, key, null);
            }

            var message = await ReadErrorMessageAsync(response, cancellationToken);
            return new ApiKeyMutationResult(
                false,
                null,
                message ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to revoke API key {KeyId}.", id);
            return new ApiKeyMutationResult(false, null, "Unable to reach the server.");
        }
    }

    private static async Task<string?> ReadErrorMessageAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in new[] { "message", "detail", "title" })
            {
                if (document.RootElement.TryGetProperty(property, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
