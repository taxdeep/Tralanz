using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging;

namespace Citus.Business.Blazor.Services;

/// <summary>Outcome of an import batch command with details or a user-displayable error.</summary>
public sealed record class ImportActionResult(
    bool Succeeded,
    ImportBatchDetail? Detail,
    string? ErrorMessage,
    IReadOnlyList<string> Errors,
    IReadOnlyList<ImportBatchErrorRow> RowErrors,
    int StatusCode);

/// <summary>Outcome of a validation request (sync detail or queued job id).</summary>
public sealed record class ImportValidateResult(
    bool Succeeded,
    ImportBatchDetail? Detail,
    Guid? JobId,
    string? ErrorMessage,
    IReadOnlyList<string> Errors,
    int StatusCode);

/// <summary>Downloaded error CSV payload.</summary>
public sealed record class ImportErrorsFile(string FileName, string Content);

/// <summary>
/// HTTP client for <c>/accounting/imports</c>. Reads degrade gracefully to
/// empty results; mutations surface the server's message and structured
/// row errors (409 commit conflicts) so the wizard can render them.
/// </summary>
public sealed class ImportClient(HttpClient httpClient, ILogger<ImportClient> logger)
{
    public async Task<IReadOnlyList<ImportKindSummary>> ListKindsAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await httpClient.GetFromJsonAsync<ImportKindSummary[]>(
                "accounting/imports/kinds",
                cancellationToken);
            return rows ?? Array.Empty<ImportKindSummary>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read import kinds.");
            return Array.Empty<ImportKindSummary>();
        }
    }

    public async Task<PagedList<ImportBatchSummary>> ListPageAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync(
                $"accounting/imports?page={page}&pageSize={pageSize}",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return PagedList<ImportBatchSummary>.Empty(page, pageSize);
            }

            return await PagedList<ImportBatchSummary>.ReadAsync(response, page, pageSize, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read import batches (page={Page}).", page);
            return PagedList<ImportBatchSummary>.Empty(page, pageSize);
        }
    }

    public async Task<ImportActionResult> UploadAsync(
        string kind,
        string fileName,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(content);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            form.Add(fileContent, "file", string.IsNullOrWhiteSpace(fileName) ? "upload.csv" : fileName);
            form.Add(new StringContent(kind), "kind");

            using var response = await httpClient.PostAsync("accounting/imports", form, cancellationToken);
            return await ReadDetailResultAsync(response, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to upload import file.");
            return Failure("Unable to reach the server.");
        }
    }

    public async Task<ImportActionResult> GetAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync(
                $"accounting/imports/{batchId:D}",
                cancellationToken);
            return await ReadDetailResultAsync(response, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to read import batch {BatchId}.", batchId);
            return Failure("Unable to reach the server.");
        }
    }

    public async Task<ImportActionResult> MapAsync(
        Guid batchId,
        IReadOnlyDictionary<string, string> mapping,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                $"accounting/imports/{batchId:D}/map",
                mapping,
                cancellationToken);
            return await ReadDetailResultAsync(response, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to save mapping for import batch {BatchId}.", batchId);
            return Failure("Unable to reach the server.");
        }
    }

    public async Task<ImportValidateResult> ValidateAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsync(
                $"accounting/imports/{batchId:D}/validate",
                content: null,
                cancellationToken);
            var statusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    Guid? jobId = null;
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var document = JsonDocument.Parse(body);
                        if (document.RootElement.ValueKind == JsonValueKind.Object &&
                            document.RootElement.TryGetProperty("jobId", out var value) &&
                            value.TryGetGuid(out var parsed))
                        {
                            jobId = parsed;
                        }
                    }

                    return new ImportValidateResult(
                        true,
                        null,
                        jobId,
                        null,
                        Array.Empty<string>(),
                        statusCode);
                }

                var detail = await response.Content.ReadFromJsonAsync<ImportBatchDetail>(cancellationToken);
                return detail is null
                    ? new ImportValidateResult(false, null, null, "The server returned an empty import batch.", Array.Empty<string>(), statusCode)
                    : new ImportValidateResult(true, detail, null, null, Array.Empty<string>(), statusCode);
            }

            var failure = await ReadFailureAsync(response, cancellationToken);
            return new ImportValidateResult(
                false,
                null,
                null,
                failure.Message ?? $"Request failed with status code {statusCode}.",
                failure.Errors,
                statusCode);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to validate import batch {BatchId}.", batchId);
            return new ImportValidateResult(false, null, null, "Unable to reach the server.", Array.Empty<string>(), 0);
        }
    }

    public async Task<ImportActionResult> CommitAsync(
        Guid batchId,
        bool skipInvalid,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"accounting/imports/{batchId:D}/commit")
            {
                Content = JsonContent.Create(new CommitImportBody(skipInvalid)),
            };
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.Trim());
            }

            using var response = await httpClient.SendAsync(request, cancellationToken);
            return await ReadDetailResultAsync(response, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to commit import batch {BatchId}.", batchId);
            return Failure("Unable to reach the server.");
        }
    }

    public async Task<ImportActionResult> CancelAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsync(
                $"accounting/imports/{batchId:D}/cancel",
                content: null,
                cancellationToken);
            return await ReadDetailResultAsync(response, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to cancel import batch {BatchId}.", batchId);
            return Failure("Unable to reach the server.");
        }
    }

    public async Task<ImportErrorsFile?> DownloadErrorsAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync(
                $"accounting/imports/{batchId:D}/errors.csv",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName
                ?? $"import-{batchId:N}-errors.csv";
            fileName = fileName.Trim('"');
            return new ImportErrorsFile(fileName, content);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to download errors for import batch {BatchId}.", batchId);
            return null;
        }
    }

    private static async Task<ImportActionResult> ReadDetailResultAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadFromJsonAsync<ImportBatchDetail>(cancellationToken);
            return detail is null
                ? new ImportActionResult(
                    false,
                    null,
                    "The server returned an empty import batch.",
                    Array.Empty<string>(),
                    Array.Empty<ImportBatchErrorRow>(),
                    statusCode)
                : new ImportActionResult(
                    true,
                    detail,
                    null,
                    Array.Empty<string>(),
                    Array.Empty<ImportBatchErrorRow>(),
                    statusCode);
        }

        var failure = await ReadFailureAsync(response, cancellationToken);
        return new ImportActionResult(
            false,
            null,
            failure.Message ?? $"Request failed with status code {statusCode}.",
            failure.Errors,
            failure.RowErrors,
            statusCode);
    }

    private static ImportActionResult Failure(string message) =>
        new(false, null, message, Array.Empty<string>(), Array.Empty<ImportBatchErrorRow>(), 0);

    private static async Task<FailureInfo> ReadFailureAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var rowErrors = new List<ImportBatchErrorRow>();
        string? message = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return new FailureInfo(null, errors, rowErrors);
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new FailureInfo(null, errors, rowErrors);
            }

            foreach (var property in new[] { "message", "detail", "title" })
            {
                if (root.TryGetProperty(property, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    message = value.GetString();
                    break;
                }
            }

            if (root.TryGetProperty("errors", out var errorsElement) &&
                errorsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errorsElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var text = item.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            errors.Add(text);
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Object &&
                             item.TryGetProperty("rowNumber", out var rowNumberElement) &&
                             rowNumberElement.TryGetInt32(out var rowNumber))
                    {
                        var rowMessages = new List<string>();
                        if (item.TryGetProperty("errors", out var rowMessagesElement) &&
                            rowMessagesElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var rowMessage in rowMessagesElement.EnumerateArray())
                            {
                                if (rowMessage.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(rowMessage.GetString()))
                                {
                                    rowMessages.Add(rowMessage.GetString()!);
                                }
                            }
                        }

                        rowErrors.Add(new ImportBatchErrorRow
                        {
                            RowNumber = rowNumber,
                            Errors = rowMessages,
                        });
                    }
                }
            }
        }
        catch (JsonException)
        {
            return new FailureInfo(null, errors, rowErrors);
        }

        return new FailureInfo(message, errors, rowErrors);
    }

    private sealed record CommitImportBody(bool SkipInvalid);

    private sealed record FailureInfo(
        string? Message,
        IReadOnlyList<string> Errors,
        IReadOnlyList<ImportBatchErrorRow> RowErrors);
}
