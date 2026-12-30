using System.Net.Http.Json;
using System.Text.Json;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging;

namespace Citus.Business.Blazor.Services;

/// <summary>Outcome of a cancel/retry command against the job center API.</summary>
public sealed record class JobActionResult(bool Succeeded, JobSummary? Job, string? ErrorMessage);

/// <summary>
/// HTTP client for <c>/accounting/jobs</c>. Read failures degrade gracefully
/// (empty page / empty event list); mutations carry a user-displayable
/// message when the server rejects the request (404 / 409).
/// </summary>
public sealed class JobClient(HttpClient httpClient, ILogger<JobClient> logger)
{
    public async Task<PagedList<JobSummary>> ListPageAsync(
        int page,
        int pageSize,
        string? status = null,
        string? query = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var queryString = new List<string> { $"page={page}", $"pageSize={pageSize}" };
            if (!string.IsNullOrWhiteSpace(status)) queryString.Add($"status={Uri.EscapeDataString(status)}");
            if (!string.IsNullOrWhiteSpace(query)) queryString.Add($"q={Uri.EscapeDataString(query)}");

            using var response = await httpClient.GetAsync(
                $"accounting/jobs?{string.Join('&', queryString)}",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PagedList<JobSummary>.Empty(page, pageSize);
            }

            return await PagedList<JobSummary>.ReadAsync(response, page, pageSize, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read jobs (page={Page}).", page);
            return PagedList<JobSummary>.Empty(page, pageSize);
        }
    }

    public async Task<JobSummary?> GetAsync(
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync(
                $"accounting/jobs/{jobId:D}",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadFromJsonAsync<JobSummary>(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read job {JobId}.", jobId);
            return null;
        }
    }

    public async Task<IReadOnlyList<JobEventSummary>> ListEventsAsync(
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await httpClient.GetFromJsonAsync<JobEventSummary[]>(
                $"accounting/jobs/{jobId:D}/events",
                cancellationToken);
            return rows ?? Array.Empty<JobEventSummary>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read events for job {JobId}.", jobId);
            return Array.Empty<JobEventSummary>();
        }
    }

    public Task<JobActionResult> CancelAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        PostActionAsync($"accounting/jobs/{jobId:D}/cancel", cancellationToken);

    public Task<JobActionResult> RetryAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        PostActionAsync($"accounting/jobs/{jobId:D}/retry", cancellationToken);

    private async Task<JobActionResult> PostActionAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClient.PostAsync(url, content: null, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var job = await response.Content.ReadFromJsonAsync<JobSummary>(cancellationToken);
                return new JobActionResult(true, job, null);
            }

            var message = await ReadErrorMessageAsync(response, cancellationToken);
            return new JobActionResult(
                false,
                null,
                message ?? $"Request failed with status code {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job action failed for {Url}.", url);
            return new JobActionResult(false, null, "Unable to reach the server.");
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
