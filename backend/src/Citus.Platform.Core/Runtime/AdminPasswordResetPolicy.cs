namespace Citus.Platform.Core.Runtime;

public static class AdminPasswordResetPolicy
{
    public const int MinimumLength = 8;
    public const int MaximumLength = 256;

    public static string NormalizePassword(string? password)
    {
        var normalized = password?.Trim() ?? string.Empty;
        if (normalized.Length < MinimumLength || normalized.Length > MaximumLength)
        {
            throw new InvalidOperationException($"Password must contain {MinimumLength} to {MaximumLength} characters.");
        }

        return normalized;
    }
}
