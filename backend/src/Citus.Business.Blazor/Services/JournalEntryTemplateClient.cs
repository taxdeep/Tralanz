using System.Net;
using System.Net.Http.Json;

namespace Citus.Business.Blazor.Services;

public sealed record JournalEntryTemplateLineDto(
    int LineNumber,
    Guid AccountId,
    string AccountCode,
    string AccountName,
    string Direction,
    string AmountMode,
    decimal Amount,
    string Description,
    string Memo);

public sealed record JournalEntryTemplateDto(
    Guid Id,
    string CompanyId,
    string Name,
    string? Description,
    IReadOnlyList<JournalEntryTemplateLineDto> Lines,
    bool IsActive,
    DateTimeOffset CreatedAt,
    string? CreatedByUserId,
    DateTimeOffset UpdatedAt,
    string? UpdatedByUserId);

public sealed record JournalEntryRepeatLineDto(
    Guid AccountId,
    string AccountCode,
    string AccountName,
    string Description,
    decimal Debit,
    decimal Credit);

public sealed record JournalEntryRepeatDraftDto(
    string DisplayNumber,
    string TransactionCurrencyCode,
    IReadOnlyList<JournalEntryRepeatLineDto> Lines);

public sealed record TemplateMutationOutcome(
    bool Succeeded,
    string Message,
    JournalEntryTemplateDto? Template = null);

/// <summary>
/// Client for company-scoped journal entry templates and the "Repeat last"
/// manual journal query. Failures degrade to an outcome with a readable
/// message; no template call can post an entry.
/// </summary>
public sealed class JournalEntryTemplateClient(HttpClient httpClient, ILogger<JournalEntryTemplateClient> logger)
{
    public async Task<IReadOnlyList<JournalEntryTemplateDto>> ListAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await httpClient.GetFromJsonAsync<JournalEntryTemplateDto[]>(
                $"accounting/journal-entry-templates?activeOnly={activeOnly.ToString().ToLowerInvariant()}",
                cancellationToken);
            return rows ?? Array.Empty<JournalEntryTemplateDto>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to load journal entry templates.");
            return Array.Empty<JournalEntryTemplateDto>();
        }
    }

    public async Task<TemplateMutationOutcome> CreateAsync(
        string name,
        string? description,
        IReadOnlyList<JournalEntryTemplateLineDto> lines,
        CancellationToken cancellationToken = default) =>
        await SendAsync(
            HttpMethod.Post,
            "accounting/journal-entry-templates",
            new TemplateWritePayload(name, description, lines, null),
            cancellationToken);

    public async Task<TemplateMutationOutcome> UpdateAsync(
        Guid id,
        string name,
        string? description,
        IReadOnlyList<JournalEntryTemplateLineDto> lines,
        bool isActive,
        CancellationToken cancellationToken = default) =>
        await SendAsync(
            HttpMethod.Put,
            $"accounting/journal-entry-templates/{id:D}",
            new TemplateWritePayload(name, description, lines, isActive),
            cancellationToken);

    public async Task<TemplateMutationOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.DeleteAsync(
                $"accounting/journal-entry-templates/{id:D}",
                cancellationToken);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            {
                return new TemplateMutationOutcome(true, "Template deleted.");
            }
            return new TemplateMutationOutcome(false, await ReadErrorAsync(response, cancellationToken));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to delete journal entry template {TemplateId}.", id);
            return new TemplateMutationOutcome(false, "Could not delete the template.");
        }
    }

    public async Task<JournalEntryRepeatDraftDto?> GetLastManualJournalAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync("accounting/journal-entry-repeat/last", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JournalEntryRepeatDraftDto>(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to load the last manual journal for repeat.");
            return null;
        }
    }

    private async Task<TemplateMutationOutcome> SendAsync(
        HttpMethod method,
        string uri,
        TemplateWritePayload payload,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, uri) { Content = JsonContent.Create(payload) };
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new TemplateMutationOutcome(false, await ReadErrorAsync(response, cancellationToken));
            }
            var template = await response.Content.ReadFromJsonAsync<JournalEntryTemplateDto>(cancellationToken);
            return new TemplateMutationOutcome(true, "Template saved.", template);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to save journal entry template at {Uri}.", uri);
            return new TemplateMutationOutcome(false, "Could not save the template.");
        }
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<ErrorBody>(cancellationToken);
            if (!string.IsNullOrWhiteSpace(body?.Message))
            {
                return body.Message;
            }
        }
        catch (Exception)
        {
            // Fall through to the status-code message.
        }
        return $"Template request failed (HTTP {(int)response.StatusCode}).";
    }

    private sealed record TemplateWritePayload(
        string Name,
        string? Description,
        IReadOnlyList<JournalEntryTemplateLineDto> Lines,
        bool? IsActive);

    private sealed record ErrorBody(string? Message);
}
