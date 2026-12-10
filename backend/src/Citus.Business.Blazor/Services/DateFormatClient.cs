using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Citus.Business.Blazor.Services;

/// <summary>
/// HTTP client for the per-company date-format setting. The current value
/// is already carried on the session summary (BusinessShellState.DateFormat),
/// so this client only needs the write surface. settings.company.edit gated on
/// the API; failures surface to the settings page.
/// </summary>
public sealed class DateFormatClient(HttpClient httpClient, ILogger<DateFormatClient> logger)
{
    public async Task<DateFormatOutcome> SetAsync(
        string dateFormat,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PutAsJsonAsync(
                "accounting/company/settings/date-format",
                new { DateFormat = dateFormat },
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                return DateFormatOutcome.Failure($"{(int)response.StatusCode}: {error}");
            }
            return DateFormatOutcome.Success();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Updating company date format to {Format} failed.", dateFormat);
            return DateFormatOutcome.Failure(ex.Message);
        }
    }
}

public sealed record DateFormatOutcome(bool Succeeded, string? ErrorMessage)
{
    public static DateFormatOutcome Success() => new(true, null);
    public static DateFormatOutcome Failure(string message) => new(false, message);
}
