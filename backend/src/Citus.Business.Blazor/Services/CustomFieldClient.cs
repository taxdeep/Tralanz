using System.Net.Http.Json;
using System.Text.Json;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging;

namespace Citus.Business.Blazor.Services;

/// <summary>
/// HTTP client for P2.1 custom fields. Mirrors the
/// <c>/accounting/custom-fields</c> (definition management) and
/// <c>/accounting/custom-field-values</c> (per-entity values) surfaces.
/// Read failures degrade to empty/null; mutation failures surface the
/// server's message and field-level errors.
/// </summary>
public sealed class CustomFieldClient(HttpClient httpClient, ILogger<CustomFieldClient> logger)
{
    public async Task<IReadOnlyList<CustomFieldDefinitionSummary>> ListDefinitionsAsync(
        string? entityName = null,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var query = new List<string>();
            if (!string.IsNullOrWhiteSpace(entityName))
            {
                query.Add($"entityName={Uri.EscapeDataString(entityName)}");
            }

            if (includeInactive)
            {
                query.Add("includeInactive=true");
            }

            var url = "accounting/custom-fields" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
            var rows = await httpClient.GetFromJsonAsync<CustomFieldDefinitionSummary[]>(url, cancellationToken);
            return rows ?? Array.Empty<CustomFieldDefinitionSummary>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read custom field definitions.");
            return Array.Empty<CustomFieldDefinitionSummary>();
        }
    }

    public Task<CustomFieldDefinitionOutcome> CreateDefinitionAsync(
        CustomFieldDefinitionPayload payload,
        CancellationToken cancellationToken = default)
        => SendDefinitionAsync(HttpMethod.Post, "accounting/custom-fields", payload, cancellationToken);

    public Task<CustomFieldDefinitionOutcome> UpdateDefinitionAsync(
        Guid id,
        CustomFieldDefinitionPayload payload,
        CancellationToken cancellationToken = default)
        => SendDefinitionAsync(HttpMethod.Put, $"accounting/custom-fields/{id:D}", payload, cancellationToken);

    public async Task<CustomFieldDefinitionOutcome> SetActiveAsync(
        Guid id,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        var path = isActive
            ? $"accounting/custom-fields/{id:D}/activate"
            : $"accounting/custom-fields/{id:D}/deactivate";
        try
        {
            using var response = await httpClient.PostAsync(path, content: null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var (message, fieldErrors) = await ReadErrorAsync(response, cancellationToken);
                return new CustomFieldDefinitionOutcome(false, null, message, fieldErrors);
            }

            var saved = await response.Content.ReadFromJsonAsync<CustomFieldDefinitionSummary>(cancellationToken);
            return new CustomFieldDefinitionOutcome(true, saved, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to toggle custom field active flag.");
            return new CustomFieldDefinitionOutcome(false, null, "Unable to reach the server. Please try again.");
        }
    }

    public async Task<CustomFieldDefinitionOutcome> DeleteDefinitionAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.DeleteAsync($"accounting/custom-fields/{id:D}", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var (message, fieldErrors) = await ReadErrorAsync(response, cancellationToken);
                return new CustomFieldDefinitionOutcome(false, null, message, fieldErrors);
            }

            return new CustomFieldDefinitionOutcome(true, null, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to delete custom field definition.");
            return new CustomFieldDefinitionOutcome(false, null, "Unable to reach the server. Please try again.");
        }
    }

    public async Task<CustomFieldValueSetSummary?> GetValuesAsync(
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"accounting/custom-field-values/{Uri.EscapeDataString(entityName)}/{entityId:D}";
            return await httpClient.GetFromJsonAsync<CustomFieldValueSetSummary>(url, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read custom field values for {EntityName}/{EntityId}.", entityName, entityId);
            return null;
        }
    }

    public async Task<CustomFieldValueSaveOutcome> SaveValuesAsync(
        string entityName,
        Guid entityId,
        IReadOnlyDictionary<string, JsonElement> values,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"accounting/custom-field-values/{Uri.EscapeDataString(entityName)}/{entityId:D}";
            using var content = JsonContent.Create(new { values });
            using var response = await httpClient.PutAsync(url, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var (message, fieldErrors) = await ReadErrorAsync(response, cancellationToken);
                return new CustomFieldValueSaveOutcome(false, null, message, fieldErrors);
            }

            var saved = await response.Content.ReadFromJsonAsync<CustomFieldValueSetSummary>(cancellationToken);
            return new CustomFieldValueSaveOutcome(true, saved, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to save custom field values for {EntityName}/{EntityId}.", entityName, entityId);
            return new CustomFieldValueSaveOutcome(false, null, "Unable to reach the server. Please try again.");
        }
    }

    private async Task<CustomFieldDefinitionOutcome> SendDefinitionAsync(
        HttpMethod method,
        string path,
        CustomFieldDefinitionPayload payload,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path)
            {
                Content = JsonContent.Create(payload),
            };
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var (message, fieldErrors) = await ReadErrorAsync(response, cancellationToken);
                return new CustomFieldDefinitionOutcome(false, null, message, fieldErrors);
            }

            var saved = await response.Content.ReadFromJsonAsync<CustomFieldDefinitionSummary>(cancellationToken);
            return new CustomFieldDefinitionOutcome(true, saved, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to save custom field definition.");
            return new CustomFieldDefinitionOutcome(false, null, "Unable to reach the server. Please try again.");
        }
    }

    private static async Task<(string? Message, IReadOnlyDictionary<string, string>? FieldErrors)> ReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        string? message = null;
        Dictionary<string, string>? fieldErrors = null;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (document.RootElement.TryGetProperty("message", out var messageElement) &&
                        messageElement.ValueKind == JsonValueKind.String)
                    {
                        message = messageElement.GetString();
                    }

                    if (document.RootElement.TryGetProperty("fieldErrors", out var errorsElement) &&
                        errorsElement.ValueKind == JsonValueKind.Object)
                    {
                        fieldErrors = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var property in errorsElement.EnumerateObject())
                        {
                            fieldErrors[property.Name] = property.Value.GetString() ?? string.Empty;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to the raw-text / status-code fallback below.
            }
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(raw)
                ? $"Request failed with status code {(int)response.StatusCode}."
                : raw;
        }

        return (message, fieldErrors);
    }
}

public sealed record CustomFieldDefinitionPayload(
    string EntityName,
    string FieldKey,
    string Label,
    string FieldType,
    IReadOnlyList<CustomFieldOption> Options,
    CustomFieldValidation Validation,
    string? ReadPermission,
    string? WritePermission,
    int DisplayOrder,
    bool IsActive);

public sealed record CustomFieldDefinitionOutcome(
    bool Succeeded,
    CustomFieldDefinitionSummary? Saved,
    string? ErrorMessage,
    IReadOnlyDictionary<string, string>? FieldErrors = null);

public sealed record CustomFieldValueSaveOutcome(
    bool Succeeded,
    CustomFieldValueSetSummary? Saved,
    string? ErrorMessage,
    IReadOnlyDictionary<string, string>? FieldErrors = null);
