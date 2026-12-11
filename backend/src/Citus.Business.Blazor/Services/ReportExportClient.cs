using System.Net;

namespace Citus.Business.Blazor.Services;

/// <summary>
/// Result of a report export request. Either <see cref="Base64Content"/>
/// (binary: xlsx / pdf) or <see cref="TextContent"/> (csv) is populated,
/// never both.
/// </summary>
public sealed record class ReportExportDownload
{
    public string FileName { get; init; } = "report.xlsx";

    public string ContentType { get; init; } = "application/octet-stream";

    public string? Base64Content { get; init; }

    public string? TextContent { get; init; }

    public bool IsBinary => Base64Content is not null;
}

/// <summary>
/// Calls the generic <c>/reports/export/{reportKey}</c> endpoint for
/// xlsx / pdf / csv. Binary payloads travel as base64 (few-MB range is
/// faster than byte[] transport through JS interop); CSV arrives as text.
/// </summary>
public sealed class ReportExportClient(HttpClient httpClient, ILogger<ReportExportClient> logger)
{
    public async Task<ReportExportDownload?> ExportAsync(
        CompanyId companyId,
        string reportKey,
        string format,
        string queryString,
        CancellationToken cancellationToken = default)
    {
        var requestUri =
            $"accounting/reports/export/{Uri.EscapeDataString(reportKey)}?format={Uri.EscapeDataString(format)}&companyId={companyId:D}{queryString}";

        try
        {
            using var response = await httpClient.GetAsync(requestUri, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                logger.LogInformation("Report export is unavailable because the active company is not provisioned in the accounting core yet.");
                return null;
            }

            response.EnsureSuccessStatusCode();

            var fileName =
                response.Content.Headers.ContentDisposition?.FileNameStar ??
                response.Content.Headers.ContentDisposition?.FileName ??
                $"{reportKey}.{format}";

            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            if (IsTextContentType(contentType))
            {
                return new ReportExportDownload
                {
                    FileName = NormalizeFileName(fileName),
                    ContentType = contentType,
                    TextContent = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'),
                };
            }

            return new ReportExportDownload
            {
                FileName = NormalizeFileName(fileName),
                ContentType = contentType,
                Base64Content = Convert.ToBase64String(bytes),
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to export the {ReportKey} report as {Format}.", reportKey, format);
            return null;
        }
    }

    private static bool IsTextContentType(string contentType) =>
        contentType.Contains("csv", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("text", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeFileName(string value) => value.Trim().Trim('"');
}
