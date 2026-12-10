namespace Citus.Platform.Core.Runtime;

public sealed record CompanyNameProfile(CompanyId CompanyId, string CompanyName, bool CanEditName);

public sealed record CompanyNameChangeResult(CompanyId CompanyId, string PreviousName, string CompanyName, bool Changed);

public sealed record CompanyNameWorkspace(CompanyId Id, string CompanyCode, string CompanyName,
    string BaseCurrencyCode, bool MultiCurrencyEnabled, string Status, int MemberCount);

public static class CompanyNamePolicy
{
    public const int MaximumLength = 200;

    public static string Normalize(string? name)
    {
        var normalized = name?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Length > MaximumLength || normalized.Any(char.IsControl))
        {
            throw new InvalidOperationException("Company name must contain 1 to 200 characters on a single line.");
        }
        return normalized;
    }
}
