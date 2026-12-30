using System.Text.RegularExpressions;

namespace Citus.Platform.Core.Imports;

/// <summary>Supported field validation formats for staged import columns.</summary>
public static class ImportFieldFormats
{
    public const string Text = "text";
    public const string Email = "email";
    public const string Currency = "currency";
}

/// <summary>One editable field of an import kind, mirrored to the UI kind catalog.</summary>
public sealed record class ImportField(
    string Key,
    string Label,
    bool Required,
    int MaxLength = 0,
    string Format = ImportFieldFormats.Text,
    string? HelpText = null);

/// <summary>Outcome of validating one row (normalized mapped values + error list).</summary>
public sealed record class ImportRowValidation(
    IReadOnlyDictionary<string, string> Normalized,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;

    public static ImportRowValidation Ok(IReadOnlyDictionary<string, string> normalized) =>
        new(normalized, Array.Empty<string>());

    public static ImportRowValidation Invalid(
        IReadOnlyDictionary<string, string> normalized,
        IReadOnlyList<string> errors) =>
        new(normalized, errors);
}

/// <summary>Outcome of committing one row to the accounting application services.</summary>
public sealed record class ImportRowOutcome(bool Succeeded, string? ErrorMessage, string? EntityId)
{
    public static ImportRowOutcome Ok(string? entityId = null) => new(true, null, entityId);

    public static ImportRowOutcome Failed(string message) =>
        new(false, string.IsNullOrWhiteSpace(message) ? "Row import failed." : message.Trim(), null);
}

/// <summary>
/// Shared normalization and field-level validation rules (required, max
/// length, email, 3-letter currency). Import kinds call this from their
/// <c>ValidateAsync</c> and may append kind-specific errors on top.
/// </summary>
public static class ImportFieldRules
{
    private static readonly Regex EmailPattern =
        new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CurrencyPattern =
        new(@"^[A-Z]{3}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static ImportRowValidation ValidateAndNormalize(
        IReadOnlyList<ImportField> fields,
        IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(values);

        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach (var field in fields)
        {
            var raw = values.TryGetValue(field.Key, out var found) ? found : string.Empty;
            var value = (raw ?? string.Empty).Trim();
            if (string.Equals(field.Format, ImportFieldFormats.Currency, StringComparison.Ordinal))
            {
                value = value.ToUpperInvariant();
            }

            normalized[field.Key] = value;

            if (field.Required && value.Length == 0)
            {
                errors.Add($"{field.Label} is required.");
                continue;
            }

            if (value.Length == 0)
            {
                continue;
            }

            if (field.MaxLength > 0 && value.Length > field.MaxLength)
            {
                errors.Add($"{field.Label} must be at most {field.MaxLength} characters.");
            }

            if (string.Equals(field.Format, ImportFieldFormats.Email, StringComparison.Ordinal) &&
                !EmailPattern.IsMatch(value))
            {
                errors.Add($"{field.Label} must be a valid email address.");
            }
            else if (string.Equals(field.Format, ImportFieldFormats.Currency, StringComparison.Ordinal) &&
                     !CurrencyPattern.IsMatch(value))
            {
                errors.Add($"{field.Label} must be a 3-letter currency code.");
            }
        }

        return new ImportRowValidation(normalized, errors);
    }

    /// <summary>Trims, collapses internal whitespace and lower-cases for duplicate matching.</summary>
    public static string? CanonicalText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts).ToLowerInvariant();
    }

    /// <summary>
    /// Builds the canonical business key from the given key fields. Returns
    /// <c>null</c> when any key component is blank (no duplicate check).
    /// </summary>
    public static string? BuildBusinessKey(
        IReadOnlyList<string> keyFields,
        IReadOnlyDictionary<string, string> values)
    {
        if (keyFields.Count == 0)
        {
            return null;
        }

        var parts = new string[keyFields.Count];
        for (var i = 0; i < keyFields.Count; i++)
        {
            values.TryGetValue(keyFields[i], out var raw);
            var canonical = CanonicalText(raw);
            if (canonical is null)
            {
                return null;
            }

            parts[i] = canonical;
        }

        return string.Join('\u001f', parts);
    }
}
