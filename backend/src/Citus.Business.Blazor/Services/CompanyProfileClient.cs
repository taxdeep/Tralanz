using System.Net.Http.Json;
using System.Text.Json;
using Citus.Ui.Shared.Business;

namespace Citus.Business.Blazor.Services;

public sealed class CompanyProfileClient(HttpClient client)
{
    public Task<CompanyNameProfileView?> GetAsync() =>
        client.GetFromJsonAsync<CompanyNameProfileView>("accounting/company/profile");

    public async Task<CompanyNameSaveOutcome> SaveNameAsync(CompanyId companyId, string name)
    {
        using var response = await client.PutAsJsonAsync("accounting/company/profile/name",
            new CompanyNameUpdateRequest { CompanyId = companyId, CompanyName = name });
        if (response.IsSuccessStatusCode)
        {
            var result = await response.Content.ReadFromJsonAsync<CompanyNameChangeView>();
            return new(result, result is null ? "Unable to read the saved company name." : null);
        }
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("message", out var message)) return new(null, message.GetString());
        }
        catch (JsonException) { }
        return new(null, response.StatusCode == System.Net.HttpStatusCode.Forbidden
            ? "Only the company owner can change this name." : "Unable to save the company name. Please try again.");
    }
}

public sealed record CompanyNameProfileView(CompanyId CompanyId, string CompanyName, bool CanEditName);
public sealed record CompanyNameChangeView(CompanyId CompanyId, string PreviousName, string CompanyName, bool Changed);
public sealed record CompanyNameSaveOutcome(CompanyNameChangeView? Result, string? ErrorMessage);
