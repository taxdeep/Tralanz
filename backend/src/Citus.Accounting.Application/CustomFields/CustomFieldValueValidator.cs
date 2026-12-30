using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Citus.Accounting.Application.CustomFields;

/// <summary>
/// Result of checking one JSON value against a custom field definition.
/// <see cref="Normalized"/> is null for a valid "cleared" input (null / empty
/// string). A non-null <see cref="ErrorCode"/> means the value is rejected.
/// </summary>
public sealed record CustomFieldValueCheck(JsonElement? Normalized, string? ErrorCode, string? ErrorMessage)
{
    public bool IsValid => ErrorCode is null;

    public static CustomFieldValueCheck Cleared() => new(null, null, null);

    public static CustomFieldValueCheck Valid(JsonElement value) => new(value, null, null);

    public static CustomFieldValueCheck Invalid(string code, string message) => new(null, code, message);
}

/// <summary>
/// P2.1 server-authoritative value validation. Pure and side-effect free so the
/// same rules run in unit tests and the workflow; the API never trusts the
/// client's typing.
/// </summary>
public static class CustomFieldValueValidator
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(200);
    private const NumberStyles DecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    public static CustomFieldValueCheck Check(
        string fieldType,
        IReadOnlyList<CustomFieldOption> options,
        CustomFieldValidationRules rules,
        JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return CustomFieldValueCheck.Cleared();
        }

        return fieldType switch
        {
            CustomFieldTypeNames.Text => CheckText(
                value,
                rules.MaxLength ?? CustomFieldBounds.TextDefaultMaxLength,
                rules.Pattern),
            CustomFieldTypeNames.Textarea => CheckText(
                value,
                rules.MaxLength ?? CustomFieldBounds.TextareaDefaultMaxLength,
                pattern: null),
            CustomFieldTypeNames.Number => CheckNumber(value, rules),
            CustomFieldTypeNames.Decimal => CheckDecimal(value, rules),
            CustomFieldTypeNames.Date => CheckDate(value),
            CustomFieldTypeNames.Boolean => CheckBoolean(value),
            CustomFieldTypeNames.Select => CheckSelect(value, options),
            _ => CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", $"Unsupported field type '{fieldType}'."),
        };
    }

    /// <summary>
    /// Parses the text form of a <c>validation.defaultValue</c> into a typed
    /// JSON element and checks it against the same rules as a submitted value.
    /// Returns true with <paramref name="normalized"/> null when the default is
    /// empty (treated as "no default").
    /// </summary>
    public static bool TryNormalizeDefaultValue(
        string fieldType,
        IReadOnlyList<CustomFieldOption> options,
        CustomFieldValidationRules rules,
        string? defaultValueText,
        out JsonElement? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(defaultValueText))
        {
            return true;
        }

        var trimmed = defaultValueText.Trim();
        JsonElement raw;
        switch (fieldType)
        {
            case CustomFieldTypeNames.Number:
                if (!long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                {
                    error = "Default value must be an integer for a number field.";
                    return false;
                }

                raw = JsonSerializer.SerializeToElement(integer);
                break;
            case CustomFieldTypeNames.Boolean:
                if (!bool.TryParse(trimmed, out var flag))
                {
                    error = "Default value must be true or false for a boolean field.";
                    return false;
                }

                raw = JsonSerializer.SerializeToElement(flag);
                break;
            case CustomFieldTypeNames.Text:
            case CustomFieldTypeNames.Textarea:
            case CustomFieldTypeNames.Decimal:
            case CustomFieldTypeNames.Date:
            case CustomFieldTypeNames.Select:
                raw = JsonSerializer.SerializeToElement(trimmed);
                break;
            default:
                error = $"Unsupported field type '{fieldType}'.";
                return false;
        }

        var check = Check(fieldType, options, rules, raw);
        if (!check.IsValid)
        {
            error = check.ErrorMessage;
            return false;
        }

        normalized = check.Normalized;
        return true;
    }

    private static CustomFieldValueCheck CheckText(JsonElement value, int maxLength, string? pattern)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", "Value must be a string.");
        }

        var text = value.GetString() ?? string.Empty;
        if (text.Length == 0)
        {
            return CustomFieldValueCheck.Cleared();
        }

        if (text.Length > maxLength)
        {
            return CustomFieldValueCheck.Invalid(
                "CF_VALUE_TOO_LONG",
                $"Value must be at most {maxLength} characters.");
        }

        if (!string.IsNullOrEmpty(pattern))
        {
            try
            {
                if (!Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, PatternTimeout))
                {
                    return CustomFieldValueCheck.Invalid("CF_VALUE_PATTERN", "Value does not match the required pattern.");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return CustomFieldValueCheck.Invalid("CF_VALUE_PATTERN", "Value pattern evaluation timed out.");
            }
        }

        return CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(text));
    }

    private static CustomFieldValueCheck CheckNumber(JsonElement value, CustomFieldValidationRules rules)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", "Value must be an integer.");
        }

        if (TryParseInteger(rules.Min, out var min) && number < min)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_OUT_OF_RANGE", $"Value must be at least {min}.");
        }

        if (TryParseInteger(rules.Max, out var max) && number > max)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_OUT_OF_RANGE", $"Value must be at most {max}.");
        }

        return CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(number));
    }

    private static CustomFieldValueCheck CheckDecimal(JsonElement value, CustomFieldValidationRules rules)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", "Decimal value must be a string.");
        }

        var text = (value.GetString() ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return CustomFieldValueCheck.Cleared();
        }

        if (text.Contains('e', StringComparison.OrdinalIgnoreCase) ||
            !decimal.TryParse(text, DecimalStyles, CultureInfo.InvariantCulture, out var number))
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_DECIMAL_FORMAT", "Value must be a plain decimal string (for example 12.50).");
        }

        var scale = (decimal.GetBits(number)[3] >> 16) & 0x7F;
        var allowedScale = rules.Scale ?? CustomFieldBounds.DecimalDefaultScale;
        var allowedPrecision = rules.Precision ?? CustomFieldBounds.DecimalDefaultPrecision;
        if (scale > allowedScale)
        {
            return CustomFieldValueCheck.Invalid(
                "CF_VALUE_SCALE",
                $"Value can have at most {allowedScale} decimal places.");
        }

        var integerDigits = CountIntegerDigits(text);
        var allowedIntegerDigits = allowedPrecision - allowedScale;
        if (integerDigits > allowedIntegerDigits)
        {
            return CustomFieldValueCheck.Invalid(
                "CF_VALUE_PRECISION",
                $"Value exceeds precision {allowedPrecision} (scale {allowedScale}).");
        }

        if (TryParseDecimal(rules.Min, out var min) && number < min)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_OUT_OF_RANGE", $"Value must be at least {rules.Min}.");
        }

        if (TryParseDecimal(rules.Max, out var max) && number > max)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_OUT_OF_RANGE", $"Value must be at most {rules.Max}.");
        }

        return CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(number.ToString(CultureInfo.InvariantCulture)));
    }

    private static CustomFieldValueCheck CheckDate(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", "Date value must be a yyyy-MM-dd string.");
        }

        var text = (value.GetString() ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return CustomFieldValueCheck.Cleared();
        }

        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_DATE_FORMAT", "Date value must be a valid yyyy-MM-dd date.");
        }

        return CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(text));
    }

    private static CustomFieldValueCheck CheckBoolean(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.True => CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(true)),
            JsonValueKind.False => CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(false)),
            _ => CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", "Value must be a boolean."),
        };
    }

    private static CustomFieldValueCheck CheckSelect(JsonElement value, IReadOnlyList<CustomFieldOption> options)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_TYPE", "Select value must be a string option.");
        }

        var text = (value.GetString() ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return CustomFieldValueCheck.Cleared();
        }

        if (!options.Any(option => string.Equals(option.Value, text, StringComparison.Ordinal)))
        {
            return CustomFieldValueCheck.Invalid("CF_VALUE_OPTION", $"Value '{text}' is not one of the allowed options.");
        }

        return CustomFieldValueCheck.Valid(JsonSerializer.SerializeToElement(text));
    }

    private static int CountIntegerDigits(string decimalText)
    {
        var start = decimalText.StartsWith('-') || decimalText.StartsWith('+') ? 1 : 0;
        var dot = decimalText.IndexOf('.', start);
        var integerPart = dot < 0 ? decimalText[start..] : decimalText[start..dot];
        var significantStart = 0;
        while (significantStart < integerPart.Length && integerPart[significantStart] == '0')
        {
            significantStart++;
        }

        return integerPart.Length - significantStart;
    }

    private static bool TryParseInteger(string? text, out long value)
    {
        value = 0;
        return !string.IsNullOrWhiteSpace(text)
            && long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseDecimal(string? text, out decimal value)
    {
        value = 0m;
        return !string.IsNullOrWhiteSpace(text)
            && decimal.TryParse(text.Trim(), DecimalStyles, CultureInfo.InvariantCulture, out value);
    }
}
